using FileInfo = Fsp.Interop.FileInfo;

namespace ManagedDrive.Core.FileSystem;

/// <summary>
/// Builds and iterates the directory-entry list for a WinFsp <c>ReadDirectoryEntry</c> sequence.
/// Extracted from <see cref="MemoryFileSystem"/> so the enumeration logic lives in one place.
/// The returned <see cref="DirContext"/> is iterated across successive
/// <c>ReadDirectoryEntry</c> calls and fetches the children in batches.
/// </summary>
internal static class DirectoryEnumeration
{
    /// <summary>
    /// Starts the directory-entry sequence for <paramref name="dir"/> at the start of a
    /// <c>ReadDirectoryEntry</c> sequence, including <c>.</c> and <c>..</c> for any directory
    /// but the root — matching how NTFS/FAT never carry dot entries for a volume's root, only
    /// for subdirectories.
    /// </summary>
    /// <param name="nodeMap">The map to resolve children and the parent directory from.</param>
    /// <param name="dir">The directory node being enumerated.</param>
    /// <param name="pattern">Optional glob filter applied to child names.</param>
    /// <param name="marker">Optional resume marker naming the last entry already returned.</param>
    /// <returns>
    /// A <see cref="DirContext"/> positioned before the first entry.
    /// </returns>
    internal static DirContext Build(FileNodeMap nodeMap, FileNode dir, string? pattern, string? marker)
    {
        var entries = new List<(string Name, FileInfo Info)>();
        var isRoot = dir.FilePath.Length == 1;

        // The marker is matched against "." and ".." exactly, not by sort order: children are
        // ordered case-insensitively, so a real child can sort before "." or ".." (e.g. names
        // starting with a space, '-', '!' or '(') — comparing by order would re-emit the dot
        // entries and restart the child list whenever such a child is the resume marker, making
        // a paged enumeration return the same page forever.

        // "." — current directory
        var addDot = marker == null && !isRoot;
        if (addDot)
        {
            entries.Add((".", dir.FileInfo));
        }

        // ".." — parent directory
        var addDotDot = (marker is null or ".") && !isRoot;
        if (addDotDot)
        {
            var parentPath = Path.GetDirectoryName(dir.FilePath)!;
            if (!nodeMap.TryGet(parentPath, out var parentNode) || parentNode == null)
            {
                parentNode = dir;
            }

            entries.Add(("..", parentNode.FileInfo));
        }

        // Pass marker to GetChildren only when it names a real child
        var childMarker = marker is null or "." or ".." ? null : marker;

        return new(nodeMap, dir.FilePath, pattern, childMarker, entries);
    }
}

/// <summary>
/// The state of one directory enumeration, iterated across successive
/// <c>ReadDirectoryEntry</c> calls via <see cref="TryNext"/>.
/// </summary>
/// <remarks>
/// WinFsp starts a new context for every buffer it fills and takes only as many entries as fit, so
/// the children are fetched in batches that resume after the last name seen. Copying all remaining
/// children each time would make listing a large directory quadratic.
/// </remarks>
internal sealed class DirContext
{
    /// <summary>
    /// How many children the first batch asks for.
    /// </summary>
    internal const int FirstBatchSize = 64;

    /// <summary>
    /// The largest batch; each batch doubles up to this.
    /// </summary>
    private const int MaxBatchSize = 1024;

    /// <summary>
    /// The map the children are read from.
    /// </summary>
    private readonly FileNodeMap _nodeMap;

    /// <summary>
    /// The path of the directory being enumerated.
    /// </summary>
    private readonly string _dirPath;

    /// <summary>
    /// The optional glob filter applied to child names.
    /// </summary>
    private readonly string? _pattern;

    /// <summary>
    /// The entries fetched and not necessarily returned yet.
    /// </summary>
    private readonly List<(string Name, FileInfo Info)> _entries;

    /// <summary>
    /// The position of the next entry in <see cref="_entries"/>.
    /// </summary>
    private int _index;

    /// <summary>
    /// The name of the last child fetched, which the next batch resumes after.
    /// </summary>
    private string? _marker;

    /// <summary>
    /// How many children the next batch asks for.
    /// </summary>
    private int _batchSize = FirstBatchSize;

    /// <summary>
    /// Whether every child has been fetched.
    /// </summary>
    private bool _exhausted;

    /// <summary>
    /// Initializes a new instance of the <see cref="DirContext"/> class.
    /// </summary>
    /// <param name="nodeMap">The map the children are read from.</param>
    /// <param name="dirPath">The path of the directory being enumerated.</param>
    /// <param name="pattern">Optional glob filter applied to child names.</param>
    /// <param name="marker">The child name to resume after, or <c>null</c> to start at the first.</param>
    /// <param name="leading">The entries returned before any child (the dot entries).</param>
    internal DirContext(FileNodeMap nodeMap, string dirPath, string? pattern, string? marker, List<(string Name, FileInfo Info)> leading)
    {
        _nodeMap = nodeMap;
        _dirPath = dirPath;
        _pattern = pattern;
        _marker = marker;
        _entries = leading;
    }

    /// <summary>
    /// Advances to the next entry.
    /// </summary>
    /// <returns>
    /// <c>true</c> if an entry was written; <c>false</c> when the directory is exhausted.
    /// </returns>
    internal bool TryNext(out string? name, out FileInfo info)
    {
        // A loop, not a single fetch: the pattern may reject a whole batch.
        while (_index >= _entries.Count && !_exhausted)
        {
            FetchBatch();
        }

        if (_index < _entries.Count)
        {
            name = _entries[_index].Name;
            info = _entries[_index].Info;
            _index++;
            return true;
        }

        name = null;
        info = default;
        return false;
    }

    /// <summary>
    /// Replaces the returned entries with the next batch of children.
    /// </summary>
    private void FetchBatch()
    {
        var children = _nodeMap.GetChildren(_dirPath, _marker, _batchSize);
        _exhausted = children.Count < _batchSize;
        _batchSize = Math.Min(_batchSize * 2, MaxBatchSize);
        _entries.Clear();
        _index = 0;

        foreach (var (_, node) in children)
        {
            var childName = node.LeafName;
            _marker = childName;
            if (WildcardMatcher.Matches(_pattern, childName, ignoreCase: !_nodeMap.CaseSensitive))
            {
                _entries.Add((childName, node.FileInfo));
            }
        }
    }
}
