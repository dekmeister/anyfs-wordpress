using System.Globalization;
using System.Text;

namespace AnyFS.Sources.WordPress;

/// <summary>
/// The Markdown a WordPress source makes of a post or page, in the shape AnyFS's other sources use: its address on the
/// first line, its title, a block of <c>**Label:** value</c> lines, a rule, its body, then its comments, oldest first.
/// </summary>
internal static class WpDocuments
{
    public const string PostsFolder = "Posts";
    public const string PagesFolder = "Pages";
    public const string MediaFolder = "Media";
    public const string SiteFile = "Site.md";

    /// <summary>A post's file: <c>2026-03-14 Title.md</c> (the day as the site has it, in its own time zone).</summary>
    public static string PostFileName(WpPost post)
        => post.Local is { } day ? $"{day:yyyy-MM-dd} {Title(post)}.md" : $"{Title(post)}.md";

    /// <summary>A page's name (a file adds <c>.md</c>).</summary>
    public static string Title(WpPost post) => AnyFS.Sdk.SafeNames.Title(post.Name, 120);

    public static byte[] Site(WpSiteInfo site, Uri address, Uri apiRoot, string? hostedSite = null, IReadOnlyCollection<string>? withheld = null)
    {
        var sb = new StringBuilder();
        sb.Append((site.Home ?? address).AbsoluteUri).Append("\n\n");
        sb.Append("# ").Append(site.Name.Length > 0 ? site.Name : address.Host).Append("\n\n");
        Line(sb, "Tagline", site.Description);
        Line(sb, "Time zone", site.TimeZone);
        Line(sb, "Hosted on", hostedSite is null ? null : $"WordPress.com, as {hostedSite}");
        Line(sb, "REST API", apiRoot.AbsoluteUri);
        Line(sb, "Not shown", withheld is { Count: > 0 } ? $"{string.Join(", ", withheld)}: the site keeps it to signed-in users" : null);
        return Bytes(sb);
    }

    /// <param name="comments">Its approved comments, oldest first; null leaves them out (the Comments setting off).</param>
    /// <param name="links">How its cover and images point at the media library's files, from where the document is.</param>
    public static byte[] Post(WpPost post, WpLookups lookups, IReadOnlyList<WpComment>? comments, Uri site, WpLinks links)
    {
        var sb = new StringBuilder();
        if (post.Link is { } link)
        {
            sb.Append(link.AbsoluteUri).Append("\n\n");
        }

        sb.Append("# ").Append(post.Name).Append("\n\n");
        Line(sb, "Published", Date(post.Published));
        Line(sb, "Last changed", post.Modified is { } m && m != post.Published ? Date(m) : null);
        Line(sb, "Author", lookups.Authors.GetValueOrDefault(post.Author));
        Line(sb, "Categories", Names(post.Categories, lookups.Categories));
        Line(sb, "Tags", Names(post.Tags, lookups.Tags));
        var cover = links.Cover(post.FeaturedMedia, post.CoverUrl);
        if (cover is { } c)
        {
            Line(sb, "Cover image", $"[{WpHtml.Escape(c.Name)}]({c.Link})");
        }

        sb.Append("\n---\n\n");
        if (cover is { } shown)
        {
            sb.Append("![Cover image](").Append(shown.Link).Append(")\n\n");
        }

        if (post.Protected)
        {
            sb.Append("*This is password protected on the site: its content is not shown to anonymous readers.*\n\n");
        }
        else
        {
            var body = WpHtml.ToMarkdown(post.ContentHtml, site, links.Relink);
            if (body.Length > 0)
            {
                sb.Append(body).Append("\n\n");
            }
        }

        if (comments is { Count: > 0 })
        {
            var byId = comments.ToDictionary(c => c.Id);
            sb.Append("## Comments\n");
            foreach (var comment in comments)
            {
                sb.Append("\n### ").Append(comment.Author.Length > 0 ? comment.Author : "Anonymous");
                if (Date(comment.Date) is { } when)
                {
                    sb.Append(", ").Append(when);
                }

                if (comment.Parent != 0 && byId.TryGetValue(comment.Parent, out var answered))
                {
                    sb.Append(" (reply to ").Append(answered.Author.Length > 0 ? answered.Author : "a comment").Append(')');
                }

                sb.Append("\n\n");
                var text = WpHtml.ToMarkdown(comment.ContentHtml, site);
                if (text.Length > 0)
                {
                    sb.Append(text).Append('\n');
                }
            }
        }

        return Bytes(sb);
    }

    /// <summary>A time as the documents write it, in this computer's time zone, as AnyFS's other sources do: <c>Fri 30 Oct 2026 14:02 (UTC+10:00)</c>.</summary>
    internal static string? Date(DateTimeOffset? time) => time?.ToLocalTime().ToString("ddd d MMM yyyy HH:mm '(UTC'zzz')'", CultureInfo.InvariantCulture);

    private static string? Names(IReadOnlyList<long> ids, IReadOnlyDictionary<long, string> names)
    {
        var known = ids.Select(id => names.GetValueOrDefault(id)).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        return known.Count == 0 ? null : string.Join(", ", known);
    }

    private static void Line(StringBuilder sb, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            sb.Append("**").Append(label).Append(":** ").Append(AnyFS.Sdk.SafeNames.OneLine(value)).Append("  \n");
        }
    }

    /// <summary>UTF-8 without a byte order mark, one line end at the end.</summary>
    private static byte[] Bytes(StringBuilder sb) => Encoding.UTF8.GetBytes(sb.ToString().TrimEnd('\n', ' ') + "\n");
}

/// <summary>
/// How a document points at media library files: by a path relative to the document's own folder where the tree shows the
/// Media folder (<c>../../Media/2026/03/photo.jpg</c>), so a Markdown viewer or a tool reading the mount opens the file
/// beside it; by the file's address on the site otherwise.
/// </summary>
internal sealed class WpLinks(WpMediaIndex media, string folder)
{
    /// <summary>
    /// The cover image's file name and link, or null where the post has none. Where the media library does not have it (not
    /// public, or not readable: WordPress.com keeps it to signed-in users), the address the post itself gives for it
    /// (Jetpack's <c>jetpack_featured_media_url</c>), as a file in the tree where it is one.
    /// </summary>
    public (string Name, string Link)? Cover(long id, Uri? address = null)
    {
        if (id != 0 && media.ById(id) is { } found)
        {
            return (Name(found), found.Path is { } path ? Relative(folder, path) : found.Media.SourceUrl.AbsoluteUri);
        }

        if (address is null)
        {
            return null;
        }

        var name = Uri.UnescapeDataString(address.AbsolutePath[(address.AbsolutePath.LastIndexOf('/') + 1)..]);
        return (name.Length > 0 ? name : "cover", Relink(address.AbsoluteUri, null) ?? address.AbsoluteUri);
    }

    /// <summary>A link or image's address, as the file in the tree it shows; null keeps the address (no such file, or no Media folder).</summary>
    public string? Relink(string address, string? cssClass)
        => media.Find(address, cssClass) is { Path: { } path } ? Relative(folder, path) : null;

    /// <summary>The path from folder <paramref name="from"/> to <paramref name="to"/>, both in the tree, each segment escaped as a Markdown link wants.</summary>
    internal static string Relative(string from, string to)
    {
        var a = from.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var b = to.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var common = 0;
        while (common < a.Length && common < b.Length - 1 && a[common].Equals(b[common], StringComparison.OrdinalIgnoreCase))
        {
            common++;
        }

        return string.Concat(Enumerable.Repeat("../", a.Length - common)) + string.Join('/', b.Skip(common).Select(Uri.EscapeDataString));
    }

    private static string Name((WpMedia Media, string? Path) found)
        => found.Path is { } path ? path[(path.LastIndexOf('/') + 1)..] : found.Media.UploadPath()[^1];
}
