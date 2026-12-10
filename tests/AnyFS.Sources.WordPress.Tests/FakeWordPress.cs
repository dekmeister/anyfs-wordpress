using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;

namespace AnyFS.Sources.WordPress.Tests;

/// <summary>
/// A WordPress site in memory, answering the REST API as WordPress does: the home page's API link, the index, lists paged
/// with <c>X-WP-Total</c> and <c>X-WP-TotalPages</c>, <c>_fields</c> ignored (everything is sent), HEAD and GET of media files.
/// Pretty permalinks or not (<see cref="QueryStyle"/>), and an API that refuses anonymous readers (<see cref="Closed"/>).
/// </summary>
internal sealed class FakeWordPress : HttpMessageHandler
{
    public const string Site = "https://blog.example.test/";

    /// <summary>WordPress.com's API, one for all its sites (<see cref="Hosted"/>).</summary>
    public const string HostedApi = "https://public-api.wordpress.test/";

    /// <summary>The site's name on WordPress.com.</summary>
    public const string HostedName = "blogexample.wordpress.test";

    public List<object> Posts { get; } = [];

    public List<object> Pages { get; } = [];

    public List<object> Media { get; } = [];

    public List<object> Comments { get; } = [];

    public List<object> Users { get; } = [new { id = 1, name = "Ada Author" }];

    public List<object> Categories { get; } = [new { id = 3, name = "News" }];

    public List<object> Tags { get; } = [new { id = 7, name = "release" }];

    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

    /// <summary>No pretty permalinks: the API is at <c>/?rest_route=/</c> only.</summary>
    public bool QueryStyle { get; set; }

    /// <summary>Whether the home page names the API in a Link header.</summary>
    public bool LinkHeader { get; set; } = true;

    /// <summary>A security plugin keeps the API to signed-in users.</summary>
    public bool Closed { get; set; }

    /// <summary>
    /// Hosted on WordPress.com: the site has no API of its own; its home page links to WordPress.com's, whose routes name
    /// the site (<c>?rest_route=/wp/v2/sites/&lt;site&gt;/posts</c>) and whose media library is kept to signed-in users.
    /// </summary>
    public bool Hosted { get; set; }

    /// <summary>Users are hidden from anonymous readers, as many sites do.</summary>
    public bool HideUsers { get; set; }

    public ConcurrentQueue<string> Requests { get; } = new();

    public static object Post(long id, string title, string date, string content, long parent = 0, long menuOrder = 0, long[]? categories = null, long[]? tags = null, string? modified = null, long featuredMedia = 0)
        => new
        {
            id,
            date,
            date_gmt = date,
            modified_gmt = modified ?? date,
            slug = title.ToLowerInvariant().Replace(' ', '-'),
            link = $"{Site}{title.ToLowerInvariant().Replace(' ', '-')}/",
            title = new { rendered = title },
            content = new { rendered = content, @protected = false },
            author = 1,
            parent,
            menu_order = menuOrder,
            categories = categories ?? [],
            tags = tags ?? [],
            featured_media = featuredMedia,
        };

    public static object MediaItem(long id, string file, string date, long? filesize)
        => new
        {
            id,
            date_gmt = date,
            modified_gmt = date,
            title = new { rendered = Path.GetFileNameWithoutExtension(file) },
            source_url = $"{Site}wp-content/uploads/{file}",
            mime_type = "image/jpeg",
            media_details = filesize is { } size
                ? (object)new { file, filesize = size, sizes = Sizes(file) }
                : new { file, sizes = Sizes(file) },
        };

    /// <summary>The resized copies WordPress makes of an upload: <c>photo-300x200.jpg</c> and <c>photo-1024x683.jpg</c>.</summary>
    private static Dictionary<string, object> Sizes(string file)
    {
        var dot = file.LastIndexOf('.');
        return new Dictionary<string, object>
        {
            ["medium"] = new { source_url = $"{Site}wp-content/uploads/{file[..dot]}-300x200{file[dot..]}" },
            ["large"] = new { source_url = $"{Site}wp-content/uploads/{file[..dot]}-1024x683{file[dot..]}" },
        };
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        Requests.Enqueue($"{request.Method} {uri.PathAndQuery}");
        var query = HttpUtility.ParseQueryString(uri.Query);
        var path = uri.AbsolutePath;

        var authority = uri.GetLeftPart(UriPartial.Authority) + "/";
        if (Hosted && authority == HostedApi)
        {
            return Task.FromResult(HostedAnswer(query["rest_route"] ?? "", query));
        }

        if (authority != Site)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        if (path.StartsWith("/wp-content/uploads/", StringComparison.Ordinal))
        {
            var file = path["/wp-content/uploads/".Length..];
            if (!Files.TryGetValue(file, out var bytes))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            var content = new ByteArrayContent(request.Method == HttpMethod.Head ? [] : bytes);
            content.Headers.ContentLength = bytes.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }

        string? route = null;
        if (Hosted)
        {
            route = null;
        }
        else if (QueryStyle)
        {
            route = path == "/" ? query["rest_route"] : null;
        }
        else if (path.StartsWith("/wp-json", StringComparison.Ordinal))
        {
            route = path["/wp-json".Length..];
            route = route.Length == 0 ? "/" : route;
        }

        if (route is null)
        {
            if (path == "/")
            {
                var home = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html><body>Home</body></html>", Encoding.UTF8, "text/html") };
                if (LinkHeader)
                {
                    var api = Hosted ? $"{HostedApi}wp-json/?rest_route=/sites/{HostedName}" : QueryStyle ? Site + "?rest_route=/" : Site + "wp-json/";
                    home.Headers.Add("Link", $"<{api}>; rel=\"https://api.w.org/\"");
                }

                return Task.FromResult(home);
            }

            return Task.FromResult(Json(HttpStatusCode.NotFound, new { code = "rest_no_route", message = "No route was found matching the URL and request method." }));
        }

        if (Closed)
        {
            return Task.FromResult(Json(HttpStatusCode.Unauthorized, new { code = "rest_not_logged_in", message = "You are not currently logged in." }));
        }

        return Task.FromResult(Answer(route, query));
    }

    /// <summary>WordPress.com's API: the site's index at <c>/sites/&lt;site&gt;</c>, its routes under <c>/wp/v2/sites/&lt;site&gt;/</c>, media refused.</summary>
    private HttpResponseMessage HostedAnswer(string route, System.Collections.Specialized.NameValueCollection query)
    {
        var prefix = $"/wp/v2/sites/{HostedName}/";
        if (route.TrimEnd('/') == $"/sites/{HostedName}")
        {
            return Answer("/", query);
        }

        if (!route.StartsWith(prefix, StringComparison.Ordinal))
        {
            return Json(HttpStatusCode.NotFound, new { code = "rest_no_route", message = "No route was found matching the URL and request method." });
        }

        var own = "/wp/v2/" + route[prefix.Length..];
        return own.TrimEnd('/') == "/wp/v2/media"
            ? Json(HttpStatusCode.Unauthorized, new { code = "rest_cannot_view", message = "Sorry, you are not allowed to view media." })
            : Answer(own, query);
    }

    private HttpResponseMessage Answer(string route, System.Collections.Specialized.NameValueCollection query)
    {
        return route.TrimEnd('/') switch
        {
            "" => Json(HttpStatusCode.OK, new { name = "Example &amp; Blog", description = "Just another site", home = Site.TrimEnd('/'), timezone_string = "Australia/Sydney", namespaces = new[] { "oembed/1.0", "wp/v2" } }),
            "/wp/v2/posts" => Paged(Posts, query),
            "/wp/v2/pages" => Paged(Pages, query),
            "/wp/v2/media" => Paged(Media, query),
            "/wp/v2/comments" => Paged(Comments, query),
            "/wp/v2/categories" => Paged(Categories, query),
            "/wp/v2/tags" => Paged(Tags, query),
            "/wp/v2/users" => HideUsers ? Json(HttpStatusCode.Unauthorized, new { code = "rest_user_cannot_view", message = "Sorry, you are not allowed to list users." }) : Paged(Users, query),
            _ => Json(HttpStatusCode.NotFound, new { code = "rest_no_route", message = "No route was found matching the URL and request method." }),
        };
    }

    private static HttpResponseMessage Paged(List<object> items, System.Collections.Specialized.NameValueCollection query)
    {
        var perPage = int.TryParse(query["per_page"], out var pp) ? Math.Clamp(pp, 1, 100) : 10;
        var page = int.TryParse(query["page"], out var p) ? p : 1;
        var totalPages = Math.Max(1, (items.Count + perPage - 1) / perPage);
        if (page > totalPages)
        {
            return Json(HttpStatusCode.BadRequest, new { code = "rest_post_invalid_page_number", message = "The page number requested is larger than the number of pages available." });
        }

        var response = Json(HttpStatusCode.OK, items.Skip((page - 1) * perPage).Take(perPage).ToList());
        response.Headers.Add("X-WP-Total", items.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        response.Headers.Add("X-WP-TotalPages", totalPages.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return response;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body)
        => new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}
