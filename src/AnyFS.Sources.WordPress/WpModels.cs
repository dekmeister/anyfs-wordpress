using System.Globalization;
using System.Net;
using System.Text.Json;

namespace AnyFS.Sources.WordPress;

/// <summary>Reading the REST API's JSON by hand, without reflection: a missing or mistyped field is null, never a throw.</summary>
internal static class WpJson
{
    public static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    public static long? Long(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var n) ? n : null;

    public static bool Bool(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

    public static JsonElement Obj(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Object ? p : default;

    /// <summary>A <c>{ "rendered": "…" }</c> field's HTML, or "".</summary>
    public static string Rendered(JsonElement e, string name) => Str(Obj(e, name), "rendered") ?? "";

    public static IReadOnlyList<long> Ids(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Array
            ? p.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Number && i.TryGetInt64(out _)).Select(i => i.GetInt64()).ToList()
            : Array.Empty<long>();

    /// <summary>A <c>*_gmt</c> time (<c>2026-03-14T10:00:00</c>, no zone written: UTC), or null.</summary>
    public static DateTimeOffset? Utc(JsonElement e, string name)
        => DateTime.TryParse(Str(e, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)
            ? new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc))
            : null;

    /// <summary>A time in the site's own zone as written (<c>date</c>), for the year and day it is named by, or null.</summary>
    public static DateTime? Local(JsonElement e, string name)
        => DateTime.TryParse(Str(e, name), CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
}

/// <summary>A post or page, with its body as the site renders it.</summary>
internal sealed record WpPost(
    long Id,
    string Title,
    string Slug,
    Uri? Link,
    DateTime? Local,
    DateTimeOffset? Published,
    DateTimeOffset? Modified,
    long Author,
    long Parent,
    long MenuOrder,
    string ContentHtml,
    bool Protected,
    IReadOnlyList<long> Categories,
    IReadOnlyList<long> Tags,
    long FeaturedMedia = 0,
    Uri? CoverUrl = null)
{
    /// <summary>The fields asked for (<c>_fields</c>), so that a list carries nothing the files do not use.</summary>
    public const string Fields = "id,date,date_gmt,modified_gmt,slug,link,title,content,author,parent,menu_order,categories,tags,featured_media,jetpack_featured_media_url";

    /// <summary>The title as text (the API gives it as HTML, entities and all), else the slug, else its id.</summary>
    public string Name => Title.Length > 0 ? Title : Slug.Length > 0 ? Slug : $"Untitled {Id.ToString(CultureInfo.InvariantCulture)}";

    public static WpPost? From(JsonElement e)
    {
        if (WpJson.Long(e, "id") is not { } id)
        {
            return null;
        }

        var title = SafeText(WpJson.Rendered(e, "title"));
        return new WpPost(
            id,
            title,
            WpJson.Str(e, "slug") ?? "",
            Uri.TryCreate(WpJson.Str(e, "link"), UriKind.Absolute, out var link) ? link : null,
            WpJson.Local(e, "date"),
            WpJson.Utc(e, "date_gmt"),
            WpJson.Utc(e, "modified_gmt"),
            WpJson.Long(e, "author") ?? 0,
            WpJson.Long(e, "parent") ?? 0,
            WpJson.Long(e, "menu_order") ?? 0,
            WpJson.Rendered(e, "content"),
            WpJson.Bool(WpJson.Obj(e, "content"), "protected"),
            WpJson.Ids(e, "categories"),
            WpJson.Ids(e, "tags"),
            WpJson.Long(e, "featured_media") ?? 0,
            Uri.TryCreate(WpJson.Str(e, "jetpack_featured_media_url"), UriKind.Absolute, out var cover) ? cover : null);
    }

    /// <summary>A title's HTML as plain text on one line: tags dropped, entities decoded.</summary>
    internal static string SafeText(string html)
        => AnyFS.Sdk.SafeNames.OneLine(WebUtility.HtmlDecode(WpHtml.StripTags(html)));
}

/// <summary>A file in the media library.</summary>
internal sealed record WpMedia(
    long Id,
    string Title,
    Uri SourceUrl,
    string? MimeType,
    string? File,
    long? FileSize,
    DateTimeOffset? Published,
    DateTimeOffset? Modified,
    IReadOnlyList<Uri>? Variants = null)
{
    public const string Fields = "id,date_gmt,modified_gmt,title,source_url,mime_type,media_details";

    public static WpMedia? From(JsonElement e)
    {
        if (WpJson.Long(e, "id") is not { } id || !Uri.TryCreate(WpJson.Str(e, "source_url"), UriKind.Absolute, out var source))
        {
            return null;
        }

        var details = WpJson.Obj(e, "media_details");
        return new WpMedia(
            id,
            WpPost.SafeText(WpJson.Rendered(e, "title")),
            source,
            WpJson.Str(e, "mime_type"),
            WpJson.Str(details, "file"),
            WpJson.Long(details, "filesize"),
            WpJson.Utc(e, "date_gmt"),
            WpJson.Utc(e, "modified_gmt"),
            VariantsOf(details, source));
    }

    /// <summary>
    /// The other addresses the same picture is shown at: each size WordPress made of it (<c>photo-768x1024.jpg</c>), and the
    /// original a big image was scaled down from (<c>original_image</c>, beside the file).
    /// </summary>
    private static List<Uri> VariantsOf(JsonElement details, Uri source)
    {
        var variants = new List<Uri>();
        var sizes = WpJson.Obj(details, "sizes");
        if (sizes.ValueKind == JsonValueKind.Object)
        {
            foreach (var size in sizes.EnumerateObject())
            {
                if (Uri.TryCreate(WpJson.Str(size.Value, "source_url"), UriKind.Absolute, out var sized))
                {
                    variants.Add(sized);
                }
            }
        }

        if (WpJson.Str(details, "original_image") is { Length: > 0 } original && Uri.TryCreate(source, Uri.EscapeDataString(original), out var originalUri))
        {
            variants.Add(originalUri);
        }

        return variants;
    }

    /// <summary>
    /// Where the file sits under the uploads folder, as segments: <c>2026</c>, <c>03</c>, <c>photo.jpg</c>. From the media's own
    /// record where it says (<c>media_details.file</c>), else from its address past <c>/uploads/</c>, else its last segment alone.
    /// </summary>
    public IReadOnlyList<string> UploadPath()
    {
        var relative = File;
        if (string.IsNullOrWhiteSpace(relative))
        {
            var path = Uri.UnescapeDataString(SourceUrl.AbsolutePath);
            var at = path.LastIndexOf("/uploads/", StringComparison.OrdinalIgnoreCase);
            relative = at >= 0 ? path[(at + "/uploads/".Length)..] : path[(path.LastIndexOf('/') + 1)..];
        }

        var segments = relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Where(s => s is not "." and not "..").ToList();
        return segments.Count == 0 ? new[] { $"media-{Id.ToString(CultureInfo.InvariantCulture)}" } : segments;
    }
}

/// <summary>An approved comment.</summary>
internal sealed record WpComment(long Id, long Post, long Parent, string Author, DateTimeOffset? Date, string ContentHtml)
{
    public const string Fields = "id,post,parent,author_name,date_gmt,content";

    public static WpComment? From(JsonElement e)
        => WpJson.Long(e, "id") is { } id && WpJson.Long(e, "post") is { } post
            ? new WpComment(id, post, WpJson.Long(e, "parent") ?? 0, WebUtility.HtmlDecode(WpJson.Str(e, "author_name") ?? ""), WpJson.Utc(e, "date_gmt"), WpJson.Rendered(e, "content"))
            : null;
}

/// <summary>The names the posts' and pages' numbers stand for: authors, categories, tags. Any of them may be empty (a site that hides its users).</summary>
internal sealed record WpLookups(IReadOnlyDictionary<long, string> Authors, IReadOnlyDictionary<long, string> Categories, IReadOnlyDictionary<long, string> Tags)
{
    public static readonly WpLookups None = new(new Dictionary<long, string>(), new Dictionary<long, string>(), new Dictionary<long, string>());
}

/// <summary>
/// The media library as the tree shows it: where each file is (<c>Media/2026/03/photo.jpg</c>), found by its id or by any
/// address the site shows it at, a resized copy's among them. How a post's cover and images point at the files beside it.
/// </summary>
internal sealed partial class WpMediaIndex
{
    public static readonly WpMediaIndex Empty = new();

    private readonly Dictionary<long, (WpMedia Media, string? Path)> _byId = new();
    private readonly Dictionary<string, long> _byAddress = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A media file, and its path in the tree where the tree shows it (null where the Media folder is not shown).</summary>
    public void Add(WpMedia media, string? path)
    {
        _byId[media.Id] = (media, path);
        foreach (var address in (media.Variants ?? Array.Empty<Uri>()).Prepend(media.SourceUrl))
        {
            _byAddress.TryAdd(Key(address), media.Id);
        }
    }

    public (WpMedia Media, string? Path)? ById(long id) => _byId.TryGetValue(id, out var found) ? found : null;

    /// <summary>
    /// The media an image shows: by Gutenberg's <c>wp-image-123</c> class where it has one, else by its address (any of the
    /// sizes, or what is left with a size suffix like <c>-768x1024</c> or <c>-scaled</c> taken off).
    /// </summary>
    public (WpMedia Media, string? Path)? Find(string address, string? cssClass)
    {
        if (cssClass is not null && ImageClass().Match(cssClass) is { Success: true } m && long.TryParse(m.Groups[1].Value, out var id) && ById(id) is { } byClass)
        {
            return byClass;
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var key = Key(uri);
        if (_byAddress.TryGetValue(key, out var exact))
        {
            return ById(exact);
        }

        var unsized = SizeSuffix().Replace(key, "");
        return unsized != key && _byAddress.TryGetValue(unsized, out var original) ? ById(original) : null;
    }

    /// <summary>An address as the index knows it: host and path alone, unescaped (http and https, any query, are one).</summary>
    private static string Key(Uri address) => address.Host + Uri.UnescapeDataString(address.AbsolutePath);

    [System.Text.RegularExpressions.GeneratedRegex(@"\bwp-image-(\d+)\b")]
    private static partial System.Text.RegularExpressions.Regex ImageClass();

    [System.Text.RegularExpressions.GeneratedRegex(@"-(?:\d+x\d+|scaled)(?=\.[A-Za-z0-9]+$)")]
    private static partial System.Text.RegularExpressions.Regex SizeSuffix();
}
