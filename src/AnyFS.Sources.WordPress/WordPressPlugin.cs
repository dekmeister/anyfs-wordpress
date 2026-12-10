using System.Diagnostics.CodeAnalysis;
using AnyFS.Sdk;

namespace AnyFS.Sources.WordPress;

/// <summary>
/// WordPress (type <c>wordpress</c>, folder <c>wordpress</c>): a self-hosted WordPress site's public posts, pages and media,
/// read-only, through the REST API with no sign-in. Written as a third-party plugin against <c>AnyFS.Sdk</c> alone, so that
/// it can move into AnyFS as a built-in source with its type id and settings unchanged.
/// </summary>
public sealed class WordPressPlugin : ISourcePlugin, IValidatable, ITestable
{
    public string TypeId => "wordpress";

    public string DisplayName => "WordPress";

    public string Description => "A WordPress site's public posts and pages as Markdown, with their comments, and its media library, read through the REST API with no sign-in: your own WordPress, or a site hosted on WordPress.com (whose media library needs a sign-in, so is not shown). Read-only.";

    public string TypeFolder => "wordpress";

    public Stream? OpenIcon() => null;

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
    public Type SettingsType => typeof(WordPressSettings);

    public object CreateDefaultSettings() => new WordPressSettings();

    public ISource CreateSource(object settings) => new WordPressSource((WordPressSettings)settings);

    /// <summary>The site's host, and its folder where it is in one: <c>blog.example.com</c>, <c>example.com blog</c>.</summary>
    public string? SuggestName(object settings)
    {
        if (((WordPressSettings)settings).Url is not { } url)
        {
            return null;
        }

        var folder = url.AbsolutePath.Trim('/').Replace('/', ' ');
        var safe = SafeNames.Suggested(folder.Length == 0 ? url.Host : $"{url.Host} {folder}");
        return safe.Length == 0 ? null : safe;
    }

    /// <summary>The address is stored tidied (<see cref="WordPressSettings.Tidy"/>).</summary>
    public void NormaliseSettings(object settings)
    {
        var s = (WordPressSettings)settings;
        s.Address = s.Url?.AbsoluteUri ?? (s.Address ?? "").Trim();
    }

    public IEnumerable<ValidationMessage> Validate(object settings)
    {
        var s = (WordPressSettings)settings;
        if (s.Url is null)
        {
            yield return new ValidationMessage("The address is an http or https address, like https://blog.example.com.", nameof(WordPressSettings.Address));
        }

        if (!s.Posts && !s.Pages && !s.Media)
        {
            yield return new ValidationMessage("Show at least one of Posts, Pages and Media.", nameof(WordPressSettings.Posts));
        }

        if (s.RefreshMinutes is < 1 or > 7 * 24 * 60)
        {
            yield return new ValidationMessage("Read the site again after must be between 1 and 10080 minutes (a week).", nameof(WordPressSettings.RefreshMinutes));
        }
    }

    public Task<TestResult> TestAsync(object settings, IProgress<string> progress, CancellationToken ct)
        => TestAsync((WordPressSettings)settings, progress, handler: null, ct);

    /// <summary>Finds the site's REST API the way the source will, and counts what the source would show.</summary>
    internal static async Task<TestResult> TestAsync(WordPressSettings s, IProgress<string> progress, HttpMessageHandler? handler, CancellationToken ct)
    {
        if (s.Url is not { } url)
        {
            return new TestResult(false, "The address is not an http or https address.");
        }

        try
        {
            using var api = new WpApi(url, handler ?? WpApi.CreateHandler(s.TrustAnyCertificate, watcher: null));
            progress.Report($"Looking for the WordPress REST API at {url.Host}");
            var site = await api.DiscoverAsync(ct).ConfigureAwait(false);
            progress.Report("Found it; counting what the source would show");
            var counts = new List<string>();
            var withheld = new List<string>();
            foreach (var (shown, route, what) in new[] { (s.Posts, "wp/v2/posts", "post"), (s.Pages, "wp/v2/pages", "page"), (s.Media, "wp/v2/media", "media file") })
            {
                if (!shown)
                {
                    continue;
                }

                try
                {
                    counts.Add(Count(await api.TotalAsync(route, ct).ConfigureAwait(false), what));
                }
                catch (VfsException ex) when (ex.Error is VfsError.AccessDenied)
                {
                    withheld.Add(what + "s");
                }
            }

            var name = site.Name.Length == 0 ? url.Host : $"\"{site.Name}\"";
            var hosted = api.HostedSite is null ? "" : $" (hosted on WordPress.com as {api.HostedSite})";
            var shows = counts.Count == 0 ? "nothing to anonymous readers" : string.Join(", ", counts);
            var left = withheld.Count == 0 ? "" : $" Not shown: {string.Join(" and ", withheld)}, which the site keeps to signed-in users.";
            return new TestResult(counts.Count > 0, $"Found {name}{hosted}, its REST API at {api.Root}. The source shows {shows}.{left}");
        }
        catch (SourceFailedException ex)
        {
            return new TestResult(false, ex.Message);
        }
        catch (VfsException ex)
        {
            return new TestResult(false, ex.Message);
        }
        catch (HttpRequestException ex)
        {
            return new TestResult(false, $"Could not reach {url.Host}: {ex.Message}");
        }
    }

    private static string Count(long? n, string what) => n switch
    {
        null => $"an unknown number of {what}s",
        1 => $"1 {what}",
        _ => $"{n:N0} {what}s",
    };
}
