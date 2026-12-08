using System.Security.Cryptography;
using System.Text.RegularExpressions;
using ThrottledLogging;

namespace ManagedDrive.Core.Snapshots;

/// <summary>
/// Builds, lists, and prunes timestamped snapshot copies of a disk's <c>.mdr</c> image,
/// stored alongside the main image file.
/// </summary>
public static partial class SnapshotManager
{
    private const string TimestampFormat = "yyyyMMdd-HHmmss";
    private static readonly ILogger Logger = AppLog.CreateLogger(typeof(SnapshotManager));

    /// <summary>
    /// Builds a unique snapshot file path in the same directory as <paramref name="mainImagePath"/>,
    /// named <c>{baseName}.{yyyyMMdd-HHmmss}.mdr</c>, where the base name comes from
    /// <see cref="SnapshotStore.SnapshotBaseName"/>. Appends <c>-N</c> when a file with the
    /// same timestamp already exists (same-second collision).
    /// </summary>
    public static string BuildSnapshotPath(string mainImagePath, DateTimeOffset timestampUtc)
    {
        var directory = Path.GetDirectoryName(mainImagePath);
        var baseName = SnapshotStore.SnapshotBaseName(mainImagePath);
        var timestamp = timestampUtc.ToString(TimestampFormat);

        var candidate = Path.Combine(directory ?? string.Empty, $"{baseName}.{timestamp}.mdr");
        var seq = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(directory ?? string.Empty, $"{baseName}.{timestamp}-{seq}.mdr");
            seq++;
        }

        return candidate;
    }

    /// <summary>
    /// Deletes every snapshot index file of <paramref name="mainImagePath"/> along with its
    /// entire blob directory. Used when the user deletes the main image itself, so no orphaned
    /// snapshots or blobs are left behind. Failures deleting an individual file are skipped.
    /// Index files are matched by name only, never parsed, so a corrupt or truncated index is
    /// deleted along with the rest instead of aborting the whole deletion.
    /// </summary>
    /// <param name="mainImagePath">The main image whose snapshots are deleted.</param>
    /// <returns>
    /// <c>true</c> if no snapshot index file is left and the blob directory is gone or has been
    /// renamed away to be deleted in the background (see <see cref="StartPendingBlobDeletes(string)"/>);
    /// <c>false</c> if an index file or the blob directory could not be removed (the failures
    /// are logged).
    /// </returns>
    public static bool DeleteAllSnapshots(string mainImagePath)
    {
        var allDeleted = true;

        // Listed up front, inside a try: the enumeration is lazy, and a directory that can't be
        // listed must count as a leftover rather than escape callers expecting a result.
        List<string> snapshotPaths;
        try
        {
            snapshotPaths = [.. EnumerateSnapshotIndexPaths(mainImagePath).Select(s => s.Path)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            allDeleted = false;
            snapshotPaths = [];
            Logger.LogWarning(ex, "Failed to list the snapshots of '{Path}'", mainImagePath);
        }

        foreach (var snapshotPath in snapshotPaths)
        {
            try
            {
                File.Delete(snapshotPath);
            }
            catch (IOException ex)
            {
                allDeleted = false;
                Logger.LogWarning(ex, "Failed to delete snapshot '{Path}'", snapshotPath);
            }
            catch (UnauthorizedAccessException ex)
            {
                allDeleted = false;
                Logger.LogWarning(ex, "Failed to delete snapshot '{Path}'", snapshotPath);
            }
        }

        if (!DeleteBlobDirectory(mainImagePath))
        {
            allDeleted = false;
        }

        return allDeleted;
    }

    /// <summary>
    /// Marks a blob directory that has been renamed away and is waiting to be deleted:
    /// <c>{baseName}.snapblobs.deleting-{guid}</c>.
    /// </summary>
    private const string PendingDeleteMarker = ".deleting-";

    /// <summary>
    /// The pending blob directories a background delete is already working on, so two sweeps
    /// never delete the same one at once.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> InFlightPendingDeletes =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The images <see cref="WriteSnapshot"/> has already looked for pending blob deletions of in
    /// this process, so it does that only on an image's first snapshot.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> SweptImagePaths =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Removes the whole blob directory of <paramref name="mainImagePath"/>. Used when no
    /// snapshot is left, since then every blob is unreferenced. A large store holds a great many
    /// files and deleting them one by one takes long, so the directory is first renamed (instant,
    /// and the name is free for new snapshots at once) and then deleted in the background by
    /// <see cref="StartPendingBlobDeletes"/>. If the rename is not possible the directory is
    /// deleted in place instead.
    /// </summary>
    /// <param name="mainImagePath">The main image whose blob store is removed.</param>
    /// <returns><see langword="true"/> when the directory is gone or queued for deletion; <see langword="false"/> when it could not be removed.</returns>
    private static bool DeleteBlobDirectory(string mainImagePath)
    {
        var blobDirectory = BlobDirectory(mainImagePath);
        try
        {
            if (!Directory.Exists(blobDirectory))
            {
                return true;
            }

            try
            {
                Directory.Move(blobDirectory, blobDirectory + PendingDeleteMarker + Guid.NewGuid().ToString("N"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // E.g. a file inside is still open or the folder is locked: no instant rename, so
                // delete in place.
                Logger.LogWarning(ex, "Failed to rename blob directory '{Path}'; deleting it in place", blobDirectory);
                Directory.Delete(blobDirectory, recursive: true);
                return true;
            }

            StartPendingBlobDeletes(mainImagePath);
            return true;
        }
        catch (IOException ex)
        {
            Logger.LogWarning(ex, "Failed to delete blob directory '{Path}'", blobDirectory);
        }
        catch (UnauthorizedAccessException ex)
        {
            Logger.LogWarning(ex, "Failed to delete blob directory '{Path}'", blobDirectory);
        }

        return false;
    }

    /// <summary>
    /// Starts deleting, on background threads, every blob directory of <paramref name="mainImagePath"/>
    /// that was renamed away by <see cref="DeleteBlobDirectory"/>, including ones left behind when
    /// the app exited before a delete finished. Returns at once; failures are logged and the
    /// directory is retried by the next call.
    /// </summary>
    /// <param name="mainImagePath">The main image whose pending blob directories are deleted.</param>
    private static void StartPendingBlobDeletes(string mainImagePath)
    {
        var blobDirectory = BlobDirectory(mainImagePath);
        StartPendingBlobDeletesIn(
            Path.GetDirectoryName(blobDirectory),
            Path.GetFileName(blobDirectory) + PendingDeleteMarker + "*");
    }

    /// <summary>
    /// Starts deleting, on background threads, every renamed-away blob directory of any image in
    /// the folders of <paramref name="imagePaths"/>. For app startup: a delete that was cut short
    /// by the app exiting leaves its directory behind, and when its image is gone and never
    /// snapshots again, nothing else would ever retry it. Returns at once; failures are logged.
    /// </summary>
    /// <param name="imagePaths">The image paths of the known disks; <see langword="null"/> entries are ignored.</param>
    public static void StartPendingBlobDeletes(IEnumerable<string?> imagePaths)
    {
        var directories = imagePaths
            .Select(p => string.IsNullOrEmpty(p) ? null : Path.GetDirectoryName(p))
            .Where(d => !string.IsNullOrEmpty(d))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var directory in directories)
        {
            StartPendingBlobDeletesIn(directory, "*.snapblobs" + PendingDeleteMarker + "*");
        }
    }

    /// <summary>
    /// Starts a background delete of each directory in <paramref name="directory"/> matching
    /// <paramref name="searchPattern"/> that no delete is already working on.
    /// </summary>
    /// <param name="directory">The folder to look in; nothing happens when it does not exist.</param>
    /// <param name="searchPattern">The pending-directory name pattern.</param>
    private static void StartPendingBlobDeletesIn(string? directory, string searchPattern)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return;
        }

        string[] pending;
        try
        {
            pending = Directory.GetDirectories(directory, searchPattern);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogWarning(ex, "Failed to look for pending blob deletions in '{Path}'", directory);
            return;
        }

        foreach (var path in pending)
        {
            if (!InFlightPendingDeletes.TryAdd(path, 0))
            {
                continue;
            }

            _ = Task.Run(() =>
            {
                try
                {
                    Directory.Delete(path, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.LogWarning(ex, "Failed to delete pending blob directory '{Path}'", path);
                }
                finally
                {
                    InFlightPendingDeletes.TryRemove(path, out _);
                }
            });
        }
    }

    /// <summary>
    /// Deletes a single snapshot of <paramref name="mainImagePath"/> at <paramref name="snapshotPath"/>,
    /// then garbage-collects any blob that is no longer referenced by a remaining snapshot.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="snapshotPath"/> does not match the snapshot naming scheme.
    /// </exception>
    public static void DeleteSnapshot(string mainImagePath, string snapshotPath)
    {
        if (!IsSnapshotFileName(Path.GetFileName(snapshotPath)))
        {
            throw new ArgumentException("Path is not a snapshot file.", nameof(snapshotPath));
        }

        try
        {
            File.Delete(snapshotPath);
        }
        catch (IOException ex)
        {
            Logger.LogWarning(ex, "Failed to delete snapshot '{Path}'", snapshotPath);
        }
        catch (UnauthorizedAccessException ex)
        {
            Logger.LogWarning(ex, "Failed to delete snapshot '{Path}'", snapshotPath);
        }

        // An empty listing only means "no snapshots left" when the image's folder was reachable the
        // whole time: the listing is also empty when the folder is missing or briefly offline (a
        // network share), and then the blobs of snapshots that still exist must not be removed.
        var folderReachedBefore = ImageFolderExists(mainImagePath);
        var remaining = ListSnapshotEntries(mainImagePath);
        if (remaining.Count == 0)
        {
            if (folderReachedBefore && ImageFolderExists(mainImagePath))
            {
                // The last snapshot: nothing references any blob, so skip the per-blob sweep.
                DeleteBlobDirectory(mainImagePath);
            }
            else
            {
                Logger.LogWarningThrottled(
                    $"blob-delete-skipped:{mainImagePath}", TimeSpan.FromMinutes(10),
                    "Skipped removing the snapshot blobs of '{Path}': its folder could not be reached", mainImagePath);
            }

            return;
        }

        GarbageCollectBlobsIfSafe(mainImagePath, remaining);
    }

    /// <summary>
    /// Gets whether the folder holding <paramref name="mainImagePath"/> (and so its snapshots and
    /// blob store) currently exists.
    /// </summary>
    /// <param name="mainImagePath">The main image.</param>
    /// <returns><see langword="true"/> when the folder exists.</returns>
    private static bool ImageFolderExists(string mainImagePath)
    {
        var folder = Path.GetDirectoryName(mainImagePath);
        return !string.IsNullOrEmpty(folder) && Directory.Exists(folder);
    }

    /// <summary>
    /// Compares the snapshot at <paramref name="indexPath"/> against <paramref name="currentMap"/>
    /// (the disk's live contents), classifying every path as added, removed, or modified based on
    /// the snapshot's already-stored SHA-256 hashes — no blob content is read. Files present in
    /// both with matching content are counted in <see cref="SnapshotDiffResult.UnchangedFileCount"/>.
    /// </summary>
    public static SnapshotDiffResult DiffAgainstCurrent(string indexPath, FileNodeMap currentMap)
    {
        var snapshotEntries = SnapshotStore.ReadEntries(indexPath);
        // Paths are compared the way the disk compares names: on a case-sensitive disk \A.txt and
        // \a.txt are two files and must not be folded into one entry.
        var pathComparer = currentMap.CaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var snapshotByPath = new Dictionary<string, SnapshotStore.SnapshotEntry>(pathComparer);
        foreach (var entry in snapshotEntries)
        {
            snapshotByPath[entry.Path] = entry;
        }

        var addedFiles = new List<string>();
        var addedDirectories = new List<string>();
        var modifiedFiles = new List<string>();
        var unchangedFileCount = 0;
        var seenPaths = new HashSet<string>(pathComparer);
        var typeChangedPaths = new HashSet<string>(pathComparer);

        foreach (var kvp in currentMap.GetAllNodes())
        {
            var path = kvp.Key;
            var node = kvp.Value;
            seenPaths.Add(path);

            if (!snapshotByPath.TryGetValue(path, out var snapshotEntry))
            {
                if (node.IsDirectory)
                {
                    addedDirectories.Add(path);
                }
                else
                {
                    addedFiles.Add(path);
                }

                continue;
            }

            var linkChanged = path != "\\" && !node.ReparseData.AsSpan().SequenceEqual(snapshotEntry.ReparseData);

            // A path whose type changed (file replaced by a directory or vice versa) is a removal
            // of the old node plus an addition of the new one, not "unchanged".
            if (node.IsDirectory != snapshotEntry.IsDirectory)
            {
                if (node.IsDirectory)
                {
                    addedDirectories.Add(path);
                }
                else
                {
                    addedFiles.Add(path);
                }

                typeChangedPaths.Add(path);
                continue;
            }

            if (linkChanged)
            {
                modifiedFiles.Add(path);
                continue;
            }

            if (node.IsDirectory)
            {
                continue;
            }

            // Read FileData once: it can be swapped or nulled concurrently by a live write.
            var data = node.FileData;
            bool matches;
            if (data is null || node.FileInfo.FileSize == 0)
            {
                matches = snapshotEntry.FileSize == 0;
            }
            else
            {
                var currentHash = ComputeHash(node, data);
                matches = snapshotEntry.Hash is not null && currentHash.AsSpan().SequenceEqual(snapshotEntry.Hash);
            }

            if (matches)
            {
                unchangedFileCount++;
            }
            else
            {
                modifiedFiles.Add(path);
            }
        }

        var removedFiles = new List<string>();
        var removedDirectories = new List<string>();
        foreach (var entry in snapshotEntries)
        {
            if (seenPaths.Contains(entry.Path) && !typeChangedPaths.Contains(entry.Path))
            {
                continue;
            }

            if (entry.IsDirectory)
            {
                removedDirectories.Add(entry.Path);
            }
            else
            {
                removedFiles.Add(entry.Path);
            }
        }

        return new(addedFiles, removedFiles, modifiedFiles, addedDirectories, removedDirectories, unchangedFileCount);
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="fileName"/> matches the snapshot naming
    /// scheme produced by <see cref="BuildSnapshotPath"/> (i.e. it is a snapshot, not a
    /// plain main image file).
    /// </summary>
    public static bool IsSnapshotFileName(string fileName) => SnapshotPattern().IsMatch(fileName);

    /// <summary>
    /// Lists every node in the snapshot at <paramref name="indexPath"/> (path, directory flag,
    /// logical size) without reading any blob content — a lightweight "what's in this snapshot"
    /// listing for browsing prior to a full restore.
    /// </summary>
    public static IReadOnlyList<SnapshotContentEntry> ListSnapshotContents(string indexPath) =>
        SnapshotStore.ReadEntries(indexPath)
            .Select(e => new SnapshotContentEntry(e.Path, e.IsDirectory, e.FileSize))
            .ToList();

    /// <summary>
    /// Lists all snapshot index files belonging to <paramref name="mainImagePath"/>, sorted
    /// oldest first. Snapshots whose timestamp can't be parsed from the filename fall back to
    /// the file's last-write time. <see cref="SnapshotInfo.SizeBytes"/> is the snapshot's total
    /// logical (pre-dedup, uncompressed) content size, read cheaply from the index header
    /// without touching any blob.
    /// </summary>
    public static List<SnapshotInfo> ListSnapshots(string mainImagePath) =>
        ListSnapshotEntries(mainImagePath).Select(e => e.Info).ToList();

    /// <summary>
    /// Lists the snapshots of <paramref name="mainImagePath"/> newest first, the order the UI and the
    /// CLI number them in. This is <see cref="ListSnapshots"/> reversed rather than re-sorted by
    /// timestamp: snapshots taken within the same second share a timestamp and only the order of
    /// <see cref="ListSnapshots"/> (by <c>-N</c> sequence number) tells which one is newer.
    /// </summary>
    /// <param name="mainImagePath">The main image whose snapshots are listed.</param>
    /// <returns>The snapshots, newest first.</returns>
    public static List<SnapshotInfo> ListSnapshotsNewestFirst(string mainImagePath)
    {
        var snapshots = ListSnapshots(mainImagePath);
        snapshots.Reverse();
        return snapshots;
    }

    /// <summary>
    /// One snapshot's cheap metadata (<see cref="SnapshotInfo"/>) paired with its full
    /// <see cref="SnapshotStore.SnapshotSummary"/> (which also carries the referenced blob
    /// hashes), so a single index-file parse can serve both a listing and blob garbage collection.
    /// <paramref name="IsReadable"/> is <c>false</c> when the index could not be parsed; its
    /// summary is then empty, since the blobs it references are unknown.
    /// <paramref name="Sequence"/> is the file name's same-second collision suffix (<c>-N</c>),
    /// or 0 without one; it orders snapshots taken within the same second.
    /// </summary>
    private readonly record struct SnapshotListEntry(SnapshotInfo Info, SnapshotStore.SnapshotSummary Summary, bool IsReadable, int Sequence);

    /// <summary>
    /// Scans <paramref name="mainImagePath"/>'s directory for its snapshot index files, parsing
    /// each one exactly once (via <see cref="SnapshotStore.ReadSummary"/>) to get both its cheap
    /// listing metadata and its full summary (including referenced blob hashes). Sorted oldest
    /// first, same as <see cref="ListSnapshots"/>.
    /// </summary>
    private static List<SnapshotListEntry> ListSnapshotEntries(string mainImagePath)
    {
        var entries = new List<SnapshotListEntry>();

        foreach (var (path, match) in EnumerateSnapshotIndexPaths(mainImagePath))
        {
            var timestamp = DateTimeOffset.TryParseExact(
                match.Groups["ts"].Value,
                TimestampFormat,
                null,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var parsed)
                ? parsed
                : new(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);

            // One unreadable index must not fail the whole listing: that would also fail every
            // Prune (so snapshots would pile up with each auto-save) and every Delete, leaving
            // no way to get rid of the bad file. It is listed with size 0 instead, so it can
            // still be pruned or deleted; restoring it fails on its own.
            SnapshotStore.SnapshotSummary summary;
            var isReadable = true;
            try
            {
                summary = SnapshotStore.ReadSummary(path);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException)
            {
                Logger.LogWarningThrottled(
                    $"snapshot-unreadable:{path}", TimeSpan.FromMinutes(10),
                    "Failed to read snapshot index '{Path}': {Error}", path, ex.Message);
                summary = new(0, new HashSet<string>());
                isReadable = false;
            }

            // BuildSnapshotPath numbers same-second collisions -1, -2, ...; comparing the number
            // (not the file name) keeps "-10" after "-9".
            var sequence = match.Groups["seq"].Success && int.TryParse(match.Groups["seq"].ValueSpan, out var parsedSequence)
                ? parsedSequence
                : 0;

            entries.Add(new(new(path, timestamp, summary.LogicalSizeBytes), summary, isReadable, sequence));
        }

        entries.Sort((a, b) =>
        {
            var byTimestamp = a.Info.TimestampUtc.CompareTo(b.Info.TimestampUtc);
            return byTimestamp != 0 ? byTimestamp : a.Sequence.CompareTo(b.Sequence);
        });
        return entries;
    }

    /// <summary>
    /// Yields every file next to <paramref name="mainImagePath"/> whose name matches the snapshot
    /// naming scheme for that image, without opening or parsing any of them.
    /// </summary>
    /// <param name="mainImagePath">The main image whose snapshot index files are listed.</param>
    /// <returns>Each index file's path and the successful match of its file name.</returns>
    private static IEnumerable<(string Path, Match Match)> EnumerateSnapshotIndexPaths(string mainImagePath)
    {
        var directory = Path.GetDirectoryName(mainImagePath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            yield break;
        }

        var baseName = SnapshotStore.SnapshotBaseName(mainImagePath);

        foreach (var path in Directory.EnumerateFiles(directory, $"{baseName}.*.mdr"))
        {
            var match = SnapshotPattern().Match(Path.GetFileName(path));
            if (match.Success
                && string.Equals(match.Groups["base"].Value, baseName, StringComparison.OrdinalIgnoreCase)
                && !IsDiskImageFile(path))
            {
                yield return (path, match);
            }
        }
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="path"/> starts with the disk image magic
    /// (<c>"MDRD"</c>), i.e. it is a real disk image that merely has a snapshot-like file name
    /// (such as a second disk's <c>disk.20240101-120000.mdr</c>), which snapshot pruning and
    /// deletion must never touch. Unreadable, short or otherwise unrecognized files return
    /// <c>false</c>, so a corrupt snapshot index is still matched by name and can be deleted.
    /// </summary>
    /// <param name="path">The candidate file.</param>
    /// <returns><c>true</c> if the file is a disk image.</returns>
    private static bool IsDiskImageFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> magic = stackalloc byte[4];
            return stream.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false) == magic.Length
                && magic.SequenceEqual("MDRD"u8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Loads the snapshot index at <paramref name="indexPath"/>, resolving its content from
    /// the blob store shared by all snapshots of the same main image.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// Thrown when the index is not a valid snapshot, its version is unsupported, or a
    /// referenced blob is missing or corrupt, or two names differ only by case while
    /// <paramref name="caseSensitive"/> is <c>false</c>.
    /// </exception>
    /// <param name="caseSensitive">
    /// <c>true</c> to build a map in which names that differ only by case are different entries,
    /// as on a case-sensitive disk.
    /// </param>
    public static FileNodeMap LoadSnapshot(string indexPath, out ulong capacityBytes, out string volumeLabel, byte[]? cek = null, bool caseSensitive = false) =>
        SnapshotStore.Load(indexPath, BlobDirectoryFromSnapshotPath(indexPath), out capacityBytes, out volumeLabel, cek, caseSensitive);

    /// <summary>
    /// Deletes the oldest snapshots of <paramref name="mainImagePath"/> until <paramref name="maxCount"/>
    /// is satisfied and the shared blob store's actual on-disk size satisfies
    /// <paramref name="maxTotalBytes"/> (or no snapshots remain), then garbage-collects any blob
    /// no longer referenced by a remaining snapshot. <paramref name="maxTotalBytes"/> is measured
    /// against the compressed, deduplicated bytes the remaining snapshots would keep alive in
    /// the blob store — not the sum of their uncompressed logical sizes, which double-counts
    /// content shared across snapshots and ignores compression. A no-op (including skipping GC)
    /// when both limits are <c>null</c>. Failures deleting an individual file are skipped rather
    /// than retried.
    /// </summary>
    public static void Prune(string mainImagePath, uint? maxCount, ulong? maxTotalBytes)
    {
        if (maxCount is null && maxTotalBytes is null)
        {
            return;
        }

        var entries = ListSnapshotEntries(mainImagePath);
        var remainingCount = (uint)entries.Count;
        var blobSizes = maxTotalBytes is null ? null : LoadBlobSizes(mainImagePath);

        ulong ComputeKeptBlobBytes()
        {
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                foreach (var hash in entry.Summary.ReferencedHashesHex)
                {
                    referenced.Add(hash);
                }
            }

            var total = 0UL;
            foreach (var hash in referenced)
            {
                if (blobSizes!.TryGetValue(hash, out var size))
                {
                    total += (ulong)size;
                }
            }

            return total;
        }

        var index = 0;
        while (index < entries.Count &&
               ((maxCount is { } mc && remainingCount > mc) ||
                (maxTotalBytes is { } mb && ComputeKeptBlobBytes() > mb)))
        {
            var entry = entries[index];
            try
            {
                File.Delete(entry.Info.Path);
                remainingCount--;

                // Deleted successfully: drop it from the "still on disk" list without advancing
                // index, since the next element has shifted into this slot.
                entries.RemoveAt(index);
            }
            catch (IOException ex)
            {
                // Best-effort pruning; the file is still on disk and its blobs are still
                // referenced, so keep it in `entries` for GarbageCollectBlobs below and move on.
                Logger.LogWarningThrottled(
                    $"prune-failed:{entry.Info.Path}", TimeSpan.FromMinutes(10),
                    "Failed to prune snapshot '{Path}': {Error}", entry.Info.Path, ex.Message);
                index++;
            }
            catch (UnauthorizedAccessException ex)
            {
                Logger.LogWarningThrottled(
                    $"prune-failed:{entry.Info.Path}", TimeSpan.FromMinutes(10),
                    "Failed to prune snapshot '{Path}': {Error}", entry.Info.Path, ex.Message);
                index++;
            }
        }

        GarbageCollectBlobsIfSafe(mainImagePath, entries);
    }

    /// <summary>
    /// Reads the actual on-disk length of every blob in <paramref name="mainImagePath"/>'s
    /// shared blob store, keyed by its content hash (the blob's file name, without extension).
    /// Used by <see cref="Prune"/> to size <c>maxTotalBytes</c> against real compressed bytes
    /// rather than snapshots' uncompressed logical sizes.
    /// </summary>
    private static Dictionary<string, long> LoadBlobSizes(string mainImagePath)
    {
        var blobDirectory = BlobDirectory(mainImagePath);
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        foreach (var blobPath in EnumerateBlobFiles(blobDirectory))
        {
            sizes[Path.GetFileNameWithoutExtension(blobPath)] = new FileInfo(blobPath).Length;
        }

        return sizes;
    }

    /// <summary>
    /// Enumerates every blob file in <paramref name="blobDirectory"/>, or an empty sequence if
    /// the directory doesn't exist. Shared by <see cref="LoadBlobSizes"/> and
    /// <see cref="GarbageCollectBlobs"/> so the blob store is only walked once per caller instead
    /// of each duplicating the same <see cref="Directory.EnumerateFiles(string, string, SearchOption)"/> call.
    /// </summary>
    private static IEnumerable<string> EnumerateBlobFiles(string blobDirectory) =>
        Directory.Exists(blobDirectory)
            ? Directory.EnumerateFiles(blobDirectory, "*.blob", SearchOption.AllDirectories)
            : [];

    /// <summary>
    /// Writes <paramref name="nodeMap"/> as a new timestamped snapshot of <paramref name="mainImagePath"/>.
    /// File content is deduplicated across all snapshots of this image via a shared,
    /// content-addressed blob store.
    /// </summary>
    /// <param name="nodeMap">The nodes to write.</param>
    /// <param name="capacityBytes">The disk's capacity, written into the header.</param>
    /// <param name="volumeLabel">The disk's volume label.</param>
    /// <param name="mainImagePath">The image the snapshot belongs to.</param>
    /// <param name="timestampUtc">The snapshot's timestamp, which names its index file.</param>
    /// <param name="level">The compression level.</param>
    /// <param name="cek">The content encryption key, or <c>null</c> for an unencrypted snapshot.</param>
    /// <param name="progress">Optional progress reporter, updated with a fraction in [0, 1].</param>
    /// <param name="finalCapacityBytes">
    /// When set, read once every node is written; its value replaces
    /// <paramref name="capacityBytes"/> in the header if it is larger, for a capacity that grew
    /// while the snapshot was written.
    /// </param>
    public static void WriteSnapshot(
        FileNodeMap nodeMap,
        ulong capacityBytes,
        string volumeLabel,
        string mainImagePath,
        DateTimeOffset timestampUtc,
        int level,
        byte[]? cek = null,
        IProgress<double>? progress = null,
        Func<ulong>? finalCapacityBytes = null)
    {
        // Finish off any blob directory a delete renamed away and the app exited before removing,
        // once per image and process: the app also does it at startup and a delete that renames
        // one starts its own cleanup, so scanning the folder on every auto-save adds nothing.
        if (SweptImagePaths.TryAdd(mainImagePath, 0))
        {
            StartPendingBlobDeletes(mainImagePath);
            DeleteLeftoverTempFiles(mainImagePath);
        }

        var indexPath = BuildSnapshotPath(mainImagePath, timestampUtc);
        SnapshotStore.Write(
            nodeMap, capacityBytes, volumeLabel, indexPath, BlobDirectory(mainImagePath), level, cek, progress, finalCapacityBytes);
    }

    /// <summary>
    /// Removes the temporary index and blob files a snapshot interrupted by a crash or power loss
    /// left behind; nothing else would ever delete them.
    /// </summary>
    /// <param name="mainImagePath">The disk's image path.</param>
    internal static void DeleteLeftoverTempFiles(string mainImagePath)
    {
        const string Suffix = ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(mainImagePath);
            var baseName = SnapshotStore.SnapshotBaseName(mainImagePath);
            var leftovers = new List<string>();
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            {
                leftovers.AddRange(Directory.EnumerateFiles(directory, $"{baseName}.*.mdr{Suffix}").Where(path =>
                {
                    var match = SnapshotPattern().Match(Path.GetFileName(path)[..^Suffix.Length]);
                    return match.Success && string.Equals(match.Groups["base"].Value, baseName, StringComparison.OrdinalIgnoreCase);
                }));
            }

            var blobDirectory = BlobDirectory(mainImagePath);
            if (Directory.Exists(blobDirectory))
            {
                leftovers.AddRange(Directory.EnumerateFiles(blobDirectory, "*.blob.*" + Suffix, SearchOption.AllDirectories));
            }

            foreach (var path in leftovers)
            {
                // One file that can't be deleted must not keep the others around.
                try
                {
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.LogWarning(ex, "Failed to remove leftover snapshot temporary file '{Path}'", path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogWarning(ex, "Failed to remove leftover snapshot temporary files of '{Path}'", mainImagePath);
        }
    }

    private static string BlobDirectory(string mainImagePath) => SnapshotStore.ComputeBlobDirectory(mainImagePath);

    /// <summary>
    /// Derives the shared blob directory from a snapshot index file's own path (rather than
    /// the main image path, which the caller may not have on hand), by extracting the main
    /// image's base name from the snapshot's timestamped filename.
    /// </summary>
    private static string BlobDirectoryFromSnapshotPath(string indexPath)
    {
        var directory = Path.GetDirectoryName(indexPath) ?? string.Empty;
        var match = SnapshotPattern().Match(Path.GetFileName(indexPath));
        var baseName = match.Success ? match.Groups["base"].Value : Path.GetFileNameWithoutExtension(indexPath);
        return Path.Combine(directory, baseName + ".snapblobs");
    }

    /// <summary>
    /// Computes (or reuses) the SHA-256 hash of <paramref name="node"/>'s current content.
    /// Cached on the node against <see cref="FileNode.ContentVersion"/>, which is bumped only
    /// when content actually changes — this avoids rehashing every file on every dirty
    /// auto-save tick when only a subset of files changed since the last snapshot.
    /// </summary>
    private static byte[] ComputeHash(FileNode node, FileContent data)
    {
        // Read once: the hash and the version it belongs to travel together in one object.
        if (node.CachedContentHash is { } cached && cached.Version == node.ContentVersion)
        {
            return cached.Hash;
        }

        // Capture the version before hashing: a write landing mid-hash then leaves the cache keyed
        // to the older version, so it's recomputed next time instead of passing off a hash of
        // mixed content as the newer version's.
        var version = node.ContentVersion;
        var fileSize = (long)Math.Min(node.FileInfo.FileSize, (ulong)data.Length);
        using var incrementalHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        data.HashInto(incrementalHash, fileSize);
        var hash = incrementalHash.GetHashAndReset();

        node.CachedContentHash = new(hash, version);
        return hash;
    }

    /// <summary>
    /// Runs <see cref="GarbageCollectBlobs"/> over <paramref name="remaining"/>, unless one of them
    /// could not be read: the blobs such a snapshot references are unknown, so sweeping would
    /// delete them if its index was only transiently unreadable (e.g. locked by a scanner).
    /// Collection resumes once the unreadable snapshot has been pruned or deleted.
    /// </summary>
    /// <param name="mainImagePath">The main image whose blob store is collected.</param>
    /// <param name="remaining">Every snapshot of the image still on disk.</param>
    private static void GarbageCollectBlobsIfSafe(string mainImagePath, List<SnapshotListEntry> remaining)
    {
        if (remaining.Any(e => !e.IsReadable))
        {
            Logger.LogWarningThrottled(
                $"blob-gc-skipped:{mainImagePath}", TimeSpan.FromMinutes(10),
                "Skipped snapshot blob cleanup for '{Path}': a snapshot index could not be read", mainImagePath);
            return;
        }

        GarbageCollectBlobs(mainImagePath, remaining.Select(e => e.Summary));
    }

    /// <summary>
    /// Deletes every blob in this image's blob directory that is not referenced by any of
    /// <paramref name="summaries"/> (mark-and-sweep; no persistent reference counts). Callers
    /// pass the summaries of every snapshot still on disk, already parsed once by
    /// <see cref="ListSnapshotEntries"/>, so this never re-scans or re-parses snapshot indexes.
    /// </summary>
    private static void GarbageCollectBlobs(string mainImagePath, IEnumerable<SnapshotStore.SnapshotSummary> summaries)
    {
        var blobDirectory = BlobDirectory(mainImagePath);

        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var summary in summaries)
        {
            foreach (var hash in summary.ReferencedHashesHex)
            {
                referenced.Add(hash);
            }
        }

        foreach (var blobPath in EnumerateBlobFiles(blobDirectory))
        {
            var hashHex = Path.GetFileNameWithoutExtension(blobPath);
            if (referenced.Contains(hashHex))
            {
                continue;
            }

            try
            {
                File.Delete(blobPath);
            }
            catch (IOException ex)
            {
                Logger.LogWarningThrottled(
                    $"blob-gc-failed:{blobPath}", TimeSpan.FromMinutes(10),
                    "Failed to delete unreferenced blob '{Path}': {Error}", blobPath, ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                Logger.LogWarningThrottled(
                    $"blob-gc-failed:{blobPath}", TimeSpan.FromMinutes(10),
                    "Failed to delete unreferenced blob '{Path}': {Error}", blobPath, ex.Message);
            }
        }
    }

    [GeneratedRegex(@"^(?<base>.+)\.(?<ts>\d{8}-\d{6})(-(?<seq>\d+))?\.mdr$", RegexOptions.IgnoreCase)]
    private static partial Regex SnapshotPattern();

    /// <summary>
    /// Metadata for a single snapshot file.
    /// </summary>
    public readonly record struct SnapshotInfo(string Path, DateTimeOffset TimestampUtc, long SizeBytes);

    /// <summary>
    /// One node listed by <see cref="ListSnapshotContents"/>: its path, whether it is a
    /// directory, and its logical size in bytes.
    /// </summary>
    public readonly record struct SnapshotContentEntry(string Path, bool IsDirectory, ulong SizeBytes);

    /// <summary>
    /// Result of comparing a snapshot against a disk's live contents, as computed by
    /// <see cref="DiffAgainstCurrent"/>.
    /// </summary>
    public readonly record struct SnapshotDiffResult(
        IReadOnlyList<string> AddedFiles,
        IReadOnlyList<string> RemovedFiles,
        IReadOnlyList<string> ModifiedFiles,
        IReadOnlyList<string> AddedDirectories,
        IReadOnlyList<string> RemovedDirectories,
        int UnchangedFileCount)
    {
        /// <summary>
        /// <c>true</c> when the snapshot differs from the current contents in any way (any
        /// added, removed, or modified file or directory); <c>false</c> when they are identical.
        /// </summary>
        public bool HasChanges =>
            AddedFiles.Count > 0 || RemovedFiles.Count > 0 || ModifiedFiles.Count > 0 ||
            AddedDirectories.Count > 0 || RemovedDirectories.Count > 0;
    }
}
