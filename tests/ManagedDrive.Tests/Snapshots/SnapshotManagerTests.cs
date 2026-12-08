using System.IO.Compression;
using System.Security.Cryptography;

namespace ManagedDrive.Tests;

public sealed class SnapshotManagerTests : IDisposable
{
    private readonly string _dir;
    private readonly string _mainImagePath;

    public SnapshotManagerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ManagedDrive.Tests." + Guid.NewGuid());
        Directory.CreateDirectory(_dir);
        _mainImagePath = Path.Combine(_dir, "disk.mdr");
    }

    private int BlobCount => Directory.Exists(BlobDirectory)
        ? Directory.EnumerateFiles(BlobDirectory, "*.blob", SearchOption.AllDirectories).Count()
        : 0;

    private string BlobDirectory => Path.Combine(_dir, "disk.snapblobs");

    [Fact]
    public void BuildSnapshotPath_AppendsSequenceOnSameSecondCollision()
    {
        var timestamp = new DateTimeOffset(2026, 7, 7, 22, 9, 0, TimeSpan.Zero);

        var first = SnapshotManager.BuildSnapshotPath(_mainImagePath, timestamp);
        File.WriteAllBytes(first, []);

        var second = SnapshotManager.BuildSnapshotPath(_mainImagePath, timestamp);
        Assert.NotEqual(first, second);
        Assert.EndsWith("-1.mdr", second);

        File.WriteAllBytes(second, []);
        var third = SnapshotManager.BuildSnapshotPath(_mainImagePath, timestamp);
        Assert.EndsWith("-2.mdr", third);
    }

    /// <summary>
    /// A corrupt index must not stop the deletion of the other snapshots and the blob directory.
    /// </summary>
    [Fact]
    public void DeleteAllSnapshots_CorruptIndexAlongsideValidOne_DeletesBothAndBlobDirectory()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [1, 2, 3]);
        var corrupt = SnapshotManager.BuildSnapshotPath(_mainImagePath, new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));
        File.WriteAllBytes(corrupt, [0xDE, 0xAD, 0xBE, 0xEF]);

        var allDeleted = SnapshotManager.DeleteAllSnapshots(_mainImagePath);

        Assert.True(allDeleted);
        Assert.Empty(Directory.EnumerateFiles(_dir, "disk.*.mdr"));
        Assert.False(Directory.Exists(BlobDirectory));
    }

    /// <summary>
    /// A snapshot index that can't be deleted must be reported, so a caller relying on the
    /// deletion (encrypting the disk) doesn't proceed as if it had succeeded.
    /// </summary>
    [Fact]
    public void DeleteAllSnapshots_LockedIndexFile_ReturnsFalse()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [1, 2, 3]);
        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        bool allDeleted;
        using (new FileStream(snapshot.Path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            allDeleted = SnapshotManager.DeleteAllSnapshots(_mainImagePath);
        }

        Assert.False(allDeleted);
        Assert.True(File.Exists(snapshot.Path));
    }

    [Fact]
    public void DeleteSnapshot_InvalidSnapshotFileName_Throws()
    {
        var invalidPath = Path.Combine(_dir, "not-a-snapshot.txt");

        Assert.Throws<ArgumentException>(() => SnapshotManager.DeleteSnapshot(_mainImagePath, invalidPath));
    }

    [Fact]
    public void DeleteSnapshot_NonExistentPath_IsNoOp()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [1, 2, 3]);

        var neverWritten = SnapshotManager.BuildSnapshotPath(_mainImagePath, new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));
        SnapshotManager.DeleteSnapshot(_mainImagePath, neverWritten);

        Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
        Assert.Equal(1, BlobCount);
    }

    [Fact]
    public void DeleteSnapshot_OrphanedBlob_IsGarbageCollectedWhenNoRemainingSnapshotReferencesIt()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [3, 3, 3]);
        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        Assert.Equal(1, BlobCount);

        SnapshotManager.DeleteSnapshot(_mainImagePath, snapshot.Path);

        Assert.Equal(0, BlobCount);
    }

    /// <summary>
    /// The directories a delete renamed away and the background delete has not removed yet.
    /// </summary>
    private string[] PendingBlobDirectories => Directory.GetDirectories(_dir, "disk.snapblobs.deleting-*");

    /// <summary>
    /// Waits until the background delete of the renamed blob directories has finished.
    /// </summary>
    private void WaitForPendingBlobDeletes() =>
        Assert.True(
            SpinWait.SpinUntil(() => PendingBlobDirectories.Length == 0, TimeSpan.FromSeconds(10)),
            "The renamed blob directory was not deleted in the background.");

    /// <summary>
    /// Deleting the only snapshot frees the blob directory name at once (renamed away) and the
    /// renamed directory is then removed in the background.
    /// </summary>
    [Fact]
    public void DeleteSnapshot_LastSnapshot_RenamesBlobDirectoryAndDeletesItInBackground()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [3, 3, 3]);
        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
        Assert.True(Directory.Exists(BlobDirectory));

        SnapshotManager.DeleteSnapshot(_mainImagePath, snapshot.Path);

        Assert.False(Directory.Exists(BlobDirectory));
        WaitForPendingBlobDeletes();
    }

    /// <summary>
    /// When the image's folder is not reachable the snapshot listing is empty without meaning
    /// "no snapshots", so the delete must not touch anything or fail.
    /// </summary>
    [Fact]
    public void DeleteSnapshot_ImageFolderMissing_DoesNothing()
    {
        var missingFolder = Path.Combine(_dir, "offline-share");
        var image = Path.Combine(missingFolder, "disk.mdr");
        var snapshot = SnapshotManager.BuildSnapshotPath(image, new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        SnapshotManager.DeleteSnapshot(image, snapshot);

        Assert.False(Directory.Exists(missingFolder));
        Assert.Empty(PendingBlobDirectories);
    }

    /// <summary>
    /// Deleting the last snapshot while the image's folder is reachable still removes the blob store.
    /// </summary>
    [Fact]
    public void DeleteSnapshot_LastSnapshotFolderReachable_RemovesBlobStore()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [3, 3, 3]);
        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        SnapshotManager.DeleteSnapshot(_mainImagePath, snapshot.Path);

        Assert.False(Directory.Exists(BlobDirectory));
        WaitForPendingBlobDeletes();
    }

    /// <summary>
    /// A new snapshot written right after the last one was deleted gets a fresh blob store while
    /// the old one is still being removed.
    /// </summary>
    [Fact]
    public void WriteSnapshot_AfterLastSnapshotDeleted_UsesFreshBlobDirectory()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [3, 3, 3]);
        SnapshotManager.DeleteSnapshot(_mainImagePath, Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath)).Path);

        WriteSnapshotWithFile(new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), "\\b.txt", [4, 4, 4]);

        Assert.Equal(1, BlobCount);
        WaitForPendingBlobDeletes();
    }

    /// <summary>
    /// The startup sweep removes leftover renamed blob directories of any image in the folders of
    /// the known disks, including one whose image is gone.
    /// </summary>
    [Fact]
    public void StartPendingBlobDeletes_KnownImageFolder_DeletesLeftoversOfAnyImage()
    {
        var leftover = Path.Combine(_dir, "gone-disk.snapblobs.deleting-abc");
        Directory.CreateDirectory(leftover);
        File.WriteAllText(Path.Combine(leftover, "x.blob"), "x");
        var unrelated = Path.Combine(_dir, "photos");
        Directory.CreateDirectory(unrelated);

        SnapshotManager.StartPendingBlobDeletes([_mainImagePath, null]);

        Assert.True(SpinWait.SpinUntil(() => !Directory.Exists(leftover), TimeSpan.FromSeconds(10)));
        Assert.True(Directory.Exists(unrelated));
    }

    /// <summary>
    /// A renamed blob directory left behind by an app exit is removed by the next snapshot write.
    /// </summary>
    [Fact]
    public void WriteSnapshot_LeftoverPendingBlobDirectory_IsDeleted()
    {
        var leftover = BlobDirectory + ".deleting-abc";
        Directory.CreateDirectory(leftover);
        File.WriteAllText(Path.Combine(leftover, "x.blob"), "x");

        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [3, 3, 3]);

        WaitForPendingBlobDeletes();
        Assert.Equal(1, BlobCount);
    }

    [Fact]
    public void DeleteSnapshot_RemovesOnlyTargetIndex_LeavesOthersIntact()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [1, 2, 3]);
        WriteSnapshotWithFile(new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), "\\b.txt", [4, 5, 6]);
        WriteSnapshotWithFile(new(2026, 1, 3, 0, 0, 0, TimeSpan.Zero), "\\c.txt", [7, 8, 9]);

        var snapshots = SnapshotManager.ListSnapshots(_mainImagePath);
        var target = snapshots[1];

        SnapshotManager.DeleteSnapshot(_mainImagePath, target.Path);

        Assert.False(File.Exists(target.Path));
        var remaining = SnapshotManager.ListSnapshots(_mainImagePath);
        Assert.Equal(2, remaining.Count);
        Assert.DoesNotContain(remaining, s => s.Path == target.Path);
    }

    [Fact]
    public void DeleteSnapshot_SharedBlobStillReferencedByRemainingSnapshot_IsNotGarbageCollected()
    {
        var shared = new byte[] { 1, 1, 1 };
        var unique = new byte[] { 2, 2, 2 };

        var nodeMapA = new FileNodeMap();
        nodeMapA.Add("\\", MakeDir());
        nodeMapA.Add("\\shared.txt", MakeFile(shared));
        nodeMapA.Add("\\unique.txt", MakeFile(unique));
        SnapshotManager.WriteSnapshot(nodeMapA, 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 0);

        var nodeMapB = new FileNodeMap();
        nodeMapB.Add("\\", MakeDir());
        nodeMapB.Add("\\shared.txt", MakeFile(shared));
        SnapshotManager.WriteSnapshot(nodeMapB, 1024, "Label", _mainImagePath,
            new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), 0);

        Assert.Equal(2, BlobCount);

        var oldest = SnapshotManager.ListSnapshots(_mainImagePath)[0];
        SnapshotManager.DeleteSnapshot(_mainImagePath, oldest.Path);

        Assert.Equal(1, BlobCount);
        var remaining = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
        var loaded = SnapshotManager.LoadSnapshot(remaining.Path, out _, out _);
        Assert.True(loaded.TryGet("\\shared.txt", out _));
    }

    [Fact]
    public void LoadSnapshot_CaseVariantNamesCaseSensitive_KeepsBoth()
    {
        var snapshot = WriteCaseVariantSnapshot();

        var loaded = SnapshotManager.LoadSnapshot(snapshot.Path, out _, out _, caseSensitive: true);

        Assert.True(loaded.TryGet("\\A.txt", out _));
        Assert.True(loaded.TryGet("\\a.txt", out _));
    }

    [Fact]
    public void LoadSnapshot_CaseVariantNamesCaseInsensitive_Throws()
    {
        var snapshot = WriteCaseVariantSnapshot();

        Assert.Throws<InvalidDataException>(() => SnapshotManager.LoadSnapshot(snapshot.Path, out _, out _));
    }

    [Fact]
    public void LoadSnapshot_DefaultMode_LooksUpIgnoringCase()
    {
        var nodeMap = new FileNodeMap();
        nodeMap.Add("\\", MakeDir());
        nodeMap.Add("\\Folder", MakeDir());
        nodeMap.Add("\\Folder\\Readme.TXT", MakeFile([1, 2, 3]));
        SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 0);
        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        var loaded = SnapshotManager.LoadSnapshot(snapshot.Path, out _, out _);

        Assert.True(loaded.TryGet("\\folder\\readme.txt", out _));
    }

    [Fact]
    public void DiffAgainstCurrent_CaseSensitiveDiskWithCaseVariantNames_ComparesEachFileOnItsOwn()
    {
        var snapshot = WriteCaseVariantSnapshot();
        var current = new FileNodeMap(caseSensitive: true);
        current.Add("\\", MakeDir());
        current.Add("\\A.txt", MakeFile([1, 1, 1]));
        current.Add("\\a.txt", MakeFile([9, 9, 9]));

        var diff = SnapshotManager.DiffAgainstCurrent(snapshot.Path, current);

        Assert.Equal(["\\a.txt"], diff.ModifiedFiles);
        Assert.Empty(diff.AddedFiles);
        Assert.Empty(diff.RemovedFiles);
        Assert.Equal(1, diff.UnchangedFileCount);
    }

    /// <summary>
    /// Writes a snapshot of a case-sensitive disk holding <c>\A.txt</c> and <c>\a.txt</c> with
    /// different content.
    /// </summary>
    /// <returns>The snapshot that was written.</returns>
    private SnapshotManager.SnapshotInfo WriteCaseVariantSnapshot()
    {
        var nodeMap = new FileNodeMap(caseSensitive: true);
        nodeMap.Add("\\", MakeDir());
        nodeMap.Add("\\A.txt", MakeFile([1, 1, 1]));
        nodeMap.Add("\\a.txt", MakeFile([2, 2, 2]));
        SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 0);
        return Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
    }

    [Fact]
    public void DiffAgainstCurrent_AnyChangeKind_HasChangesIsTrue()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [1, 2, 3]);
        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        var current = new FileNodeMap();
        current.Add("\\", MakeDir());
        current.Add("\\a.txt", MakeFile([1, 2, 3]));
        current.Add("\\b.txt", MakeFile([4, 5, 6]));

        var diff = SnapshotManager.DiffAgainstCurrent(snapshot.Path, current);

        Assert.True(diff.HasChanges);
    }

    [Fact]
    public void DiffAgainstCurrent_DetectsAddedFile()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [1, 2, 3]);
        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        var current = new FileNodeMap();
        current.Add("\\", MakeDir());
        current.Add("\\a.txt", MakeFile([1, 2, 3]));
        current.Add("\\b.txt", MakeFile([4, 5, 6]));

        var diff = SnapshotManager.DiffAgainstCurrent(snapshot.Path, current);

        Assert.Equal(["\\b.txt"], diff.AddedFiles);
        Assert.Empty(diff.RemovedFiles);
        Assert.Empty(diff.ModifiedFiles);
        Assert.Equal(1, diff.UnchangedFileCount);
    }

    [Fact]
    public void DiffAgainstCurrent_DetectsModifiedFile()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [1, 2, 3]);
        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        var current = new FileNodeMap();
        current.Add("\\", MakeDir());
        current.Add("\\a.txt", MakeFile([9, 9, 9]));

        var diff = SnapshotManager.DiffAgainstCurrent(snapshot.Path, current);

        Assert.Equal(["\\a.txt"], diff.ModifiedFiles);
        Assert.Empty(diff.AddedFiles);
        Assert.Empty(diff.RemovedFiles);
        Assert.Equal(0, diff.UnchangedFileCount);
    }

    [Fact]
    public void DiffAgainstCurrent_DetectsRemovedFile()
    {
        var nodeMap = new FileNodeMap();
        nodeMap.Add("\\", MakeDir());
        nodeMap.Add("\\a.txt", MakeFile([1, 2, 3]));
        nodeMap.Add("\\b.txt", MakeFile([4, 5, 6]));
        SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 0);
        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        var current = new FileNodeMap();
        current.Add("\\", MakeDir());
        current.Add("\\a.txt", MakeFile([1, 2, 3]));

        var diff = SnapshotManager.DiffAgainstCurrent(snapshot.Path, current);

        Assert.Equal(["\\b.txt"], diff.RemovedFiles);
        Assert.Empty(diff.AddedFiles);
        Assert.Empty(diff.ModifiedFiles);
        Assert.Equal(1, diff.UnchangedFileCount);
    }

    /// <summary>
    /// A file replaced by a directory at the same path is a change, so an unchanged-since-snapshot
    /// check doesn't skip taking a new snapshot.
    /// </summary>
    [Fact]
    public void DiffAgainstCurrent_FileReplacedByDirectory_ReportsRemovalAndAddition()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a", [1, 2, 3]);
        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        var current = new FileNodeMap();
        current.Add("\\", MakeDir());
        current.Add("\\a", MakeDir());

        var diff = SnapshotManager.DiffAgainstCurrent(snapshot.Path, current);

        Assert.True(diff.HasChanges);
        Assert.Equal(["\\a"], diff.RemovedFiles);
        Assert.Equal(["\\a"], diff.AddedDirectories);
    }

    /// <summary>
    /// A real disk image that merely has a snapshot-like name is not one of the disk's snapshots,
    /// so deleting the snapshots must leave it alone.
    /// </summary>
    [Fact]
    public void DeleteAllSnapshots_DiskImageWithSnapshotLikeName_IsLeftAlone()
    {
        var lookalike = Path.Combine(_dir, "disk.20240101-120000.mdr");
        File.WriteAllBytes(lookalike, "MDRD"u8.ToArray());

        var allDeleted = SnapshotManager.DeleteAllSnapshots(_mainImagePath);

        Assert.True(allDeleted);
        Assert.True(File.Exists(lookalike));
        Assert.Empty(SnapshotManager.ListSnapshots(_mainImagePath));
    }

    [Fact]
    public void DiffAgainstCurrent_EmptyFileUnchanged_NotListedAsModified()
    {
        var nodeMap = new FileNodeMap();
        nodeMap.Add("\\", MakeDir());
        nodeMap.Add("\\empty.txt", MakeFile([]));
        SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 0);
        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        var current = new FileNodeMap();
        current.Add("\\", MakeDir());
        current.Add("\\empty.txt", MakeFile([]));

        var diff = SnapshotManager.DiffAgainstCurrent(snapshot.Path, current);

        Assert.Empty(diff.ModifiedFiles);
        Assert.Equal(1, diff.UnchangedFileCount);
    }

    [Fact]
    public void DiffAgainstCurrent_IdenticalContents_HasChangesIsFalse()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [1, 2, 3]);
        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        var current = new FileNodeMap();
        current.Add("\\", MakeDir());
        current.Add("\\a.txt", MakeFile([1, 2, 3]));

        var diff = SnapshotManager.DiffAgainstCurrent(snapshot.Path, current);

        Assert.False(diff.HasChanges);
    }

    [Fact]
    public void DiffAgainstCurrent_UnchangedFile_NotListedAsModified()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [1, 2, 3]);
        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        var current = new FileNodeMap();
        current.Add("\\", MakeDir());
        current.Add("\\a.txt", MakeFile([1, 2, 3]));

        var diff = SnapshotManager.DiffAgainstCurrent(snapshot.Path, current);

        Assert.Empty(diff.AddedFiles);
        Assert.Empty(diff.RemovedFiles);
        Assert.Empty(diff.ModifiedFiles);
        Assert.Equal(1, diff.UnchangedFileCount);
    }

    public void Dispose()
    {
        // A delete of the last snapshot removes its renamed blob directory in the background;
        // let that finish so it does not race the cleanup of the test directory below.
        SpinWait.SpinUntil(() => PendingBlobDirectories.Length == 0, TimeSpan.FromSeconds(10));

        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void IsSnapshotFileName_DistinguishesSnapshotsFromMainImage()
    {
        Assert.False(SnapshotManager.IsSnapshotFileName("disk.mdr"));
        Assert.True(SnapshotManager.IsSnapshotFileName("disk.20260707-220900.mdr"));
        Assert.True(SnapshotManager.IsSnapshotFileName("disk.20260707-220900-1.mdr"));
    }

    [Fact]
    public void ListSnapshotContents_ReturnsAllPathsWithSizes()
    {
        var nodeMap = new FileNodeMap();
        nodeMap.Add("\\", MakeDir());
        nodeMap.Add("\\Sub", MakeDir());
        nodeMap.Add("\\a.txt", MakeFile([1, 2, 3]));
        SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 0);

        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
        var entries = SnapshotManager.ListSnapshotContents(snapshot.Path);

        Assert.Contains(entries, e => e.Path == "\\" && e.IsDirectory);
        Assert.Contains(entries, e => e.Path == "\\Sub" && e.IsDirectory);
        Assert.Contains(entries, e => e.Path == "\\a.txt" && !e.IsDirectory && e.SizeBytes == 3);
    }

    [Fact]
    public void LoadSnapshot_EncryptedBlobWithoutCek_ThrowsPasswordRequired()
    {
        var cek = DiskImageSerializer.GenerateCek();
        var nodeMap = new FileNodeMap();
        nodeMap.Add("\\", MakeDir());
        nodeMap.Add("\\a.txt", MakeFile([1, 2, 3]));
        SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 1, cek);

        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        Assert.Throws<ImagePasswordRequiredException>(() =>
            SnapshotManager.LoadSnapshot(snapshot.Path, out _, out _, cek: null));
    }

    [Fact]
    public void LoadSnapshot_EncryptedBlobWithWrongCek_ThrowsInvalidData()
    {
        var cek = DiskImageSerializer.GenerateCek();
        var wrongCek = DiskImageSerializer.GenerateCek();
        var nodeMap = new FileNodeMap();
        nodeMap.Add("\\", MakeDir());
        nodeMap.Add("\\a.txt", MakeFile([1, 2, 3]));
        SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 1, cek);

        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        Assert.Throws<InvalidDataException>(() =>
            SnapshotManager.LoadSnapshot(snapshot.Path, out _, out _, wrongCek));
    }

    /// <summary>
    /// A blob whose content no longer matches its name (bit rot that keeps the length intact) must
    /// fail the restore instead of silently loading damaged data.
    /// </summary>
    [Fact]
    public void LoadSnapshot_UnencryptedBlobWithFlippedByte_ThrowsInvalidData()
    {
        var content = "distinctive-snapshot-content"u8.ToArray();
        var nodeMap = new FileNodeMap();
        nodeMap.Add("\\", MakeDir());
        nodeMap.Add("\\a.txt", MakeFile(content));
        SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 0, cek: null);

        var blobPath = Directory.EnumerateFiles(BlobDirectory, "*.blob", SearchOption.AllDirectories).Single();
        var bytes = File.ReadAllBytes(blobPath);
        var position = bytes.AsSpan().IndexOf(content);
        Assert.True(position >= 0);
        bytes[position + 2] ^= 0x01;
        File.WriteAllBytes(blobPath, bytes);

        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        Assert.Throws<InvalidDataException>(() =>
            SnapshotManager.LoadSnapshot(snapshot.Path, out _, out _, cek: null));
    }

    [Fact]
    public void WriteSnapshot_EncryptedAcrossMultipleChunks_RoundTrips()
    {
        // Force a tiny chunk size so a small file's blob spans several chunks, exercising the
        // chunked AES-GCM blob path without allocating a real 64 MB buffer.
        ChunkedGcm.TestChunkSizeOverride = 64;
        try
        {
            var cek = DiskImageSerializer.GenerateCek();
            var content = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 20).Select(i => $"line {i} of content;")));

            var nodeMap = new FileNodeMap();
            nodeMap.Add("\\", MakeDir());
            nodeMap.Add("\\a.txt", MakeFile(content));
            SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", _mainImagePath,
                new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 1, cek);

            var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
            var loaded = SnapshotManager.LoadSnapshot(snapshot.Path, out _, out _, cek);

            Assert.True(loaded.TryGet("\\a.txt", out var node));
            Assert.Equal(content, node!.FileData!.ToArray(content.Length));
        }
        finally
        {
            ChunkedGcm.TestChunkSizeOverride = null;
        }
    }

    [Fact]
    public void LoadSnapshot_EncryptedAcrossMultipleChunksWithWrongCek_ThrowsInvalidData()
    {
        ChunkedGcm.TestChunkSizeOverride = 64;
        try
        {
            var cek = DiskImageSerializer.GenerateCek();
            var wrongCek = DiskImageSerializer.GenerateCek();
            var content = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 20).Select(i => $"line {i} of content;")));

            var nodeMap = new FileNodeMap();
            nodeMap.Add("\\", MakeDir());
            nodeMap.Add("\\a.txt", MakeFile(content));
            SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", _mainImagePath,
                new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 1, cek);

            var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

            Assert.Throws<InvalidDataException>(() =>
                SnapshotManager.LoadSnapshot(snapshot.Path, out _, out _, wrongCek));
        }
        finally
        {
            ChunkedGcm.TestChunkSizeOverride = null;
        }
    }

    [Fact]
    public void LoadSnapshot_LegacyWholeBlobEncryptedBlob_StillLoads()
    {
        var cek = DiskImageSerializer.GenerateCek();
        var content = new byte[] { 7, 7, 7 };

        // Write a normal encrypted snapshot first so the index and blob directory exist with the
        // expected layout, then hand-overwrite the blob it produced in the pre-chunking format
        // (flag without the chunked bit; nonce+tag+whole ciphertext) to simulate a blob written
        // before BlobFlagChunked existed.
        var nodeMap = new FileNodeMap();
        nodeMap.Add("\\", MakeDir());
        nodeMap.Add("\\a.txt", MakeFile(content));
        SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 0, cek);

        var blobPath = Directory.EnumerateFiles(BlobDirectory, "*.blob", SearchOption.AllDirectories).Single();

        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[content.Length];
        var tag = new byte[16];
        using (var aesGcm = new AesGcm(cek, 16))
        {
            aesGcm.Encrypt(nonce, content, ciphertext, tag);
        }

        using (var stream = new FileStream(blobPath, FileMode.Create, FileAccess.Write))
        {
            stream.WriteByte(0b010); // Encrypted, not Compressed, not Chunked
            stream.Write(nonce);
            stream.Write(tag);
            stream.Write(ciphertext);
        }

        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
        var loaded = SnapshotManager.LoadSnapshot(snapshot.Path, out _, out _, cek);

        Assert.True(loaded.TryGet("\\a.txt", out var node));
        Assert.Equal(content, node!.FileData!.ToArray(content.Length));
    }

    /// <summary>
    /// A legacy whole-blob encrypted blob failing authentication reads as corruption, like a
    /// chunked one.
    /// </summary>
    [Fact]
    public void LoadSnapshot_LegacyWholeBlobEncryptedBlobWithWrongCek_ThrowsInvalidData()
    {
        var cek = DiskImageSerializer.GenerateCek();
        var content = new byte[] { 7, 7, 7 };
        var nodeMap = new FileNodeMap();
        nodeMap.Add("\\", MakeDir());
        nodeMap.Add("\\a.txt", MakeFile(content));
        SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 0, cek);
        var blobPath = Directory.EnumerateFiles(BlobDirectory, "*.blob", SearchOption.AllDirectories).Single();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[content.Length];
        var tag = new byte[16];
        using (var aesGcm = new AesGcm(cek, 16))
        {
            aesGcm.Encrypt(nonce, content, ciphertext, tag);
        }

        using (var stream = new FileStream(blobPath, FileMode.Create, FileAccess.Write))
        {
            stream.WriteByte(0b010); // Encrypted, not Compressed, not Chunked
            stream.Write(nonce);
            stream.Write(tag);
            stream.Write(ciphertext);
        }

        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        Assert.Throws<InvalidDataException>(() =>
            SnapshotManager.LoadSnapshot(snapshot.Path, out _, out _, DiskImageSerializer.GenerateCek()));
    }

    [Fact]
    public void WriteSnapshot_CompressedBlob_FlagsZstd()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt",
            "hello world, this is compressible content"u8.ToArray(), 1);

        var blobPath = Directory.EnumerateFiles(BlobDirectory, "*.blob", SearchOption.AllDirectories).Single();
        var flag = File.ReadAllBytes(blobPath)[0];

        Assert.Equal(0b1001, flag); // Compressed | Zstd
    }

    [Fact]
    public void LoadSnapshot_LegacyGzipCompressedBlob_StillLoads()
    {
        var content = "hello world, this is compressible content"u8.ToArray();

        // Write a normal snapshot first so the index/blob directory exist with the expected
        // layout, then hand-overwrite the blob it produced in the pre-Zstd gzip format (flag
        // without the Zstd bit) to simulate a blob written before BlobFlagZstd existed.
        var nodeMap = new FileNodeMap();
        nodeMap.Add("\\", MakeDir());
        nodeMap.Add("\\a.txt", MakeFile(content));
        SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 1);

        var blobPath = Directory.EnumerateFiles(BlobDirectory, "*.blob", SearchOption.AllDirectories).Single();

        using (var stream = new FileStream(blobPath, FileMode.Create, FileAccess.Write))
        {
            stream.WriteByte(0b001); // Compressed, not Zstd (legacy gzip), not Encrypted
            using var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true);
            gzip.Write(content);
        }

        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
        var loaded = SnapshotManager.LoadSnapshot(snapshot.Path, out _, out _);

        Assert.True(loaded.TryGet("\\a.txt", out var node));
        Assert.Equal(content, node!.FileData!.ToArray(content.Length));
    }

    [Fact]
    public void LoadSnapshot_MixedGzipAndZstdBlobsInSameIndex_BothLoad()
    {
        var legacyContent = "hello world, this is compressible content"u8.ToArray();
        var freshContent = "a completely different piece of content"u8.ToArray();

        var nodeMap = new FileNodeMap();
        nodeMap.Add("\\", MakeDir());
        nodeMap.Add("\\legacy.txt", MakeFile(legacyContent));
        SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 1);

        // Hand-overwrite the first snapshot's blob in the pre-Zstd gzip format, simulating
        // content written before Zstd support existed.
        var legacyBlobPath = Directory.EnumerateFiles(BlobDirectory, "*.blob", SearchOption.AllDirectories).Single();
        using (var stream = new FileStream(legacyBlobPath, FileMode.Create, FileAccess.Write))
        {
            stream.WriteByte(0b001); // Compressed, not Zstd
            using var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true);
            gzip.Write(legacyContent);
        }

        // A second snapshot adds a new file, which is written fresh (Zstd), while still
        // referencing the untouched legacy gzip blob for the unchanged file.
        nodeMap.Add("\\fresh.txt", MakeFile(freshContent));
        SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", _mainImagePath,
            new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), 1);

        Assert.Equal(2, BlobCount);

        var latest = SnapshotManager.ListSnapshots(_mainImagePath).OrderBy(s => s.TimestampUtc).Last();
        var loaded = SnapshotManager.LoadSnapshot(latest.Path, out _, out _);

        Assert.True(loaded.TryGet("\\legacy.txt", out var legacyNode));
        Assert.Equal(legacyContent, legacyNode!.FileData!.ToArray(legacyContent.Length));
        Assert.True(loaded.TryGet("\\fresh.txt", out var freshNode));
        Assert.Equal(freshContent, freshNode!.FileData!.ToArray(freshContent.Length));
    }

    [Fact]
    public void LoadSnapshot_TruncatedBlob_ThrowsInvalidData()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [1, 2, 3, 4, 5]);

        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
        var blobFile = Directory.EnumerateFiles(BlobDirectory, "*.blob", SearchOption.AllDirectories).Single();

        // Truncate the (uncompressed, unencrypted) blob so its content is shorter than the file
        // size recorded in the index, simulating a corrupted/incompletely-written blob.
        var bytes = File.ReadAllBytes(blobFile);
        File.WriteAllBytes(blobFile, bytes[..^2]);

        Assert.Throws<InvalidDataException>(() => SnapshotManager.LoadSnapshot(snapshot.Path, out _, out _));
    }

    [Fact]
    public void LoadSnapshot_MissingBlob_ReturnsClearError()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [1, 2, 3]);

        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));

        var blobFile = Directory.EnumerateFiles(BlobDirectory, "*.blob", SearchOption.AllDirectories).Single();
        File.Delete(blobFile);

        Assert.Throws<InvalidDataException>(() => SnapshotManager.LoadSnapshot(snapshot.Path, out _, out _));
    }

    [Fact]
    public void Prune_BothLimits_EitherExceededTriggersCleanup()
    {
        // Distinct content per snapshot (not all-zero) so each gets its own blob instead of
        // deduplicating into one shared blob, which would defeat the size limit below.
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", Enumerable.Repeat((byte)1, 10).ToArray());
        WriteSnapshotWithFile(new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), "\\b.txt", Enumerable.Repeat((byte)2, 10).ToArray());
        WriteSnapshotWithFile(new(2026, 1, 3, 0, 0, 0, TimeSpan.Zero), "\\c.txt", Enumerable.Repeat((byte)3, 10).ToArray());

        // Count limit of 5 is not exceeded, but the actual blob-store size limit of 15 is (each
        // blob is 11 bytes: 1-byte flag header + 10-byte content), so pruning must still occur
        // based on size alone.
        SnapshotManager.Prune(_mainImagePath, maxCount: 5, maxTotalBytes: 15);

        var remaining = SnapshotManager.ListSnapshots(_mainImagePath);
        Assert.Single(remaining);
    }

    /// <summary>
    /// A corrupt index must not fail the whole listing; it is listed with size 0 so it can still
    /// be pruned or deleted.
    /// </summary>
    [Fact]
    public void ListSnapshots_CorruptIndex_ListedWithZeroSize()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [1, 2, 3]);
        var corrupt = SnapshotManager.BuildSnapshotPath(_mainImagePath, new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));
        File.WriteAllBytes(corrupt, [0xDE, 0xAD, 0xBE, 0xEF]);

        var snapshots = SnapshotManager.ListSnapshots(_mainImagePath);

        Assert.Equal(2, snapshots.Count);
        Assert.Equal(3, snapshots[0].SizeBytes);
        Assert.Equal(corrupt, snapshots[1].Path);
        Assert.Equal(0, snapshots[1].SizeBytes);
    }

    [Fact]
    public void Prune_CorruptOldestIndex_IsPrunedLikeAnyOther()
    {
        var corrupt = SnapshotManager.BuildSnapshotPath(_mainImagePath, new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        File.WriteAllBytes(corrupt, [0xDE, 0xAD, 0xBE, 0xEF]);
        WriteSnapshotWithFile(new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [1]);
        WriteSnapshotWithFile(new(2026, 1, 3, 0, 0, 0, TimeSpan.Zero), "\\b.txt", [2]);

        SnapshotManager.Prune(_mainImagePath, maxCount: 2, maxTotalBytes: null);

        Assert.False(File.Exists(corrupt));
        Assert.Equal(2, SnapshotManager.ListSnapshots(_mainImagePath).Count);
        Assert.Equal(2, BlobCount);
    }

    /// <summary>
    /// The blobs an unreadable index references are unknown, so blob collection must wait until
    /// that index is gone rather than delete blobs it may still need.
    /// </summary>
    [Fact]
    public void DeleteSnapshot_CorruptIndexRemaining_SkipsBlobGcUntilItIsGone()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [3, 3, 3]);
        var valid = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
        var corrupt = SnapshotManager.BuildSnapshotPath(_mainImagePath, new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));
        File.WriteAllBytes(corrupt, [0xDE, 0xAD, 0xBE, 0xEF]);

        SnapshotManager.DeleteSnapshot(_mainImagePath, valid.Path);

        Assert.Equal(1, BlobCount);

        SnapshotManager.DeleteSnapshot(_mainImagePath, corrupt);

        Assert.Equal(0, BlobCount);
    }

    [Fact]
    public void Prune_CountOnly_DeletesOldestFirst()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", new byte[10]);
        WriteSnapshotWithFile(new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), "\\b.txt", new byte[10]);
        WriteSnapshotWithFile(new(2026, 1, 3, 0, 0, 0, TimeSpan.Zero), "\\c.txt", new byte[10]);

        SnapshotManager.Prune(_mainImagePath, maxCount: 2, maxTotalBytes: null);

        var remaining = SnapshotManager.ListSnapshots(_mainImagePath);
        Assert.Equal(2, remaining.Count);
        Assert.All(remaining, s => Assert.True(s.TimestampUtc >= new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void ListSnapshots_SameSecondSnapshots_OrdersBySequenceNumber()
    {
        var timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i <= 10; i++)
        {
            WriteSnapshotWithFile(timestamp, $"\\file{i}.txt", new byte[10]);
        }

        var names = SnapshotManager.ListSnapshots(_mainImagePath).Select(s => Path.GetFileName(s.Path)).ToList();

        string[] expected = ["disk.20260101-000000.mdr", .. Enumerable.Range(1, 10).Select(i => $"disk.20260101-000000-{i}.mdr")];
        Assert.Equal(expected, names);
    }

    /// <summary>
    /// Snapshots taken in the same second are listed with the highest sequence number (the newest)
    /// first; sorting by timestamp alone would leave them oldest first.
    /// </summary>
    [Fact]
    public void ListSnapshotsNewestFirst_SameSecondSnapshots_ReturnsHighestSequenceFirst()
    {
        var timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i <= 10; i++)
        {
            WriteSnapshotWithFile(timestamp, $"\\file{i}.txt", new byte[10]);
        }

        var names = SnapshotManager.ListSnapshotsNewestFirst(_mainImagePath).Select(s => Path.GetFileName(s.Path)).ToList();

        string[] expected = [.. Enumerable.Range(1, 10).Reverse().Select(i => $"disk.20260101-000000-{i}.mdr"), "disk.20260101-000000.mdr"];
        Assert.Equal(expected, names);
    }

    /// <summary>
    /// Snapshots from different seconds are listed newest first, and a same-second pair keeps its
    /// own newest-first order within that second.
    /// </summary>
    [Fact]
    public void ListSnapshotsNewestFirst_MixedTimestamps_ReturnsNewestFirst()
    {
        var first = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var second = first.AddSeconds(5);
        WriteSnapshotWithFile(first, "\\a.txt", new byte[10]);
        WriteSnapshotWithFile(second, "\\b.txt", new byte[10]);
        WriteSnapshotWithFile(second, "\\c.txt", new byte[10]);

        var names = SnapshotManager.ListSnapshotsNewestFirst(_mainImagePath).Select(s => Path.GetFileName(s.Path)).ToList();

        Assert.Equal(["disk.20260101-000005-1.mdr", "disk.20260101-000005.mdr", "disk.20260101-000000.mdr"], names);
    }

    [Fact]
    public void Prune_SameSecondSnapshots_KeepsHighestSequenceNumber()
    {
        var timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i <= 10; i++)
        {
            WriteSnapshotWithFile(timestamp, $"\\file{i}.txt", new byte[10]);
        }

        SnapshotManager.Prune(_mainImagePath, maxCount: 1, maxTotalBytes: null);

        var remaining = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
        Assert.Equal("disk.20260101-000000-10.mdr", Path.GetFileName(remaining.Path));
    }

    [Fact]
    public void BuildSnapshotPath_NonMdrImage_KeepsFullFileNameAsBase()
    {
        var imgPath = Path.Combine(_dir, "disk.img");

        var path = SnapshotManager.BuildSnapshotPath(imgPath, new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        Assert.Equal("disk.img.20260101-000000.mdr", Path.GetFileName(path));
    }

    [Fact]
    public void ListSnapshots_MdrAndImgWithSameStem_DoNotSeeEachOthersSnapshots()
    {
        var imgPath = Path.Combine(_dir, "disk.img");
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\mdr.txt", new byte[10]);
        WriteSnapshotFor(imgPath, new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), "\\img.txt", new byte[10]);

        var mdrSnapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
        var imgSnapshot = Assert.Single(SnapshotManager.ListSnapshots(imgPath));

        Assert.Equal("disk.20260101-000000.mdr", Path.GetFileName(mdrSnapshot.Path));
        Assert.Equal("disk.img.20260102-000000.mdr", Path.GetFileName(imgSnapshot.Path));
        Assert.True(Directory.Exists(Path.Combine(_dir, "disk.img.snapblobs")));
    }

    [Fact]
    public void Prune_ImgImage_LeavesSameStemMdrSnapshotsAndBlobs()
    {
        var imgPath = Path.Combine(_dir, "disk.img");
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\mdr.txt", [1, 2, 3]);
        WriteSnapshotFor(imgPath, new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), "\\img.txt", [4, 5, 6]);

        SnapshotManager.Prune(imgPath, maxCount: 0, maxTotalBytes: null);

        Assert.Empty(SnapshotManager.ListSnapshots(imgPath));
        var remaining = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
        var loaded = SnapshotManager.LoadSnapshot(remaining.Path, out _, out _);
        Assert.True(loaded.TryGet("\\mdr.txt", out _));
    }

    [Fact]
    public void DeleteAllSnapshots_ImgImage_LeavesSameStemMdrSnapshots()
    {
        var imgPath = Path.Combine(_dir, "disk.img");
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\mdr.txt", new byte[10]);
        WriteSnapshotFor(imgPath, new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), "\\img.txt", new byte[10]);

        Assert.True(SnapshotManager.DeleteAllSnapshots(imgPath));

        Assert.Empty(SnapshotManager.ListSnapshots(imgPath));
        Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
        Assert.True(Directory.Exists(BlobDirectory));
    }

    [Fact]
    public void Prune_DeletesUnreferencedBlob_KeepsBlobStillReferencedByAnotherSnapshot()
    {
        var shared = new byte[] { 1, 1, 1 };
        var unique = new byte[] { 2, 2, 2 };

        var nodeMapA = new FileNodeMap();
        nodeMapA.Add("\\", MakeDir());
        nodeMapA.Add("\\shared.txt", MakeFile(shared));
        nodeMapA.Add("\\unique.txt", MakeFile(unique));
        SnapshotManager.WriteSnapshot(nodeMapA, 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 0);

        var nodeMapB = new FileNodeMap();
        nodeMapB.Add("\\", MakeDir());
        nodeMapB.Add("\\shared.txt", MakeFile(shared));
        SnapshotManager.WriteSnapshot(nodeMapB, 1024, "Label", _mainImagePath,
            new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), 0);

        Assert.Equal(2, BlobCount);

        // Delete only the oldest snapshot (A); B still references "shared".
        SnapshotManager.Prune(_mainImagePath, maxCount: 1, maxTotalBytes: null);

        Assert.Equal(1, BlobCount);

        var remaining = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
        var loaded = SnapshotManager.LoadSnapshot(remaining.Path, out _, out _);
        Assert.True(loaded.TryGet("\\shared.txt", out _));
    }

    [Fact]
    public void Prune_DeletingAllSnapshots_GcsAllBlobs()
    {
        var shared = new byte[] { 7, 7, 7 };
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", shared);
        WriteSnapshotWithFile(new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), "\\b.txt", shared);

        Assert.Equal(1, BlobCount);

        SnapshotManager.Prune(_mainImagePath, maxCount: 0, maxTotalBytes: null);

        Assert.Equal(0, BlobCount);
    }

    [Fact]
    public void Prune_DoesNotTouchMainImageFile()
    {
        File.WriteAllBytes(_mainImagePath, new byte[10]);
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", new byte[10]);

        SnapshotManager.Prune(_mainImagePath, maxCount: 0, maxTotalBytes: null);

        Assert.True(File.Exists(_mainImagePath));
        Assert.Empty(SnapshotManager.ListSnapshots(_mainImagePath));
    }

    [Fact]
    public void Prune_NoLimits_IsNoOp()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [1, 2, 3]);
        WriteSnapshotWithFile(new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), "\\b.txt", [4, 5, 6]);

        SnapshotManager.Prune(_mainImagePath, maxCount: null, maxTotalBytes: null);

        Assert.Equal(2, SnapshotManager.ListSnapshots(_mainImagePath).Count);
    }

    [Fact]
    public void Prune_SizeOnly_DeletesUntilUnderLimit()
    {
        // Distinct content per snapshot (not all-zero) so each gets its own ~101-byte blob
        // (1-byte flag header + 100-byte content) instead of deduplicating into one shared blob.
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", Enumerable.Repeat((byte)1, 100).ToArray());
        WriteSnapshotWithFile(new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), "\\b.txt", Enumerable.Repeat((byte)2, 100).ToArray());
        WriteSnapshotWithFile(new(2026, 1, 3, 0, 0, 0, TimeSpan.Zero), "\\c.txt", Enumerable.Repeat((byte)3, 100).ToArray());

        // Deleting only the single oldest (101 bytes) still leaves 202 > 150, so a second
        // deletion is required to get down to 101 <= 150.
        SnapshotManager.Prune(_mainImagePath, maxCount: null, maxTotalBytes: 150);

        var remaining = SnapshotManager.ListSnapshots(_mainImagePath);
        var single = Assert.Single(remaining);
        Assert.Equal(new(2026, 1, 3, 0, 0, 0, TimeSpan.Zero), single.TimestampUtc);
    }

    [Fact]
    public void Prune_SizeLimit_MeasuresActualBlobBytes_NotSummedLogicalSizes()
    {
        // Every snapshot references the exact same all-zero content, so they all share one
        // ~101-byte blob. The summed logical size (3 * 100 = 300) would exceed maxTotalBytes and
        // trigger pruning, but the real on-disk cost never does, so nothing should be deleted.
        var shared = new byte[100];
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", shared);
        WriteSnapshotWithFile(new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), "\\b.txt", shared);
        WriteSnapshotWithFile(new(2026, 1, 3, 0, 0, 0, TimeSpan.Zero), "\\c.txt", shared);

        Assert.Equal(1, BlobCount);

        SnapshotManager.Prune(_mainImagePath, maxCount: null, maxTotalBytes: 150);

        Assert.Equal(3, SnapshotManager.ListSnapshots(_mainImagePath).Count);
        Assert.Equal(1, BlobCount);
    }

    [Fact]
    public void WriteSnapshot_DifferingContent_CreatesSeparateBlobs()
    {
        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", [1, 2, 3]);
        WriteSnapshotWithFile(new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), "\\b.txt", [4, 5, 6]);

        Assert.Equal(2, BlobCount);
    }

    [Fact]
    public void WriteSnapshot_EmptyFile_RoundTripsWithoutBlob()
    {
        var nodeMap = new FileNodeMap();
        nodeMap.Add("\\", MakeDir());
        nodeMap.Add("\\empty.txt", MakeFile([]));

        SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 1);

        Assert.Equal(0, BlobCount);

        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
        var loaded = SnapshotManager.LoadSnapshot(snapshot.Path, out _, out _);
        Assert.True(loaded.TryGet("\\empty.txt", out var node));
        Assert.Equal(0UL, node!.FileInfo.FileSize);
    }

    [Fact]
    public void WriteSnapshot_Encrypted_RoundTripsAndDedupesAcrossPasswordChange()
    {
        var cek = DiskImageSerializer.GenerateCek();
        var shared = new byte[] { 3, 1, 4, 1, 5 };

        var nodeMapA = new FileNodeMap();
        nodeMapA.Add("\\", MakeDir());
        nodeMapA.Add("\\a.txt", MakeFile(shared));
        SnapshotManager.WriteSnapshot(nodeMapA, 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 1, cek);

        // Same CEK, different point in time (simulating a password change that only re-wraps the
        // CEK without touching it): identical content must still dedupe to the existing blob.
        var nodeMapB = new FileNodeMap();
        nodeMapB.Add("\\", MakeDir());
        nodeMapB.Add("\\b.txt", MakeFile(shared));
        SnapshotManager.WriteSnapshot(nodeMapB, 1024, "Label", _mainImagePath,
            new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), 1, cek);

        Assert.Equal(1, BlobCount);

        var snapshots = SnapshotManager.ListSnapshots(_mainImagePath);
        Assert.Equal(2, snapshots.Count);

        foreach (var snapshot in snapshots)
        {
            var loaded = SnapshotManager.LoadSnapshot(snapshot.Path, out _, out _, cek);
            var hasA = loaded.TryGet("\\a.txt", out var nodeA);
            var hasB = loaded.TryGet("\\b.txt", out var nodeB);
            Assert.True(hasA || hasB);

            var node = hasA ? nodeA : nodeB;
            Assert.Equal(shared, node!.FileData!.ToArray(shared.Length));
        }
    }

    [Fact]
    public void WriteSnapshot_IdenticalContentAcrossTwoSnapshots_SharesOneBlob()
    {
        var content = new byte[] { 9, 9, 9 };

        WriteSnapshotWithFile(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "\\a.txt", content);
        WriteSnapshotWithFile(new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), "\\b.txt", content);

        Assert.Equal(1, BlobCount);
    }

    [Fact]
    public void WriteSnapshot_MultipleNodes_ReportsMonotonicProgressEndingAtOne()
    {
        var nodeMap = new FileNodeMap();
        nodeMap.Add("\\", MakeDir());
        for (var i = 0; i < 5; i++)
        {
            nodeMap.Add($"\\File{i}.txt", MakeFile([(byte)i, 1, 2, 3]));
        }

        var reports = new List<double>();
        SnapshotManager.WriteSnapshot(nodeMap, 1024 * 1024, "Label", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 1,
            progress: new RecordingProgress(reports));

        Assert.NotEmpty(reports);
        Assert.True(reports[0] > 0);
        Assert.Equal(1.0, reports[^1]);
        for (var i = 1; i < reports.Count; i++)
        {
            Assert.True(reports[i] >= reports[i - 1]);
        }
    }

    [Fact]
    public void WriteSnapshot_ThenLoadSnapshot_RoundTripsContentAndMetadata()
    {
        var content = new byte[] { 1, 2, 3, 4, 5 };
        var nodeMap = new FileNodeMap();
        nodeMap.Add("\\", MakeDir());
        nodeMap.Add("\\Sub", MakeDir());
        nodeMap.Add("\\file.txt", MakeFile(content));
        nodeMap.Add("\\empty.txt", MakeFile([]));

        SnapshotManager.WriteSnapshot(nodeMap, 1024 * 1024, "MyLabel", _mainImagePath,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 1);

        var snapshot = Assert.Single(SnapshotManager.ListSnapshots(_mainImagePath));
        var loaded = SnapshotManager.LoadSnapshot(snapshot.Path, out var capacity, out var label);

        Assert.Equal(1024UL * 1024, capacity);
        Assert.Equal("MyLabel", label);
        Assert.Equal(4, loaded.Count);

        Assert.True(loaded.TryGet("\\file.txt", out var fileNode));
        Assert.Equal(content, fileNode!.FileData!.ToArray(content.Length));
        Assert.Equal((ulong)content.Length, fileNode.FileInfo.FileSize);

        Assert.True(loaded.TryGet("\\empty.txt", out var emptyNode));
        Assert.Equal(0UL, emptyNode!.FileInfo.FileSize);

        Assert.True(loaded.TryGet("\\Sub", out var dirNode));
        Assert.True(dirNode!.IsDirectory);
        Assert.Null(dirNode.FileData);
    }

    private static FileNode MakeDir() => new()
    {
        FileInfo = { FileAttributes = (uint)FileAttributes.Directory },
    };

    private static FileNode MakeFile(byte[] content)
    {
        var fileSize = (ulong)content.Length;
        var allocationSize = FileNode.AlignToAllocationUnit(fileSize);

        return new()
        {
            FileInfo =
            {
                FileAttributes = (uint)FileAttributes.Normal,
                FileSize = fileSize,
                AllocationSize = allocationSize,
            },
            FileData = FileContent.FromSpan(content, allocationSize),
        };
    }

    private void WriteSnapshotWithFile(DateTimeOffset timestampUtc, string path, byte[] content,
        int level = 0) =>
        WriteSnapshotFor(_mainImagePath, timestampUtc, path, content, level);

    private static void WriteSnapshotFor(string mainImagePath, DateTimeOffset timestampUtc, string path, byte[] content,
        int level = 0)
    {
        var nodeMap = new FileNodeMap();
        nodeMap.Add("\\", MakeDir());
        nodeMap.Add(path, MakeFile(content));
        SnapshotManager.WriteSnapshot(nodeMap, 1024, "Label", mainImagePath, timestampUtc, level);
    }

    /// <summary>
    /// A link pointed somewhere else is a change, although its name, type and size are not.
    /// </summary>
    [Fact]
    public void DiffAgainstCurrent_LinkTargetChanged_IsAModification()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var image = Path.Combine(directory, "disk.mdr");
            var map = new FileNodeMap();
            map.Add("\\", new() { FileInfo = { FileAttributes = (uint)FileAttributes.Directory } });
            var link = new FileNode
            {
                FileInfo = { FileAttributes = (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint) },
                ReparseData = [3, 0, 0, 0xA0, 4, 0, 0, 0, 1, 2, 3, 4],
            };
            map.Add("\\link", link);
            SnapshotManager.WriteSnapshot(map, 1024 * 1024, "L", image, DateTimeOffset.UtcNow, 0);
            var snapshot = SnapshotManager.ListSnapshots(image)[0].Path;
            Assert.False(SnapshotManager.DiffAgainstCurrent(snapshot, map).HasChanges);

            link.ReparseData = [3, 0, 0, 0xA0, 4, 0, 0, 0, 1, 2, 3, 5];

            Assert.Equal(["\\link"], SnapshotManager.DiffAgainstCurrent(snapshot, map).ModifiedFiles);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// Only the temporary files of this image's snapshots and blobs are removed.
    /// </summary>
    [Fact]
    public void DeleteLeftoverTempFiles_AfterAnInterruptedSnapshot_RemovesOnlyItsFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var blobs = Path.Combine(directory, "disk.snapblobs", "ab");
        Directory.CreateDirectory(blobs);
        try
        {
            string Create(string path)
            {
                File.WriteAllText(path, "x");
                return path;
            }

            var index = Create(Path.Combine(directory, "disk.20260101-000000.mdr.tmp"));
            var blob = Create(Path.Combine(blobs, "abcd.blob.0123.tmp"));
            string[] kept =
            [
                Create(Path.Combine(directory, "disk.mdr.tmp")),
                Create(Path.Combine(directory, "other.20260101-000000.mdr.tmp")),
                Create(Path.Combine(directory, "disk.20260101-000000.mdr")),
                Create(Path.Combine(blobs, "abcd.blob")),
            ];

            SnapshotManager.DeleteLeftoverTempFiles(Path.Combine(directory, "disk.mdr"));

            Assert.False(File.Exists(index));
            Assert.False(File.Exists(blob));
            Assert.All(kept, path => Assert.True(File.Exists(path)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// A leftover that cannot be deleted does not keep the others around.
    /// </summary>
    [Fact]
    public void DeleteLeftoverTempFiles_OneFileInUse_StillRemovesTheOthers()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var held = Path.Combine(directory, "disk.20260101-000000.mdr.tmp");
            var other = Path.Combine(directory, "disk.20260102-000000.mdr.tmp");
            var unrelated = Path.Combine(directory, "disk.notes.mdr.tmp");
            File.WriteAllText(other, "x");
            File.WriteAllText(unrelated, "x");
            using (new FileStream(held, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                SnapshotManager.DeleteLeftoverTempFiles(Path.Combine(directory, "disk.mdr"));
            }

            Assert.True(File.Exists(held));
            Assert.False(File.Exists(other));
            Assert.True(File.Exists(unrelated));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
