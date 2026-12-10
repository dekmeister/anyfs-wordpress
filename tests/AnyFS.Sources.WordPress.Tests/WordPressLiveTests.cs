using AnyFS.Sdk;
using AnyFS.Sdk.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AnyFS.Sources.WordPress.Tests;

/// <summary>
/// Against a real site, only when one is named: <c>WP_LIVE_URL=https://blog.example.com dotnet test --filter WordPressLiveTests</c>.
/// Walks the whole tree, reads every file, checks each read's length is the listed one, and with <c>WP_LIVE_EXPORT=dir</c>
/// copies the tree there to be looked at.
/// </summary>
[TestClass]
public sealed class WordPressLiveTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task TheWholeSiteReadsAsListed()
    {
        var url = Environment.GetEnvironmentVariable("WP_LIVE_URL");
        if (string.IsNullOrWhiteSpace(url))
        {
            Assert.Inconclusive("WP_LIVE_URL names no site");
        }

        var export = Environment.GetEnvironmentVariable("WP_LIVE_EXPORT");
        await using var source = new WordPressSource(new WordPressSettings { Address = url });
        using var context = new TestSourceContext("live");
        var ct = TestContext.CancellationToken;
        await source.InitialiseAsync(context, ct);

        long files = 0, folders = 0, bytes = 0;
        var mismatches = new List<string>();
        async Task WalkAsync(string path, int depth)
        {
            var entries = new List<VfsEntry>();
            await foreach (var e in source.ListAsync(path, ct))
            {
                entries.Add(e);
            }

            foreach (var e in entries)
            {
                var child = path.Length == 0 ? e.Name : $"{path}/{e.Name}";
                if (e.IsDirectory)
                {
                    folders++;
                    if (depth < 2)
                    {
                        TestContext.WriteLine($"{new string(' ', depth * 2)}{e.Name}/");
                    }

                    await WalkAsync(child, depth + 1);
                    continue;
                }

                files++;
                await using var file = await source.OpenAsync(child, VfsOpenMode.Read, ct);
                var buffer = new byte[file.Length];
                var read = await file.ReadFullyAsync(0, buffer, ct);
                bytes += read;
                if (read != e.Length)
                {
                    mismatches.Add($"{child}: listed {e.Length}, read {read}");
                }

                if (export is { Length: > 0 })
                {
                    var target = Path.Combine(export, child.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    await File.WriteAllBytesAsync(target, buffer.AsMemory(0, read), ct);
                }
            }
        }

        var started = DateTime.UtcNow;
        await WalkAsync("", 0);
        TestContext.WriteLine($"{files} files, {folders} folders, {bytes:N0} bytes in {(DateTime.UtcNow - started).TotalSeconds:F1} s; {context.UpstreamRequests.Requests.Count} requests");
        foreach (var m in mismatches)
        {
            TestContext.WriteLine(m);
        }

        Assert.AreEqual(0, mismatches.Count, "files whose reads are not their listed lengths");
        Assert.IsTrue(files > 1, "nothing but Site.md was found");
    }
}
