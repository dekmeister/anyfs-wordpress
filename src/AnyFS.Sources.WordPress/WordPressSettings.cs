using AnyFS.Sdk;

namespace AnyFS.Sources.WordPress;

/// <summary>
/// A self-hosted WordPress site, read through its REST API as anyone may read it: no sign-in, so what the source
/// shows is what the public site shows (published posts and pages, the media library, approved comments).
/// </summary>
public sealed class WordPressSettings
{
    [Setting("Address", Required = true, Primary = true, Order = 0, Placeholder = "https://blog.example.com",
        Hint = "The site's address as the browser shows it. A site in a folder (https://example.com/blog) is given with its folder. A site hosted on WordPress.com is given by its own address too; its media library needs a sign-in, so it has no Media folder.")]
    public string Address { get; set; } = "";

    [Setting("Posts", Order = 1, Hint = "A Posts folder: a folder per year, each post one Markdown file named by the day it was published.")]
    public bool Posts { get; set; } = true;

    [Setting("Pages", Order = 2, Hint = "A Pages folder: each page a Markdown file, and a page with pages below it a folder holding its own Markdown and theirs.")]
    public bool Pages { get; set; } = true;

    [Setting("Media", Order = 3, Hint = "A Media folder: the media library's files by year and month, as the site's uploads folder holds them.")]
    public bool Media { get; set; } = true;

    [Setting("Comments", Order = 4, Hint = "Each post's and page's approved comments, oldest first, at the end of its Markdown.")]
    public bool Comments { get; set; } = true;

    [Setting("Read the site again after (minutes)", Advanced = true, Order = 5,
        Hint = "How long what was read of the site is used before it is read again. Folders keep answering from what was read while it is read again, so a change shows within this time and a little more.")]
    public int RefreshMinutes { get; set; } = 10;

    [Setting("Trust any certificate", Advanced = true, Order = 6,
        Hint = "Accept the site's HTTPS certificate whatever it is (a site with a self-signed one). Off for a real site.")]
    public bool TrustAnyCertificate { get; set; }

    /// <summary>The address tidied (<see cref="Tidy"/>), or null while it is no http(s) address.</summary>
    internal Uri? Url => Tidy(Address);

    internal TimeSpan Refresh => TimeSpan.FromMinutes(Math.Clamp(RefreshMinutes, 1, 7 * 24 * 60));

    /// <summary>
    /// The site's address: https:// where no scheme was given, no query or fragment, an admin or REST address cut back to
    /// the site it is on (<c>https://example.com/wp-admin/edit.php</c> is <c>https://example.com/</c>), a slash at the end.
    /// </summary>
    internal static Uri? Tidy(string? address)
    {
        var text = (address ?? "").Trim();
        if (text.Length == 0)
        {
            return null;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.Host.Length == 0)
        {
            return null;
        }

        var path = uri.AbsolutePath;
        foreach (var marker in new[] { "/wp-admin", "/wp-json", "/wp-login.php", "/index.php" })
        {
            var at = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (at >= 0)
            {
                path = path[..at];
            }
        }

        if (!path.EndsWith('/'))
        {
            path += "/";
        }

        // Not UriBuilder(scheme, host, port, path): the trimmed AnyFS host does not keep that constructor (MissingMethodException).
        return new UriBuilder(uri.Scheme, uri.Host, uri.Port) { Path = path }.Uri;
    }
}
