using System.Runtime.CompilerServices;
using System.Text.Json;
using AnyFS.Sdk;
using Microsoft.Extensions.Logging;

namespace AnyFS.Sources.WordPress;

/// <summary>
/// A self-hosted WordPress site (type <c>wordpress</c>), read-only and anonymous:
/// <code>
/// Site.md                              the site's name, tagline and API
/// Posts/2026/2026-03-14 Title.md       each published post, by the year it was published
/// Pages/About.md                       each published page; one with pages below it a folder:
/// Pages/Services/Services.md             its own Markdown beside theirs
/// Pages/Services/Consulting.md
/// Media/2026/03/photo.jpg              the media library, as the uploads folder holds it
/// </code>
/// Each section is read whole from the REST API the first time it is opened (a post's body comes with it, so every size is
/// known), used for "Read the site again after" minutes and then read again behind the answers already given
/// (<see cref="Refreshing{T}"/>). Media files are read from the site as they are opened, spooled to the cache.
/// </summary>
public sealed class WordPressSource : SourceBase, ICountable
{
    private const int HeadsAtATime = 8;

    private readonly WordPressSettings _settings;
    private readonly Func<HttpMessageHandler>? _handler;
    private readonly CancellationTokenSource _stopping = new();
    private WpApi? _api;
    private SpoolCache? _spool;
    private WpFolder? _root;
    private Refreshing<WpSection>? _posts;
    private Refreshing<WpSection>? _pages;
    private Refreshing<WpSection>? _media;
    private Refreshing<WpLookups>? _lookups;
    private Refreshing<IReadOnlyDictionary<long, IReadOnlyList<WpComment>>>? _comments;

    // the sections the site keeps to signed-in users (WordPress.com's media library): left out of the tree
    private readonly HashSet<string> _withheld = new(StringComparer.OrdinalIgnoreCase);

    public WordPressSource(WordPressSettings settings)
        : this(settings, handler: null)
    {
    }

    /// <summary>For tests: the requests go through <paramref name="handler"/>'s handlers rather than the network.</summary>
    internal WordPressSource(WordPressSettings settings, Func<HttpMessageHandler>? handler)
    {
        _settings = settings;
        _handler = handler;
    }

    public override SourceCapabilities Capabilities => new(CanWrite: false, CaseInsensitive: true);

    // the tile follows each read of the site as it ends (Refreshing's succeeded and failed), not the calls made of the source,
    // most of which are answered from what was read and ask nothing
    protected override bool HealthFollowsCalls => false;

    private WpApi Api => _api ?? throw VfsException.Unavailable("the WordPress site has not been opened yet");

    private string Host => _settings.Url?.Host ?? "the site";

    /// <summary>What relative links in the site's HTML are relative to.</summary>
    private Uri SiteUrl => _settings.Url ?? throw VfsException.Unavailable("the WordPress site has not been opened yet");

    protected override async Task OnInitialiseAsync(CancellationToken ct)
    {
        var url = _settings.Url ?? throw new SourceFailedException("The address is not an http or https address.", permanent: true);
        _api = new WpApi(url, _handler?.Invoke() ?? WpApi.CreateHandler(_settings.TrustAnyCertificate, Context.UpstreamWatcher));
        Context.ReportProgress($"Looking for the WordPress REST API at {url.Host}");
        WpSiteInfo site;
        try
        {
            site = await _api.DiscoverAsync(ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new SourceFailedException($"Could not reach {url.Host}: {ex.Message}", permanent: false, ex);
        }

        _spool = new SpoolCache(Path.Combine(Context.CacheDirectory, "spool"), logger: Logger);
        var every = _settings.Refresh;
        var stopping = _stopping.Token;
        _lookups = new Refreshing<WpLookups>(ReadLookupsAsync, every, stopping, Failed);
        _comments = new Refreshing<IReadOnlyDictionary<long, IReadOnlyList<WpComment>>>(ReadCommentsAsync, every, stopping, Failed);
        _posts = new Refreshing<WpSection>(ReadPostsAsync, every, stopping, Failed, Succeeded);
        _pages = new Refreshing<WpSection>(ReadPagesAsync, every, stopping, Failed, Succeeded);
        _media = new Refreshing<WpSection>(ReadMediaAsync, every, stopping, Failed, Succeeded);

        // a section the site will not list for anonymous readers is left out, said once here rather than on every opening
        foreach (var (name, route) in new[] { (WpDocuments.PostsFolder, "wp/v2/posts"), (WpDocuments.PagesFolder, "wp/v2/pages"), (WpDocuments.MediaFolder, "wp/v2/media") })
        {
            try
            {
                await _api.TotalAsync(route, ct).ConfigureAwait(false);
            }
            catch (VfsException ex) when (ex.Error is VfsError.AccessDenied)
            {
                _withheld.Add(name);
                Logger.LogWarning("wordpress: {Site} keeps {Section} to signed-in users; it is left out ({Why})", url, name, ex.Message);
            }
        }

        // the root is known at once: the site's own file and a folder per section shown
        _root = new WpFolder("");
        _root.Add(new WpText(WpDocuments.SiteFile, WpDocuments.Site(site, url, _api.Root, _api.HostedSite, _withheld.Order(StringComparer.Ordinal).ToList()), modified: null));
        foreach (var (name, _) in Sections())
        {
            _root.Add(new WpFolder(name));
        }

        if (!Sections().Any())
        {
            throw new SourceFailedException($"{url} shows none of Posts, Pages and Media to anonymous readers: each is kept to signed-in users.", permanent: true);
        }

        Logger.LogInformation("wordpress: serving {Site} ({Name}) through {Api}", url, site.Name, _api.Root);
    }

    public override async IAsyncEnumerable<VfsEntry> ListAsync(string path, [EnumeratorCancellation] CancellationToken ct)
    {
        path = VfsPath.Normalize(path);
        var node = await ResolveAsync(path, ct).ConfigureAwait(false);
        if (node is not WpFolder folder)
        {
            throw VfsException.NotADirectory(path);
        }

        foreach (var child in folder.Children)
        {
            yield return child.Entry;
        }
    }

    public override async Task<VfsEntry?> StatAsync(string path, CancellationToken ct)
    {
        path = VfsPath.Normalize(path);
        if (path.Length == 0)
        {
            return VfsEntry.Directory("");
        }

        try
        {
            return (await ResolveAsync(path, ct).ConfigureAwait(false)).Entry;
        }
        catch (VfsException ex) when (ex.Error is VfsError.NotFound or VfsError.NotADirectory)
        {
            return null;
        }
    }

    public override async Task<IVfsFile> OpenAsync(string path, VfsOpenMode mode, CancellationToken ct)
    {
        path = VfsPath.Normalize(path);
        if (mode.IsWrite())
        {
            throw VfsException.NotSupported("writing to a WordPress source");
        }

        var node = await ResolveAsync(path, ct).ConfigureAwait(false);
        switch (node)
        {
            case WpText text:
                return new BytesVfsFile(text.Content);
            case WpMediaFile media:
                var spool = _spool ?? throw VfsException.Unavailable("the WordPress site has not been opened yet");
                return await spool.OpenAsync(media.SpoolKey, media.Length, t => Api.OpenAsync(media.Media.SourceUrl, t), ct).ConfigureAwait(false);
            default:
                throw VfsException.IsADirectory(path);
        }
    }

    /// <summary>Reads every section shown, so the count is the whole tree's.</summary>
    public async Task CountFilesAsync(CancellationToken ct)
    {
        foreach (var (name, section) in Sections())
        {
            Context.ReportProgress($"Reading {name}");
            try
            {
                await section.GetAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogWarning(ex, "wordpress: {Section} could not be read for the count", name);
            }
        }

        Recount();
    }

    public override async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_spool is not null)
        {
            await _spool.DisposeAsync().ConfigureAwait(false);
        }

        _api?.Dispose();
        _stopping.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>The sections shown, in the order of the settings.</summary>
    private IEnumerable<(string Name, Refreshing<WpSection> Section)> Sections()
    {
        if (_settings.Posts && _posts is not null && !_withheld.Contains(WpDocuments.PostsFolder))
        {
            yield return (WpDocuments.PostsFolder, _posts);
        }

        if (_settings.Pages && _pages is not null && !_withheld.Contains(WpDocuments.PagesFolder))
        {
            yield return (WpDocuments.PagesFolder, _pages);
        }

        if (_settings.Media && _media is not null && !_withheld.Contains(WpDocuments.MediaFolder))
        {
            yield return (WpDocuments.MediaFolder, _media);
        }
    }

    /// <summary>The node at <paramref name="path"/>: the root's, else down from its section's tree, read first where it has not been.</summary>
    private async Task<WpNode> ResolveAsync(string path, CancellationToken ct)
    {
        var root = _root ?? throw VfsException.Unavailable("the WordPress site has not been opened yet");
        if (path.Length == 0)
        {
            return root;
        }

        var segments = VfsPath.Split(path);
        var top = root.Child(segments[0]) ?? throw VfsException.NotFound(path);
        if (top is not WpFolder)
        {
            return segments.Length == 1 ? top : throw VfsException.NotADirectory(path);
        }

        var section = Sections().FirstOrDefault(s => s.Name.Equals(segments[0], StringComparison.OrdinalIgnoreCase)).Section
            ?? throw VfsException.NotFound(path);
        WpNode node;
        try
        {
            node = (await section.GetAsync(ct).ConfigureAwait(false)).Root;
        }
        catch (Exception ex) when (ex is not VfsException and not OperationCanceledException)
        {
            throw VfsException.Unavailable($"{Host}: {ex.Message}");
        }

        for (var i = 1; i < segments.Length; i++)
        {
            if (node is not WpFolder folder)
            {
                throw VfsException.NotADirectory(path);
            }

            node = folder.Child(segments[i]) ?? throw VfsException.NotFound(path);
        }

        return node;
    }

    private async Task<WpSection> ReadPostsAsync(CancellationToken ct)
    {
        var lookups = _lookups!.GetAsync(ct);
        var comments = CommentsAsync(ct);
        var media = MediaIndexAsync(ct);
        var posts = (await Api.ListAllAsync("wp/v2/posts", WpPost.Fields, ct).ConfigureAwait(false)).Select(WpPost.From).OfType<WpPost>().ToList();
        var names = await lookups.ConfigureAwait(false);
        var byPost = await comments.ConfigureAwait(false);
        var index = await media.ConfigureAwait(false);

        var root = new WpFolder(WpDocuments.PostsFolder);
        foreach (var year in posts.GroupBy(p => p.Local?.Year ?? p.Published?.Year).OrderBy(g => g.Key))
        {
            var folder = root.Folder(year.Key?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "Undated");
            var ordered = year.OrderBy(p => p.Local).ThenBy(p => p.Id).ToList();
            var fileNames = SafeNames.Unique(ordered.Select(WpDocuments.PostFileName).ToList());
            var links = new WpLinks(index, $"{WpDocuments.PostsFolder}/{folder.Name}");
            for (var i = 0; i < ordered.Count; i++)
            {
                var post = ordered[i];
                folder.Add(new WpText(fileNames[i], WpDocuments.Post(post, names, byPost?.GetValueOrDefault(post.Id), SiteUrl, links), post.Modified, post.Published));
            }
        }

        return WpSection.Of(root);
    }

    private async Task<WpSection> ReadPagesAsync(CancellationToken ct)
    {
        var lookups = _lookups!.GetAsync(ct);
        var comments = CommentsAsync(ct);
        var media = MediaIndexAsync(ct);
        var pages = (await Api.ListAllAsync("wp/v2/pages", WpPost.Fields, ct).ConfigureAwait(false)).Select(WpPost.From).OfType<WpPost>().ToList();
        var names = await lookups.ConfigureAwait(false);
        var byPost = await comments.ConfigureAwait(false);
        var index = await media.ConfigureAwait(false);

        // a page whose parent is not shown (a private or draft one) is shown at the top
        var ids = pages.Select(p => p.Id).ToHashSet();
        var children = pages.Where(p => p.Parent != 0 && ids.Contains(p.Parent)).ToLookup(p => p.Parent);
        var root = new WpFolder(WpDocuments.PagesFolder);
        var placed = new HashSet<long>();

        void Place(WpFolder folder, string folderPath, IEnumerable<WpPost> here, string? reserved)
        {
            var links = new WpLinks(index, folderPath);
            var ordered = here.Where(p => placed.Add(p.Id)).OrderBy(p => p.MenuOrder).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id).ToList();
            var raw = ordered.Select(p => children[p.Id].Any() ? WpDocuments.Title(p) : WpDocuments.Title(p) + ".md").ToList();
            var unique = SafeNames.Unique(raw, reserved is null ? null : new[] { reserved });
            for (var i = 0; i < ordered.Count; i++)
            {
                var page = ordered[i];
                var document = new WpText(children[page.Id].Any() ? unique[i] + ".md" : unique[i], WpDocuments.Post(page, names, byPost?.GetValueOrDefault(page.Id), SiteUrl, children[page.Id].Any() ? new WpLinks(index, $"{folderPath}/{unique[i]}") : links), page.Modified, page.Published);
                if (children[page.Id].Any())
                {
                    var own = folder.Folder(unique[i]);
                    own.Add(document);
                    Place(own, $"{folderPath}/{own.Name}", children[page.Id], document.Name);
                }
                else
                {
                    folder.Add(document);
                }
            }
        }

        Place(root, WpDocuments.PagesFolder, pages.Where(p => p.Parent == 0 || !ids.Contains(p.Parent)), reserved: null);

        // a loop of parents (which WordPress should not allow) leaves its pages unplaced: they go at the top
        Place(root, WpDocuments.PagesFolder, pages.Where(p => !placed.Contains(p.Id)).ToList(), reserved: null);
        return WpSection.Of(root);
    }

    private async Task<WpSection> ReadMediaAsync(CancellationToken ct)
    {
        var media = (await Api.ListAllAsync("wp/v2/media", WpMedia.Fields, ct).ConfigureAwait(false)).Select(WpMedia.From).OfType<WpMedia>().ToList();
        var index = new WpMediaIndex();
        if (!_settings.Media)
        {
            // no Media folder: read for the posts' covers alone, which then link to the site
            foreach (var m in media)
            {
                index.Add(m, path: null);
            }

            return WpSection.Of(new WpFolder(WpDocuments.MediaFolder)) with { Media = index };
        }

        // a file uploaded before WordPress 6.0 has no size in its record: a HEAD request says it
        var lengths = new Dictionary<long, long>();
        foreach (var m in media)
        {
            if (m.FileSize is { } size)
            {
                lengths[m.Id] = size;
            }
        }

        var unsized = media.Where(m => m.FileSize is null).ToList();
        if (unsized.Count > 0)
        {
            var found = new System.Collections.Concurrent.ConcurrentDictionary<long, long>();
            await Bounded.ForEachAsync(unsized, HeadsAtATime, ct, async (m, t) =>
            {
                try
                {
                    if (await Api.LengthAsync(m.SourceUrl, t).ConfigureAwait(false) is { } length)
                    {
                        found[m.Id] = length;
                    }
                }
                catch (HttpRequestException ex)
                {
                    Logger.LogDebug(ex, "wordpress: no size for media {Id} ({Url})", m.Id, m.SourceUrl);
                }
            }).ConfigureAwait(false);
            foreach (var (id, length) in found)
            {
                lengths[id] = length;
            }
        }

        var missing = media.Count(m => !lengths.ContainsKey(m.Id));
        if (missing > 0)
        {
            Logger.LogWarning("wordpress: {Count} media files left out: the site gives no size for them and answers no HEAD request with one", missing);
        }

        // folders first, so that a file's name is not one a folder beside it has
        var root = new WpFolder(WpDocuments.MediaFolder);
        var pending = new Dictionary<WpFolder, (string Path, List<(string Name, WpMedia Media)> Files)>();
        foreach (var m in media.Where(m => lengths.ContainsKey(m.Id)).OrderBy(m => m.Id))
        {
            var path = m.UploadPath();
            var folder = root;
            var folderPath = WpDocuments.MediaFolder;
            foreach (var segment in path.Take(path.Count - 1))
            {
                folder = folder.Folder(SafeNames.Safe(segment));
                folderPath += "/" + folder.Name;
            }

            if (!pending.TryGetValue(folder, out var here))
            {
                pending[folder] = here = (folderPath, new List<(string Name, WpMedia Media)>());
            }

            here.Files.Add((path[^1], m));
        }

        foreach (var (folder, (folderPath, files)) in pending)
        {
            var names = SafeNames.Unique(files.Select(f => f.Name).ToList(), folder.Folders.Select(f => f.Name));
            for (var i = 0; i < files.Count; i++)
            {
                folder.Add(new WpMediaFile(names[i], files[i].Media, lengths[files[i].Media.Id]));
                index.Add(files[i].Media, $"{folderPath}/{names[i]}");
            }
        }

        // one left out of the tree (no size) is still a cover, linked to the site
        foreach (var m in media.Where(m => !lengths.ContainsKey(m.Id)))
        {
            index.Add(m, path: null);
        }

        return WpSection.Of(root) with { Media = index };
    }

    /// <summary>
    /// Where the media library's files are, for the posts' and pages' links: read with the Media section (whether or not it
    /// is shown). Where it cannot be read, the documents keep the site's addresses rather than failing with it.
    /// </summary>
    private async Task<WpMediaIndex> MediaIndexAsync(CancellationToken ct)
    {
        if (_withheld.Contains(WpDocuments.MediaFolder))
        {
            return WpMediaIndex.Empty;
        }

        try
        {
            return (await _media!.GetAsync(ct).ConfigureAwait(false)).Media ?? WpMediaIndex.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "wordpress: the media library could not be read; covers and images link to the site");
            return WpMediaIndex.Empty;
        }
    }

    private async Task<WpLookups> ReadLookupsAsync(CancellationToken ct)
    {
        var authors = NamesAsync("wp/v2/users", ct);
        var categories = NamesAsync("wp/v2/categories", ct);
        var tags = NamesAsync("wp/v2/tags", ct);
        return new WpLookups(await authors.ConfigureAwait(false), await categories.ConfigureAwait(false), await tags.ConfigureAwait(false));
    }

    /// <summary>Each item's name by its id; empty where the site will not list them (many hide their users), which costs only the names.</summary>
    private async Task<IReadOnlyDictionary<long, string>> NamesAsync(string route, CancellationToken ct)
    {
        try
        {
            var items = await Api.ListAllAsync(route, "id,name", ct).ConfigureAwait(false);
            var names = new Dictionary<long, string>();
            foreach (var item in items)
            {
                if (WpJson.Long(item, "id") is { } id && WpJson.Str(item, "name") is { Length: > 0 } name)
                {
                    names[id] = System.Net.WebUtility.HtmlDecode(name);
                }
            }

            return names;
        }
        catch (Exception ex) when (ex is VfsException or HttpRequestException or JsonException)
        {
            Logger.LogDebug(ex, "wordpress: {Route} not listed; its names are left out", route);
            return new Dictionary<long, string>();
        }
    }

    /// <summary>The comments by post, or null where they are not shown.</summary>
    private async Task<IReadOnlyDictionary<long, IReadOnlyList<WpComment>>?> CommentsAsync(CancellationToken ct)
        => _settings.Comments ? await _comments!.GetAsync(ct).ConfigureAwait(false) : null;

    private async Task<IReadOnlyDictionary<long, IReadOnlyList<WpComment>>> ReadCommentsAsync(CancellationToken ct)
    {
        try
        {
            var comments = (await Api.ListAllAsync("wp/v2/comments", WpComment.Fields, ct).ConfigureAwait(false)).Select(WpComment.From).OfType<WpComment>();
            return comments.GroupBy(c => c.Post).ToDictionary(g => g.Key, g => (IReadOnlyList<WpComment>)g.OrderBy(c => c.Date).ThenBy(c => c.Id).ToList());
        }
        catch (Exception ex) when (ex is VfsException { Error: VfsError.AccessDenied or VfsError.NotFound })
        {
            // a site with comments closed to the API: the posts are shown without them
            Logger.LogDebug(ex, "wordpress: comments not listed");
            return new Dictionary<long, IReadOnlyList<WpComment>>();
        }
    }

    private void Succeeded()
    {
        MarkHealthy();
        Recount();
    }

    private void Failed(Exception ex)
    {
        Logger.LogWarning(ex, "wordpress: reading {Host} failed", Host);
        MarkDegraded($"{Host}: {ex.Message}");
    }

    /// <summary>The count from the sections read so far: whole once every section shown has been read.</summary>
    private void Recount()
    {
        var sections = Sections().ToList();
        long files = _root?.Children.OfType<WpFile>().Count() ?? 0;
        long folders = sections.Count;
        var all = true;
        foreach (var (_, section) in sections)
        {
            if (section.Current is { } read)
            {
                files += read.Files;
                folders += read.Folders;
            }
            else
            {
                all = false;
            }
        }

        Counters.Set(files, folders, all ? EnumerationState.Complete : EnumerationState.InProgress);
    }
}
