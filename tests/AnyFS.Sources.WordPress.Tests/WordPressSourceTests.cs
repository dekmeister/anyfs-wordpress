using System.Text;
using AnyFS.Sdk;
using AnyFS.Sdk.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace AnyFS.Sources.WordPress.Tests;

/// <summary>A small site the tests share the shape of: two years of posts, a page with a child page, two media files.</summary>
internal static class Sample
{
    public static FakeWordPress Site()
    {
        var wp = new FakeWordPress();
        wp.Posts.Add(FakeWordPress.Post(10, "Hello world", "2025-06-01T09:00:00", "<p>Welcome to <strong>WordPress</strong>. This is the first post.</p>", categories: [3], featuredMedia: 30));
        wp.Posts.Add(FakeWordPress.Post(14, "Pictures", "2025-07-01T09:00:00",
            "<figure class=\"wp-block-image\"><img src=\"" + FakeWordPress.Site + "wp-content/uploads/2026/03/photo-1024x683.jpg\" alt=\"A photo\" class=\"wp-image-30\"/></figure>"
            + "<p><img src=\"" + FakeWordPress.Site + "wp-content/uploads/2026/03/photo-300x200.jpg\" alt=\"classic\"></p>"
            + "<p><img src=\"https://elsewhere.example/cat.png\" alt=\"not ours\"></p>"));
        wp.Posts.Add(FakeWordPress.Post(11, "Second &amp; better", "2026-03-14T10:30:00", "<h2>Intro</h2><p>See <a href=\"/about/\">about</a>.</p><ul><li>one</li><li>two</li></ul>", tags: [7], modified: "2026-03-15T08:00:00"));
        wp.Posts.Add(FakeWordPress.Post(12, "Hello world", "2026-03-14T11:00:00", "<p>A second post of the same title on the same day.</p>"));
        wp.Pages.Add(FakeWordPress.Post(20, "About", "2025-01-01T00:00:00", "<p>About us.</p>"));
        wp.Pages.Add(FakeWordPress.Post(21, "Services", "2025-01-02T00:00:00", "<p>What we do.</p>"));
        wp.Pages.Add(FakeWordPress.Post(22, "Consulting", "2025-01-03T00:00:00", "<p>Advice.</p>", parent: 21, featuredMedia: 30));
        wp.Comments.Add(new { id = 100, post = 10, parent = 0, author_name = "Bob", date_gmt = "2025-06-02T00:00:00", content = new { rendered = "<p>Nice post!</p>" } });
        wp.Comments.Add(new { id = 101, post = 10, parent = 100, author_name = "Ada Author", date_gmt = "2025-06-03T00:00:00", content = new { rendered = "<p>Thanks.</p>" } });
        wp.Files["2026/03/photo.jpg"] = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        wp.Files["2019/01/old.pdf"] = Encoding.ASCII.GetBytes("%PDF-1.4 an old file uploaded before WordPress 6.0");
        wp.Media.Add(FakeWordPress.MediaItem(30, "2026/03/photo.jpg", "2026-03-14T10:00:00", filesize: 1000));
        wp.Media.Add(FakeWordPress.MediaItem(31, "2019/01/old.pdf", "2019-01-05T10:00:00", filesize: null));
        return wp;
    }

    public static async Task<(WordPressSource Source, TestSourceContext Context)> OpenAsync(FakeWordPress wp, Action<WordPressSettings>? configure = null)
    {
        var settings = new WordPressSettings { Address = FakeWordPress.Site };
        configure?.Invoke(settings);
        var source = new WordPressSource(settings, () => wp);
        var context = new TestSourceContext("wp");
        await source.InitialiseAsync(context, CancellationToken.None);
        return (source, context);
    }

    public static async Task<List<VfsEntry>> ListAsync(ISource source, string path)
    {
        var list = new List<VfsEntry>();
        await foreach (var e in source.ListAsync(path, CancellationToken.None))
        {
            list.Add(e);
        }

        return list;
    }

    public static async Task<string> ReadAsync(ISource source, string path)
    {
        await using var file = await source.OpenAsync(path, VfsOpenMode.Read, CancellationToken.None);
        var buffer = new byte[file.Length];
        await file.ReadFullyAsync(0, buffer, CancellationToken.None);
        return Encoding.UTF8.GetString(buffer);
    }
}

/// <summary>The SDK's contract, on a post's Markdown.</summary>
[TestClass]
public sealed class WordPressContractTests : SourceContractTests
{
    protected override async Task<SourceContractSetup> SetUpAsync()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Site());
        const string file = "Posts/2025/2025-06-01 Hello world.md";
        var bytes = Encoding.UTF8.GetBytes(await Sample.ReadAsync(source, file));
        return new SourceContractSetup(source, "Posts/2025", file, bytes);
    }
}

/// <summary>The SDK's contract, on a media file read through the spool.</summary>
[TestClass]
public sealed class WordPressMediaContractTests : SourceContractTests
{
    protected override async Task<SourceContractSetup> SetUpAsync()
    {
        var wp = Sample.Site();
        var (source, _) = await Sample.OpenAsync(wp);
        return new SourceContractSetup(source, "Media/2026/03", "Media/2026/03/photo.jpg", wp.Files["2026/03/photo.jpg"]);
    }
}

[TestClass]
public sealed class WordPressSourceTests
{
    [TestMethod]
    public async Task RootShowsTheSiteFileAndASectionPerSetting()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Site(), s => s.Media = false);
        var names = (await Sample.ListAsync(source, "")).Select(e => e.Name).ToList();
        CollectionAssert.AreEquivalent(new[] { "Pages", "Posts", "Site.md" }, names);
        var site = await Sample.ReadAsync(source, "Site.md");
        StringAssert.Contains(site, "# Example & Blog");
        StringAssert.Contains(site, "**Time zone:** Australia/Sydney");
    }

    [TestMethod]
    public async Task PostsAreByYearNamedByDayAndTwinsAreNumbered()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Site());
        CollectionAssert.AreEqual(new[] { "2025", "2026" }, (await Sample.ListAsync(source, "Posts")).Select(e => e.Name).ToList());
        var names = (await Sample.ListAsync(source, "Posts/2026")).Select(e => e.Name).ToList();
        CollectionAssert.AreEquivalent(new[] { "2026-03-14 Hello world.md", "2026-03-14 Second & better.md" }, names);

        var other = (await Sample.ListAsync(source, "Posts/2025")).Select(e => e.Name).ToList();
        CollectionAssert.AreEqual(new[] { "2025-06-01 Hello world.md", "2025-07-01 Pictures.md" }, other);
    }

    [TestMethod]
    public async Task SameNameOnTheSameDayIsNumbered()
    {
        var wp = Sample.Site();
        wp.Posts.Add(FakeWordPress.Post(13, "Hello world", "2026-03-14T12:00:00", "<p>Third.</p>"));
        var (source, _) = await Sample.OpenAsync(wp);
        var names = (await Sample.ListAsync(source, "Posts/2026")).Select(e => e.Name).ToList();
        CollectionAssert.Contains(names, "2026-03-14 Hello world.md");
        CollectionAssert.Contains(names, "2026-03-14 Hello world (2).md");
    }

    [TestMethod]
    public async Task APostIsMarkdownWithItsFieldsBodyAndComments()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Site());
        var md = await Sample.ReadAsync(source, "Posts/2025/2025-06-01 Hello world.md");
        Assert.IsTrue(md.StartsWith("https://blog.example.test/hello-world/\n\n# Hello world\n\n", StringComparison.Ordinal), md);
        StringAssert.Contains(md, "**Author:** Ada Author");
        StringAssert.Contains(md, "**Categories:** News");
        StringAssert.Contains(md, "Welcome to **WordPress**. This is the first post.");
        StringAssert.Contains(md, "## Comments");
        StringAssert.Contains(md, "### Bob, ");
        StringAssert.Contains(md, "(reply to Bob)");
        StringAssert.Contains(md, "Nice post!");
    }

    [TestMethod]
    public async Task APostLinksItsCoverInTheMediaFolder()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Site());
        var md = await Sample.ReadAsync(source, "Posts/2025/2025-06-01 Hello world.md");
        StringAssert.Contains(md, "**Cover image:** [photo.jpg](../../Media/2026/03/photo.jpg)");
        StringAssert.Contains(md, "---\n\n![Cover image](../../Media/2026/03/photo.jpg)\n\n");
        Assert.IsNotNull(await source.StatAsync("Media/2026/03/photo.jpg", CancellationToken.None), "the link points at no file");
    }

    [TestMethod]
    public async Task ImagesInAPostLinkTheOriginalInTheMediaFolder()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Site());
        var md = await Sample.ReadAsync(source, "Posts/2025/2025-07-01 Pictures.md");

        // by Gutenberg's class, and by a resized copy's address (a classic-editor image has no class)
        StringAssert.Contains(md, "![A photo](../../Media/2026/03/photo.jpg)");
        StringAssert.Contains(md, "![classic](../../Media/2026/03/photo.jpg)");

        // what is not the site's own keeps its address
        StringAssert.Contains(md, "![not ours](https://elsewhere.example/cat.png)");
        Assert.IsFalse(md.Contains("**Cover image:**", StringComparison.Ordinal), "a post without a cover has a cover line");
    }

    [TestMethod]
    public async Task APageDeeperDownLinksFromWhereItIs()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Site());
        StringAssert.Contains(await Sample.ReadAsync(source, "Pages/Services/Consulting.md"), "**Cover image:** [photo.jpg](../../Media/2026/03/photo.jpg)");
    }

    [TestMethod]
    public async Task WithoutTheMediaFolderCoversAndImagesLinkToTheSite()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Site(), s => s.Media = false);
        var cover = await Sample.ReadAsync(source, "Posts/2025/2025-06-01 Hello world.md");
        StringAssert.Contains(cover, $"**Cover image:** [photo.jpg]({FakeWordPress.Site}wp-content/uploads/2026/03/photo.jpg)");
        var pictures = await Sample.ReadAsync(source, "Posts/2025/2025-07-01 Pictures.md");
        StringAssert.Contains(pictures, $"![A photo]({FakeWordPress.Site}wp-content/uploads/2026/03/photo-1024x683.jpg)");
    }

    [TestMethod]
    [DataRow("Posts/2026", "Media/2026/03/photo.jpg", "../../Media/2026/03/photo.jpg")]
    [DataRow("Pages", "Media/2026/03/photo.jpg", "../Media/2026/03/photo.jpg")]
    [DataRow("Pages/Services", "Media/2026/03/my photo (1).jpg", "../../Media/2026/03/my%20photo%20%281%29.jpg")]
    [DataRow("Media/2026", "Media/2026/03/photo.jpg", "03/photo.jpg")]
    public void RelativeLinksClimbToWhatTheyShareAndEscapeEachSegment(string from, string to, string expected)
        => Assert.AreEqual(expected, WpLinks.Relative(from, to));

    [TestMethod]
    public async Task ListedSizeIsTheFilesSize()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Site());
        foreach (var entry in await Sample.ListAsync(source, "Posts/2026"))
        {
            var text = await Sample.ReadAsync(source, "Posts/2026/" + entry.Name);
            Assert.AreEqual(entry.Length, Encoding.UTF8.GetByteCount(text), entry.Name);
        }
    }

    [TestMethod]
    public async Task CommentsCanBeLeftOut()
    {
        var wp = Sample.Site();
        var (source, _) = await Sample.OpenAsync(wp, s => s.Comments = false);
        var md = await Sample.ReadAsync(source, "Posts/2025/2025-06-01 Hello world.md");
        Assert.IsFalse(md.Contains("## Comments", StringComparison.Ordinal));
        Assert.IsFalse(wp.Requests.Any(r => r.Contains("/comments", StringComparison.Ordinal)), "comments were asked for");
    }

    [TestMethod]
    public async Task HiddenUsersLeaveTheAuthorOut()
    {
        var wp = Sample.Site();
        wp.HideUsers = true;
        var (source, _) = await Sample.OpenAsync(wp);
        var md = await Sample.ReadAsync(source, "Posts/2025/2025-06-01 Hello world.md");
        Assert.IsFalse(md.Contains("**Author:**", StringComparison.Ordinal));
        StringAssert.Contains(md, "**Categories:** News");
    }

    [TestMethod]
    public async Task APageWithChildrenIsAFolderHoldingItsOwnMarkdown()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Site());
        var top = await Sample.ListAsync(source, "Pages");
        CollectionAssert.AreEquivalent(new[] { "About.md", "Services" }, top.Select(e => e.Name).ToList());
        Assert.IsTrue(top.Single(e => e.Name == "Services").IsDirectory);
        CollectionAssert.AreEquivalent(new[] { "Consulting.md", "Services.md" }, (await Sample.ListAsync(source, "Pages/Services")).Select(e => e.Name).ToList());
        StringAssert.Contains(await Sample.ReadAsync(source, "Pages/Services/Consulting.md"), "Advice.");
    }

    [TestMethod]
    public async Task MediaIsLaidOutAsTheUploadsFolderWithSizesFromHeadWhereMissing()
    {
        var wp = Sample.Site();
        var (source, _) = await Sample.OpenAsync(wp);
        CollectionAssert.AreEqual(new[] { "2019", "2026" }, (await Sample.ListAsync(source, "Media")).Select(e => e.Name).ToList());
        var old = (await Sample.ListAsync(source, "Media/2019/01")).Single();
        Assert.AreEqual("old.pdf", old.Name);
        Assert.AreEqual(wp.Files["2019/01/old.pdf"].Length, old.Length);
        Assert.IsTrue(wp.Requests.Any(r => r == "HEAD /wp-content/uploads/2019/01/old.pdf"), "the size was not asked for");
        Assert.IsFalse(wp.Requests.Any(r => r == "HEAD /wp-content/uploads/2026/03/photo.jpg"), "a size the record has was asked for");
    }

    [TestMethod]
    public async Task ListsArePagedAHundredAtATime()
    {
        var wp = Sample.Site();
        wp.Posts.Clear();
        for (var i = 1; i <= 250; i++)
        {
            wp.Posts.Add(FakeWordPress.Post(1000 + i, $"Post {i}", $"2024-01-{1 + (i % 28):00}T00:00:00", "<p>x</p>"));
        }

        var (source, _) = await Sample.OpenAsync(wp, s => s.Comments = false);
        Assert.AreEqual(250, (await Sample.ListAsync(source, "Posts/2024")).Count);
        Assert.AreEqual(3, wp.Requests.Count(r => r.StartsWith("GET /wp-json/wp/v2/posts?per_page=100", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ASiteWithoutPrettyPermalinksIsReadThroughRestRoute()
    {
        var wp = Sample.Site();
        wp.QueryStyle = true;
        wp.LinkHeader = false;
        var (source, _) = await Sample.OpenAsync(wp);
        Assert.AreEqual(2, (await Sample.ListAsync(source, "Posts")).Count);
        Assert.IsTrue(wp.Requests.Any(r => r.StartsWith("GET /?rest_route=/wp/v2/posts", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task AClosedApiFailsTheStartForGood()
    {
        var wp = Sample.Site();
        wp.Closed = true;
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => Sample.OpenAsync(wp));
        Assert.IsTrue(ex.Permanent);
        StringAssert.Contains(ex.Message, "closed to anonymous readers");
    }

    [TestMethod]
    public async Task CountIsWholeOnceEverySectionIsRead()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Site());
        await source.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(EnumerationState.Complete, source.Counters.State);

        // Site.md, 4 posts, 3 pages, 2 media files
        Assert.AreEqual(10, source.Counters.FilesKnown);
    }

    [TestMethod]
    public async Task NamesAreFoundInEitherCase()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Site());
        Assert.IsNotNull(await source.StatAsync("posts/2025/2025-06-01 HELLO WORLD.md", CancellationToken.None));
    }

    [TestMethod]
    public async Task TheTestButtonCountsWhatTheSourceShows()
    {
        var result = await WordPressPlugin.TestAsync(new WordPressSettings { Address = "blog.example.test" }, new Progress<string>(), Sample.Site(), CancellationToken.None);
        Assert.IsTrue(result.Success, result.Message);
        StringAssert.Contains(result.Message, "4 posts, 3 pages, 2 media files");
    }
}

/// <summary>A site hosted on WordPress.com: its API is WordPress.com's, named by the site, and its media library is kept to signed-in users.</summary>
[TestClass]
public sealed class WordPressComTests
{
    private static FakeWordPress Hosted()
    {
        var wp = Sample.Site();
        wp.Hosted = true;
        wp.HideUsers = true;

        // WordPress.com gives each post its cover's address, which stands in for the media record it will not show
        wp.Posts[0] = FakeWordPress.Post(10, "Hello world", "2025-06-01T09:00:00", "<p>Welcome.</p>", categories: [3], featuredMedia: 30);
        return wp;
    }

    [TestMethod]
    public async Task PostsAndPagesAreReadThroughWordPressComsApiNamingTheSite()
    {
        var wp = Hosted();
        var (source, _) = await Sample.OpenAsync(wp);
        Assert.AreEqual(2, (await Sample.ListAsync(source, "Posts")).Count);
        CollectionAssert.AreEquivalent(new[] { "About.md", "Services" }, (await Sample.ListAsync(source, "Pages")).Select(e => e.Name).ToList());
        Assert.IsTrue(wp.Requests.Any(r => r.StartsWith($"GET /wp-json/?rest_route=/wp/v2/sites/{FakeWordPress.HostedName}/posts", StringComparison.Ordinal)), string.Join("\n", wp.Requests));
    }

    [TestMethod]
    public async Task TheMediaFolderIsLeftOutAndSiteMdSaysWhy()
    {
        var (source, _) = await Sample.OpenAsync(Hosted());
        CollectionAssert.AreEquivalent(new[] { "Pages", "Posts", "Site.md" }, (await Sample.ListAsync(source, "")).Select(e => e.Name).ToList());
        Assert.IsNull(await source.StatAsync("Media", CancellationToken.None));
        var site = await Sample.ReadAsync(source, "Site.md");
        StringAssert.Contains(site, $"**Hosted on:** WordPress.com, as {FakeWordPress.HostedName}");
        StringAssert.Contains(site, "**Not shown:** Media: the site keeps it to signed-in users");
    }

    [TestMethod]
    public async Task ImagesKeepTheirAddressesAndTheCoverComesFromThePost()
    {
        var wp = Hosted();
        wp.Posts.Add(new
        {
            id = 15, date = "2025-08-01T09:00:00", date_gmt = "2025-08-01T09:00:00", modified_gmt = "2025-08-01T09:00:00", slug = "covered", link = FakeWordPress.Site + "covered/",
            title = new { rendered = "Covered" }, content = new { rendered = "<p>x</p>", @protected = false }, author = 1, parent = 0, menu_order = 0,
            categories = Array.Empty<long>(), tags = Array.Empty<long>(), featured_media = 99,
            jetpack_featured_media_url = FakeWordPress.Site + "wp-content/uploads/2025/08/cover.jpg",
        });
        var (source, _) = await Sample.OpenAsync(wp);
        StringAssert.Contains(await Sample.ReadAsync(source, "Posts/2025/2025-08-01 Covered.md"), $"**Cover image:** [cover.jpg]({FakeWordPress.Site}wp-content/uploads/2025/08/cover.jpg)");
        StringAssert.Contains(await Sample.ReadAsync(source, "Posts/2025/2025-07-01 Pictures.md"), $"![A photo]({FakeWordPress.Site}wp-content/uploads/2026/03/photo-1024x683.jpg)");
    }

    [TestMethod]
    public async Task TheCountLeavesOutWhatIsNotShown()
    {
        var (source, _) = await Sample.OpenAsync(Hosted());
        await source.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(EnumerationState.Complete, source.Counters.State);

        // Site.md, 4 posts, 3 pages
        Assert.AreEqual(8, source.Counters.FilesKnown);
    }

    [TestMethod]
    public async Task TheTestButtonSaysWhereItIsHostedAndWhatIsNotShown()
    {
        var wp = Hosted();
        var result = await WordPressPlugin.TestAsync(new WordPressSettings { Address = FakeWordPress.Site }, new Progress<string>(), wp, CancellationToken.None);
        Assert.IsTrue(result.Success, result.Message);
        StringAssert.Contains(result.Message, $"hosted on WordPress.com as {FakeWordPress.HostedName}");
        StringAssert.Contains(result.Message, "4 posts, 3 pages");
        StringAssert.Contains(result.Message, "Not shown: media files");
    }

    [TestMethod]
    [DataRow("https://public-api.wordpress.com/wp-json/?rest_route=/sites/example.wordpress.com", "example.wordpress.com")]
    [DataRow("https://public-api.wordpress.com/wp-json/sites/example.wordpress.com/", "example.wordpress.com")]
    [DataRow("https://example.com/wp-json/", null)]
    [DataRow("https://example.com/?rest_route=/", null)]
    public void AHostedSiteIsKnownByItsApiRoot(string root, string? site) => Assert.AreEqual(site, WpApi.SiteNamed(new Uri(root)));
}

[TestClass]
public sealed class WpHtmlTests
{
    [TestMethod]
    public void AQuoteHasNoEmptyLinesAtItsEnds()
    {
        const string html = "<p>Before.</p>\n<blockquote class=\"wp-block-quote\">\n<p class=\"wp-block-paragraph\"><em>&#8220;Come, pain, feed on me.&#8221;</em></p>\n</blockquote>\n<p>After.</p>";
        Assert.AreEqual("Before.\n\n> *“Come, pain, feed on me.”*\n\nAfter.", WpHtml.ToMarkdown(html, null));
    }

    [TestMethod]
    public void AQuoteKeepsOneEmptyLineBetweenItsParagraphs()
    {
        const string html = "<blockquote><p>One.</p><p>Two.</p><cite>Someone</cite></blockquote>";
        Assert.AreEqual("> One.\n>\n> Two.\n>\n> *Someone*", WpHtml.ToMarkdown(html, null));
    }

    [TestMethod]
    public void HeadingsListsAndLinksConvert()
    {
        const string html = "<h2>Intro</h2><p>See <a href=\"/about/\">about</a>.</p><ol><li>one</li><li>two<ul><li>inner</li></ul></li></ol>";
        Assert.AreEqual("## Intro\n\nSee [about](https://example.test/about/).\n\n1. one\n2. two\n  - inner", WpHtml.ToMarkdown(html, new Uri("https://example.test/")));
    }
}

[TestClass]
public sealed class WordPressSettingsTests
{
    [TestMethod]
    [DataRow("blog.example.com", "https://blog.example.com/")]
    [DataRow("http://example.com/blog", "http://example.com/blog/")]
    [DataRow("https://example.com/wp-admin/edit.php?post_type=page", "https://example.com/")]
    [DataRow("https://example.com/blog/wp-json/wp/v2/posts", "https://example.com/blog/")]
    [DataRow("https://example.com/#top", "https://example.com/")]
    [DataRow("https://user:pw@example.com:8443/blog/wp-login.php", "https://example.com:8443/blog/")]
    [DataRow("https://example.com:443/", "https://example.com/")]
    [DataRow("http://[fd00::5]:8080/wp-admin/", "http://[fd00::5]:8080/")]
    [DataRow("https://example.com/my%20blog/?p=1", "https://example.com/my%20blog/")]
    public void AddressesAreTidied(string given, string expected) => Assert.AreEqual(expected, WordPressSettings.Tidy(given)?.AbsoluteUri);

    [TestMethod]
    [DataRow("")]
    [DataRow("ftp://example.com")]
    [DataRow("not a url at all")]
    public void NonAddressesAreRefused(string given) => Assert.IsNull(WordPressSettings.Tidy(given));

    [TestMethod]
    public void TheNameIsTheHostAndFolder()
    {
        var plugin = new WordPressPlugin();
        Assert.AreEqual("blog.example.com", plugin.SuggestName(new WordPressSettings { Address = "https://blog.example.com" }));
        Assert.AreEqual("example.com blog", plugin.SuggestName(new WordPressSettings { Address = "https://example.com/blog/" }));
    }
}
