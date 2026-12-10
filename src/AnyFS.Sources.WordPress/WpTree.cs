using AnyFS.Sdk;

namespace AnyFS.Sources.WordPress;

/// <summary>One thing in a WordPress source's tree. A section's tree is built whole when it is read, and not changed after.</summary>
internal abstract class WpNode(string name)
{
    public string Name { get; } = name;

    public abstract VfsEntry Entry { get; }
}

/// <summary>A folder: its children by name, in either case, as Windows names them.</summary>
internal sealed class WpFolder(string name) : WpNode(name)
{
    private readonly Dictionary<string, WpNode> _children = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<WpNode>? _ordered;

    public DateTimeOffset? Modified { get; set; }

    public DateTimeOffset? Created { get; set; }

    public override VfsEntry Entry => VfsEntry.Directory(Name, Modified, Created);

    /// <summary>The children, by name.</summary>
    public IReadOnlyList<WpNode> Children => _ordered ??= _children.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public IEnumerable<WpFolder> Folders => _children.Values.OfType<WpFolder>();

    public WpNode? Child(string name) => _children.GetValueOrDefault(name);

    /// <summary>Adds a child, under a number where its name is taken already (which the builders avoid: a last guard).</summary>
    public void Add(WpNode node)
    {
        _ordered = null;
        _children.TryAdd(node.Name, node);
        Touch(node);
    }

    /// <summary>The sub-folder <paramref name="name"/>, made where there is none.</summary>
    public WpFolder Folder(string name)
    {
        if (_children.GetValueOrDefault(name) is WpFolder existing)
        {
            return existing;
        }

        var folder = new WpFolder(name);
        for (var n = 2; !_children.TryAdd(folder.Name, folder); n++)
        {
            folder = new WpFolder(SafeNames.Numbered(name, n));
        }

        _ordered = null;
        return folder;
    }

    /// <summary>A folder's times follow what is in it: made when the first thing was, changed when the last thing was.</summary>
    public void Touch(WpNode node)
    {
        var (created, modified) = node switch
        {
            WpFolder f => (f.Created, f.Modified),
            WpFile f => (f.Created, f.Modified),
            _ => (null, null),
        };
        if (modified is { } m && (Modified is null || m > Modified))
        {
            Modified = m;
        }

        if (created is { } c && (Created is null || c < Created))
        {
            Created = c;
        }
    }

    /// <summary>The files and folders at and below this one.</summary>
    public (long Files, long Folders) Count()
    {
        long files = 0, folders = 0;
        foreach (var child in _children.Values)
        {
            if (child is WpFolder f)
            {
                var (cf, cd) = f.Count();
                files += cf;
                folders += cd + 1;
            }
            else
            {
                files++;
            }
        }

        return (files, folders);
    }

    /// <summary>Folders' times from their contents, deepest first (call once the tree is whole).</summary>
    public void Settle()
    {
        foreach (var folder in Folders)
        {
            folder.Settle();
            Touch(folder);
        }
    }
}

internal abstract class WpFile(string name, long length, DateTimeOffset? modified, DateTimeOffset? created) : WpNode(name)
{
    public long Length { get; } = length;

    public DateTimeOffset? Modified { get; } = modified;

    public DateTimeOffset? Created { get; } = created ?? modified;

    public override VfsEntry Entry => VfsEntry.File(Name, Length, Modified, Created, VfsAttributes.ReadOnly);
}

/// <summary>A file the source makes and holds in memory (a post as Markdown).</summary>
internal sealed class WpText(string name, byte[] content, DateTimeOffset? modified, DateTimeOffset? created = null) : WpFile(name, content.Length, modified, created)
{
    public byte[] Content { get; } = content;
}

/// <summary>A media library file, read from the site as it is opened.</summary>
internal sealed class WpMediaFile(string name, WpMedia media, long length) : WpFile(name, length, media.Modified, media.Published)
{
    public WpMedia Media { get; } = media;

    /// <summary>What the spool knows this version of the file by.</summary>
    public string SpoolKey => $"{Media.Id}|{Media.Modified?.ToUnixTimeSeconds()}|{Length}|{Media.SourceUrl.AbsoluteUri}";
}

/// <summary>A section's tree as read, and how much is in it.</summary>
internal sealed record WpSection(WpFolder Root, long Files, long Folders)
{
    /// <summary>The Media section's index of where each file is (null for the other sections).</summary>
    public WpMediaIndex? Media { get; init; }

    public static WpSection Of(WpFolder root)
    {
        root.Settle();
        var (files, folders) = root.Count();
        return new WpSection(root, files, folders);
    }
}
