using System.Globalization;
using System.Net;
using System.Text.Json;
using AnyFS.Sdk;

namespace AnyFS.Sources.WordPress;

/// <summary>What the REST API's index says of the site.</summary>
internal sealed record WpSiteInfo(string Name, string Description, Uri? Home, string? TimeZone);

/// <summary>
/// The WordPress REST API, asked anonymously. <see cref="DiscoverAsync"/> finds it first: from the home page's
/// <c>Link: &lt;…&gt;; rel="https://api.w.org/"</c> header, else at <c>/wp-json/</c>, else at <c>/?rest_route=/</c> (a site
/// without pretty permalinks). A site hosted on WordPress.com links to WordPress.com's own API, one for all its sites,
/// with the site named in the route (<c>?rest_route=/sites/example.wordpress.com</c>): its routes are then
/// <c>/wp/v2/sites/example.wordpress.com/posts</c> and so on (<see cref="HostedSite"/>). Lists come a hundred items a request, the rest of the pages a few at a time once the first
/// has said how many there are (<c>X-WP-TotalPages</c>).
/// </summary>
internal sealed class WpApi : IDisposable
{
    public const int PerPage = 100;

    private const int PagesAtATime = 4;
    private const string ApiRel = "https://api.w.org/";

    private readonly Uri _site;
    private bool _queryStyle;
    private string? _routePrefix;

    public WpApi(Uri site, HttpMessageHandler handler)
    {
        _site = site;
        Http = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(60) };
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("AnyFS-WordPress/0.1");
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public HttpClient Http { get; }

    /// <summary>The API's root, once found: <c>https://example.com/wp-json/</c> or <c>https://example.com/?rest_route=/</c>.</summary>
    public Uri Root { get; private set; } = null!;

    /// <summary>The site's name on WordPress.com where it is hosted there (<c>example.wordpress.com</c>), else null.</summary>
    public string? HostedSite { get; private set; }

    /// <summary>
    /// The handler a source sends through: decompressing, any certificate taken where asked, and the host's watcher told of
    /// each request (the Operations tab), just above the sockets as docs/plugin-authoring.md asks.
    /// </summary>
    public static HttpMessageHandler CreateHandler(bool trustAnyCertificate, IUpstreamWatcher? watcher)
    {
        // HttpClientHandler, not SocketsHttpHandler: the latter's certificate options are in System.Net.Security, which the
        // trimmed host does not carry (anyfs plugin check)
        var inner = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            MaxConnectionsPerServer = 8,
        };
        if (trustAnyCertificate)
        {
            inner.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        }

        return UpstreamRequestsHandler.Around(inner, watcher);
    }

    /// <summary>Finds the REST API and reads its index. Fails, for good, where the address is no WordPress site that answers anonymously.</summary>
    public async Task<WpSiteInfo> DiscoverAsync(CancellationToken ct)
    {
        var candidates = new List<Uri>();
        try
        {
            using var home = await Http.GetAsync(_site, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (ApiLink(home) is { } linked)
            {
                candidates.Add(linked);
            }
        }
        catch (HttpRequestException)
        {
            // the home page may be broken while the API is not: the usual places are tried all the same
        }

        candidates.Add(new Uri(_site, "wp-json/"));
        candidates.Add(new Uri(_site.GetLeftPart(UriPartial.Path) + "?rest_route=/"));

        string? refused = null;
        foreach (var candidate in candidates.Distinct())
        {
            using var response = await Http.GetAsync(candidate, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                refused ??= $"{candidate} answered {(int)response.StatusCode} {response.ReasonPhrase}";
                continue;
            }

            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
            {
                continue;
            }

            JsonDocument doc;
            try
            {
                doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                continue;
            }

            using (doc)
            {
                var index = doc.RootElement;
                if (index.ValueKind != JsonValueKind.Object || !index.TryGetProperty("namespaces", out var spaces) || spaces.ValueKind != JsonValueKind.Array
                    || !spaces.EnumerateArray().Any(n => n.ValueKind == JsonValueKind.String && n.GetString() == "wp/v2"))
                {
                    continue;
                }

                Root = candidate;
                _queryStyle = candidate.Query.Contains("rest_route=", StringComparison.Ordinal);
                HostedSite = SiteNamed(candidate);
                _routePrefix = HostedSite is null ? null : $"sites/{HostedSite}/";
                return new WpSiteInfo(
                    WpJson.Str(index, "name") is { } name ? WebUtility.HtmlDecode(name) : "",
                    WpJson.Str(index, "description") is { } description ? WebUtility.HtmlDecode(description) : "",
                    Uri.TryCreate(WpJson.Str(index, "home"), UriKind.Absolute, out var homeUri) ? homeUri : null,
                    WpJson.Str(index, "timezone_string") is { Length: > 0 } zone ? zone : null);
            }
        }

        throw new SourceFailedException(refused is null
            ? $"{_site} shows no WordPress REST API (looked for the home page's API link, /wp-json/ and ?rest_route=/). Is it a WordPress site, with the REST API on?"
            : $"{_site}'s REST API is closed to anonymous readers ({refused}): a security plugin may be keeping it to signed-in users.", permanent: true);
    }

    /// <summary>The API's address for <paramref name="route"/> (<c>wp/v2/posts</c>) with <paramref name="query"/> (already escaped), as the site takes it.</summary>
    public Uri Route(string route, string? query = null)
    {
        route = "/" + route.TrimStart('/');
        if (_routePrefix is not null && route.StartsWith("/wp/v2/", StringComparison.Ordinal))
        {
            // WordPress.com: /wp/v2/posts is /wp/v2/sites/<site>/posts
            route = "/wp/v2/" + _routePrefix + route["/wp/v2/".Length..];
        }

        if (_queryStyle)
        {
            var path = Root.GetLeftPart(UriPartial.Path);
            return new Uri($"{path}?rest_route={route}{(query is null ? "" : "&" + query)}");
        }

        return new Uri(Root, route.TrimStart('/') + (query is null ? "" : "?" + query));
    }

    /// <summary>How many items <paramref name="route"/> lists (<c>X-WP-Total</c> of a one-item page), or null where the site does not say.</summary>
    public async Task<long?> TotalAsync(string route, CancellationToken ct)
    {
        var (doc, total, _) = await PageAsync(route, "per_page=1&_fields=id", 1, ct).ConfigureAwait(false);
        doc.Dispose();
        return total;
    }

    /// <summary>
    /// Every item <paramref name="route"/> lists, in the order asked for, each element its own (cloned out of its page).
    /// Asks for them by id, oldest first, so a page does not shift while the others are read.
    /// </summary>
    public async Task<List<JsonElement>> ListAllAsync(string route, string fields, CancellationToken ct)
    {
        var query = $"per_page={PerPage}&orderby=id&order=asc&_fields={fields}";
        var (first, _, pages) = await PageAsync(route, query, 1, ct).ConfigureAwait(false);
        var results = new List<JsonElement>[Math.Max(pages, 1)];
        using (first)
        {
            results[0] = Items(first);
        }

        if (pages > 1)
        {
            await Bounded.ForEachAsync(Enumerable.Range(2, pages - 1), PagesAtATime, ct, async (page, t) =>
            {
                var (doc, _, _) = await PageAsync(route, query, page, t).ConfigureAwait(false);
                using (doc)
                {
                    results[page - 1] = Items(doc);
                }
            }).ConfigureAwait(false);
        }

        // an item listed on two pages (one added as they were read) is one
        var seen = new HashSet<long>();
        var all = new List<JsonElement>();
        foreach (var item in results.Where(r => r is not null).SelectMany(r => r))
        {
            if (WpJson.Long(item, "id") is not { } id || seen.Add(id))
            {
                all.Add(item);
            }
        }

        return all;
    }

    /// <summary>The size of the file at <paramref name="address"/> as a HEAD request has it, or null where it does not say.</summary>
    public async Task<long?> LengthAsync(Uri address, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, address);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        return response.IsSuccessStatusCode ? response.Content.Headers.ContentLength : null;
    }

    /// <summary>Opens <paramref name="address"/> to be read through; the stream disposes the response with it.</summary>
    public async Task<Stream> OpenAsync(Uri address, CancellationToken ct)
    {
        var response = await Http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        try
        {
            if (!response.IsSuccessStatusCode)
            {
                throw Failure(response.StatusCode, address, null);
            }

            return new ResponseOwningStream(response, await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false));
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public void Dispose() => Http.Dispose();

    private async Task<(JsonDocument Doc, long? Total, int Pages)> PageAsync(string route, string query, int page, CancellationToken ct)
    {
        var address = Route(route, $"{query}&page={page.ToString(CultureInfo.InvariantCulture)}");
        using var response = await Http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string? message = null;
            string? code = null;
            try
            {
                using var error = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                message = WpJson.Str(error.RootElement, "message");
                code = WpJson.Str(error.RootElement, "code");
            }
            catch (JsonException)
            {
            }

            // the list shrank as its pages were read: what is past its end is nothing
            if (page > 1 && code == "rest_post_invalid_page_number")
            {
                return (JsonDocument.Parse("[]"), null, 0);
            }

            throw Failure(response.StatusCode, address, message);
        }

        var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
        return (doc, Header(response, "X-WP-Total"), (int)Math.Min(Header(response, "X-WP-TotalPages") ?? 1, int.MaxValue));
    }

    private static List<JsonElement> Items(JsonDocument doc)
        => doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList() : new List<JsonElement>();

    private static long? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) && long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static VfsException Failure(HttpStatusCode status, Uri address, string? message)
    {
        var said = $"{UpstreamRequestsHandler.Shown(address)} answered {(int)status}{(message is { Length: > 0 } ? ": " + message : "")}";
        return status switch
        {
            HttpStatusCode.NotFound or HttpStatusCode.Gone => new VfsException(VfsError.NotFound, said),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new VfsException(VfsError.AccessDenied, said),
            _ => new VfsException(VfsError.Unavailable, said),
        };
    }

    /// <summary>
    /// The site an API root names (<c>…?rest_route=/sites/example.wordpress.com</c>, or <c>…/wp-json/sites/example.wordpress.com/</c>):
    /// a site hosted on WordPress.com. Null for a site's own API.
    /// </summary>
    internal static string? SiteNamed(Uri root)
    {
        var route = root.Query.Split('&', '?').FirstOrDefault(p => p.StartsWith("rest_route=", StringComparison.Ordinal)) is { } q
            ? Uri.UnescapeDataString(q["rest_route=".Length..])
            : root.AbsolutePath;
        var segments = route.Split('/', StringSplitOptions.RemoveEmptyEntries).SkipWhile(s => s == "wp-json").ToList();
        return segments is ["sites", var site] && site.Length > 0 ? site : null;
    }

    /// <summary>The API's address from a response's <c>Link</c> headers, or null.</summary>
    internal static Uri? ApiLink(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Link", out var values))
        {
            return null;
        }

        foreach (var link in values.SelectMany(v => v.Split(',')))
        {
            var open = link.IndexOf('<');
            var close = link.IndexOf('>');
            if (open >= 0 && close > open && link.Contains($"rel=\"{ApiRel}\"", StringComparison.Ordinal)
                && Uri.TryCreate(link[(open + 1)..close].Trim(), UriKind.Absolute, out var uri))
            {
                return uri;
            }
        }

        return null;
    }

    /// <summary>A response's body that disposes the response when it is disposed.</summary>
    private sealed class ResponseOwningStream(HttpResponseMessage response, Stream inner) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
