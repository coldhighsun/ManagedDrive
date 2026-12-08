namespace ManagedDrive.Tests;

public sealed class DiskImageSerializerIncrementalTests
{
    [Fact]
    public void Save_NoExistingImage_FallsBackToFullSegmentedWrite()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            var map = new FileNodeMap();
            map.Add("\\", MakeDir());
            map.Add("\\File.txt", MakeFile("hello world"u8.ToArray()));

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                1, encryption: null, segmentTargetBytes: 4096);

            var loaded = DiskImageSerializer.Load(path, out _, out _, password: null, out _);
            Assert.Equal(2, loaded.Count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Save_SecondSaveWithNoChanges_ProducesLoadableImageWithSameContent()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            var map = new FileNodeMap();
            map.Add("\\", MakeDir());
            for (var i = 0; i < 10; i++)
            {
                map.Add($"\\File{i}.txt", MakeFile(System.Text.Encoding.UTF8.GetBytes($"content {i}")));
            }

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                1, encryption: null, segmentTargetBytes: 500);
            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                1, encryption: null, segmentTargetBytes: 500);

            var loaded = DiskImageSerializer.Load(path, out _, out _, password: null, out _);
            Assert.Equal(11, loaded.Count);
            for (var i = 0; i < 10; i++)
            {
                Assert.True(loaded.TryGet($"\\File{i}.txt", out var node));
                Assert.Equal(
                    System.Text.Encoding.UTF8.GetBytes($"content {i}"),
                    node!.FileData!.ToArray((long)node.FileInfo.FileSize));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Save_UnchangedNodeAlongsideModifiedNode_BothLoadCorrectlyAfterSecondSave()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            var map = new FileNodeMap();
            map.Add("\\", MakeDir());
            var untouched = MakeFile("untouched content"u8.ToArray());
            map.Add("\\Untouched.txt", untouched);
            var toModify = MakeFile("original"u8.ToArray());
            map.Add("\\Modified.txt", toModify);

            // Small target so each of the two files lands in its own segment.
            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                1, encryption: null, segmentTargetBytes: 1);

            Assert.True(untouched.SavedSegmentIndex >= 0);
            var untouchedSavedContentVersionAfterFirstSave = untouched.SavedContentVersion;

            // Mutate only one file, then save again.
            toModify.FileData = FileContent.FromSpan("changed"u8.ToArray(), 512);
            toModify.FileInfo.FileSize = 7;
            toModify.ContentVersion++;

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                1, encryption: null, segmentTargetBytes: 1);

            // The untouched node was never itself written to again, so its recorded "last saved
            // content version" baseline is unchanged by the modified node's rewrite.
            Assert.Equal(untouchedSavedContentVersionAfterFirstSave, untouched.SavedContentVersion);
            Assert.Equal(untouched.ContentVersion, untouched.SavedContentVersion);

            var loaded = DiskImageSerializer.Load(path, out _, out _, password: null, out _);
            Assert.True(loaded.TryGet("\\Untouched.txt", out var loadedUntouched));
            Assert.Equal(
                "untouched content"u8.ToArray(),
                loadedUntouched!.FileData!.ToArray((long)loadedUntouched.FileInfo.FileSize));

            Assert.True(loaded.TryGet("\\Modified.txt", out var loadedModified));
            Assert.Equal(
                "changed"u8.ToArray(),
                loadedModified!.FileData!.ToArray((long)loadedModified.FileInfo.FileSize));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Save_AfterRemovingNode_LoadedImageDoesNotContainIt()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            var map = new FileNodeMap();
            map.Add("\\", MakeDir());
            map.Add("\\A.txt", MakeFile("a"u8.ToArray()));
            map.Add("\\B.txt", MakeFile("b"u8.ToArray()));

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                0, encryption: null, segmentTargetBytes: 100_000);

            map.Remove("\\A.txt");

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                0, encryption: null, segmentTargetBytes: 100_000);

            var loaded = DiskImageSerializer.Load(path, out _, out _, password: null, out _);
            Assert.False(loaded.TryGet("\\A.txt", out _));
            Assert.True(loaded.TryGet("\\B.txt", out _));
            Assert.Equal(2, loaded.Count); // root + B.txt
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Save_AfterAddingNode_LoadedImageContainsNewNode()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            var map = new FileNodeMap();
            map.Add("\\", MakeDir());
            map.Add("\\A.txt", MakeFile("a"u8.ToArray()));

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                1, encryption: null, segmentTargetBytes: 100_000);

            map.Add("\\B.txt", MakeFile("b"u8.ToArray()));

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                1, encryption: null, segmentTargetBytes: 100_000);

            var loaded = DiskImageSerializer.Load(path, out _, out _, password: null, out _);
            Assert.True(loaded.TryGet("\\A.txt", out _));
            Assert.True(loaded.TryGet("\\B.txt", out _));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Save_MismatchedCompressionLevel_FallsBackToFullRewriteAndStillLoads()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            var map = new FileNodeMap();
            map.Add("\\", MakeDir());
            map.Add("\\File.txt", MakeFile("hello world"u8.ToArray()));

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                1, encryption: null, segmentTargetBytes: 4096);

            // Different level than the on-disk image: TryOpenOldSegmentIndex must reject reuse.
            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                19, encryption: null, segmentTargetBytes: 4096);

            var loaded = DiskImageSerializer.Load(path, out _, out _, password: null, out _);
            Assert.True(loaded.TryGet("\\File.txt", out var node));
            Assert.Equal("hello world"u8.ToArray(), node!.FileData!.ToArray((long)node.FileInfo.FileSize));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Save_EncryptedIncrementalRoundTrip_LoadsWithCorrectPassword()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            var map = new FileNodeMap();
            map.Add("\\", MakeDir());
            var untouched = MakeFile("untouched"u8.ToArray());
            map.Add("\\Untouched.txt", untouched);
            var toModify = MakeFile("original"u8.ToArray());
            map.Add("\\Modified.txt", toModify);

            var cek = DiskImageSerializer.GenerateCek();
            var encryption = new ImageEncryptionInfo("s3cret", cek);

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                1, encryption, segmentTargetBytes: 1);

            toModify.FileData = FileContent.FromSpan("changed"u8.ToArray(), 512);
            toModify.FileInfo.FileSize = 7;
            toModify.ContentVersion++;

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                1, encryption, segmentTargetBytes: 1);

            var loaded = DiskImageSerializer.Load(path, out _, out _, "s3cret", out var cek2);
            Assert.NotNull(cek2);
            Assert.True(loaded.TryGet("\\Untouched.txt", out var loadedUntouched));
            Assert.Equal(
                "untouched"u8.ToArray(),
                loadedUntouched!.FileData!.ToArray((long)loadedUntouched.FileInfo.FileSize));
            Assert.True(loaded.TryGet("\\Modified.txt", out var loadedModified));
            Assert.Equal(
                "changed"u8.ToArray(),
                loadedModified!.FileData!.ToArray((long)loadedModified.FileInfo.FileSize));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Directories and empty files have no allocation size, but must still count toward a
    /// segment's size, or a disk full of them becomes one unbounded segment.
    /// </summary>
    [Fact]
    public void Save_ManyEmptyNodes_AreSplitAcrossSegments()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            var map = new FileNodeMap();
            map.Add("\\", MakeDir());
            for (var i = 0; i < 100; i++)
            {
                map.Add($"\\Empty{i}.txt", MakeFile([]));
            }

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                0, encryption: null, segmentTargetBytes: 4096);

            var segmentCount = map.GetAllNodes().Max(kvp => kvp.Value.SavedSegmentIndex) + 1;
            Assert.True(segmentCount > 1, $"Expected several segments but got {segmentCount}.");

            var loaded = DiskImageSerializer.Load(path, out _, out _, password: null, out _);
            Assert.Equal(101, loaded.Count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// An incremental save that reuses a segment streams its bytes from the old image: the reused
    /// segment's content must survive when another segment is rewritten, including when encrypted.
    /// </summary>
    [Fact]
    public void Save_ReusedSegmentStreamedFromOldImage_LoadsAfterRewriteOfSibling()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            var map = new FileNodeMap();
            map.Add("\\", MakeDir());
            var big = MakeFile(new byte[300_000]);
            map.Add("\\Big.bin", big);
            var small = MakeFile("x"u8.ToArray());
            map.Add("\\Small.txt", small);

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                0, encryption: null, segmentTargetBytes: 1);

            small.FileData = FileContent.FromSpan("yy"u8.ToArray(), 512);
            small.FileInfo.FileSize = 2;
            small.ContentVersion++;

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                0, encryption: null, segmentTargetBytes: 1);

            Assert.False(File.Exists(path + ".tmp"));
            var loaded = DiskImageSerializer.Load(path, out _, out _, password: null, out _);
            Assert.True(loaded.TryGet("\\Big.bin", out var loadedBig));
            Assert.Equal(300_000UL, loadedBig!.FileInfo.FileSize);
            Assert.True(loaded.TryGet("\\Small.txt", out var loadedSmall));
            Assert.Equal("yy"u8.ToArray(), loadedSmall!.FileData!.ToArray((long)loadedSmall.FileInfo.FileSize));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Save_ThirdSaveReusesSegmentsWrittenByIncrementalSecondSave()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            var map = new FileNodeMap();
            map.Add("\\", MakeDir());
            var a = MakeFile("a"u8.ToArray());
            map.Add("\\A.txt", a);
            var b = MakeFile("b"u8.ToArray());
            map.Add("\\B.txt", b);

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                0, encryption: null, segmentTargetBytes: 1);

            b.FileData = FileContent.FromSpan("bb"u8.ToArray(), 512);
            b.FileInfo.FileSize = 2;
            b.ContentVersion++;

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                0, encryption: null, segmentTargetBytes: 1);

            var aSegmentAfterSecondSave = a.SavedSegmentIndex;

            // Third save: nothing changed since the second save, so everything (including the
            // segment B was rewritten into during the second save) should now be reusable.
            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                0, encryption: null, segmentTargetBytes: 1);

            Assert.Equal(aSegmentAfterSecondSave, a.SavedSegmentIndex);

            var loaded = DiskImageSerializer.Load(path, out _, out _, password: null, out _);
            Assert.True(loaded.TryGet("\\A.txt", out var loadedA));
            Assert.Equal("a"u8.ToArray(), loadedA!.FileData!.ToArray((long)loadedA.FileInfo.FileSize));
            Assert.True(loaded.TryGet("\\B.txt", out var loadedB));
            Assert.Equal("bb"u8.ToArray(), loadedB!.FileData!.ToArray((long)loadedB.FileInfo.FileSize));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public void Load_ManySegments_DecodedInParallel_RoundTripsInOrder(int level, bool encrypted)
    {
        // Far more segments than processors, so the load keeps a full window of segments in
        // flight and has to reassemble them in file order.
        var contents = Enumerable.Range(0, 200)
            .Select(i => System.Text.Encoding.UTF8.GetBytes($"content of file {i} " + new string((char)('a' + i % 26), i)))
            .ToArray();

        AssertSegmentedRoundTrip(contents, level, encrypted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Load_LargeSegmentsBetweenSmallOnes_RoundTripsInOrder(bool encrypted)
    {
        // With a 4 KB Zstd chunk, the random (incompressible) 20 KB files make segments whose
        // payload spans several chunks, which the load decodes on its own with full parallelism
        // after draining the small segments queued before it.
        ParallelZstd.TestChunkSizeOverride = 4096;
        try
        {
            var random = new Random(42);
            var contents = Enumerable.Range(0, 40)
                .Select(i =>
                {
                    if (i % 5 != 0)
                    {
                        return System.Text.Encoding.UTF8.GetBytes($"small file {i}");
                    }

                    var bytes = new byte[20_000 + i];
                    random.NextBytes(bytes);
                    return bytes;
                })
                .ToArray();

            AssertSegmentedRoundTrip(contents, 1, encrypted);
        }
        finally
        {
            ParallelZstd.TestChunkSizeOverride = null;
        }
    }

    /// <summary>
    /// Saves one file per segment, loads the image, and checks every file's content plus that the
    /// loaded nodes were stamped with their segments in order: an incremental save straight after
    /// the load must find every segment clean and reproduce the image byte for byte.
    /// </summary>
    private static void AssertSegmentedRoundTrip(byte[][] contents, int level, bool encrypted)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            var map = new FileNodeMap();
            map.Add("\\", MakeDir());
            for (var i = 0; i < contents.Length; i++)
            {
                map.Add($"\\File{i:D4}.bin", MakeFile(contents[i]));
            }

            const string password = "s3cret";
            var encryption = encrypted ? new ImageEncryptionInfo(password, DiskImageSerializer.GenerateCek()) : (ImageEncryptionInfo?)null;

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 16 * 1024 * 1024, "Label", path,
                level, encryption, segmentTargetBytes: 1);
            var saved = File.ReadAllBytes(path);

            var loaded = DiskImageSerializer.Load(path, out _, out _, encrypted ? password : null, out var cek);

            Assert.Equal(contents.Length + 1, loaded.Count);
            for (var i = 0; i < contents.Length; i++)
            {
                Assert.True(loaded.TryGet($"\\File{i:D4}.bin", out var node));
                Assert.Equal(contents[i], node!.FileData!.ToArray((long)node.FileInfo.FileSize));
            }

            var segmentIndices = loaded.GetAllNodes().Select(kvp => kvp.Value.SavedSegmentIndex).ToArray();
            Assert.Equal(segmentIndices.Order(), segmentIndices);
            Assert.True(segmentIndices[^1] >= contents.Length - 1);

            var reloadEncryption = encrypted ? new ImageEncryptionInfo(password, cek!) : (ImageEncryptionInfo?)null;
            DiskImageSerializer.SaveSegmentedIncrementalForTest(loaded, 16 * 1024 * 1024, "Label", path,
                level, reloadEncryption, segmentTargetBytes: 1);
            var resaved = File.ReadAllBytes(path);

            // Every save re-wraps the CEK under a fresh salt and nonce, so for an encrypted image
            // compare from the segment index onward: magic(4) version(4) level(1) encrypted(1)
            // layout(1) capacity(8) label(1 + 5), then salt(16) iterations(4) nonce(12) tag(16)
            // wrapped CEK(32).
            var skip = encrypted ? 25 + 80 : 0;
            Assert.Equal(saved.Length, resaved.Length);
            Assert.Equal(saved.AsSpan(skip).ToArray(), resaved.AsSpan(skip).ToArray());
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A node renamed while an incremental save is in flight is written under the path the save
    /// snapshotted, and must still count as changed afterwards, so the next save writes it under
    /// its new path instead of reusing the stale segment forever.
    /// </summary>
    [Fact]
    public void Save_NodeRenamedDuringSave_NextSaveWritesNewPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            var map = new FileNodeMap();
            map.Add("\\", MakeDir());
            map.Add("\\A.txt", MakeFile("a"u8.ToArray()));
            var b = MakeFile("b"u8.ToArray());
            map.Add("\\B.txt", b);

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                0, encryption: null, segmentTargetBytes: 1);

            // B is dirty, so the second save rewrites it; the rename lands after the save took its
            // snapshot (still holding B under its old path) but before it rewrites B.
            b.ContentVersion++;
            var renamed = false;
            var renameDuringSave = new DelegateProgress(_ =>
            {
                if (!renamed)
                {
                    renamed = true;
                    map.Rename("\\B.txt", "\\C.txt", b, replaceIfExists: false);
                }
            });
            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                0, encryption: null, segmentTargetBytes: 1, renameDuringSave);

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                0, encryption: null, segmentTargetBytes: 1);

            Assert.True(renamed);
            var loaded = DiskImageSerializer.Load(path, out _, out _, password: null, out _);
            Assert.False(loaded.TryGet("\\B.txt", out _));
            Assert.True(loaded.TryGet("\\C.txt", out var loadedC));
            Assert.Equal("b"u8.ToArray(), loadedC!.FileData!.ToArray((long)loadedC.FileInfo.FileSize));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Save_ExistingImageTruncated_FallsBackToFullRewriteAndStillLoads()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            var map = new FileNodeMap();
            map.Add("\\", MakeDir());
            for (var i = 0; i < 4; i++)
            {
                map.Add($"\\File{i}.txt", MakeFile(System.Text.Encoding.UTF8.GetBytes($"content {i}")));
            }

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                1, encryption: null, segmentTargetBytes: 1);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write))
            {
                stream.SetLength(stream.Length - 10);
            }

            // Every node is still clean, so without the size check this would try to copy every
            // old segment verbatim and hit EOF in the last one — on this save and every one after.
            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                1, encryption: null, segmentTargetBytes: 1);

            var loaded = DiskImageSerializer.Load(path, out _, out _, password: null, out _);
            Assert.Equal(5, loaded.Count);
            Assert.True(loaded.TryGet("\\File3.txt", out var node));
            Assert.Equal("content 3"u8.ToArray(), node!.FileData!.ToArray((long)node.FileInfo.FileSize));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// An existing image whose segment count the file can't hold is rewritten in full instead of
    /// having an index array sized from the bogus count.
    /// </summary>
    [Fact]
    public void Save_ExistingImageWithOversizedSegmentCount_FallsBackToFullRewriteAndStillLoads()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            var map = new FileNodeMap();
            map.Add("\\", MakeDir());
            map.Add("\\A.txt", MakeFile("a"u8.ToArray()));
            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                0, encryption: null, segmentTargetBytes: 1);

            // Magic, version, level, encryption flag, layout byte, capacity, then "Label" with its length byte.
            const int segmentCountOffset = 4 + sizeof(int) + 1 + 1 + 1 + sizeof(ulong) + 1 + 5;
            var bytes = File.ReadAllBytes(path);
            Assert.True(BitConverter.ToInt32(bytes, segmentCountOffset) > 0);
            BitConverter.TryWriteBytes(bytes.AsSpan(segmentCountOffset), int.MaxValue);
            File.WriteAllBytes(path, bytes);

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                0, encryption: null, segmentTargetBytes: 1);

            var loaded = DiskImageSerializer.Load(path, out _, out _, password: null, out _);
            Assert.True(loaded.TryGet("\\A.txt", out var node));
            Assert.Equal("a"u8.ToArray(), node!.FileData!.ToArray((long)node.FileInfo.FileSize));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Another image at the same path, matching in every setting, is never mixed into the save.
    /// </summary>
    /// <param name="encrypted">Whether both images are encrypted, each under its own key.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Save_ImageReplacedByAnotherOne_RewritesInFull(bool encrypted)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            ImageEncryptionInfo? NewKey() => encrypted ? new("s3cret", DiskImageSerializer.GenerateCek()) : null;
            FileNodeMap NewMap(string content)
            {
                var result = new FileNodeMap();
                result.Add("\\", MakeDir());
                result.Add("\\A.txt", MakeFile(System.Text.Encoding.UTF8.GetBytes(content)));
                return result;
            }

            var map = NewMap("mine");
            var key = NewKey();
            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                1, key, segmentTargetBytes: 1);
            DiskImageSerializer.SaveSegmentedForTest(NewMap("else"), 1024 * 1024, "Label", path, 1, NewKey(), 1);

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                1, key, segmentTargetBytes: 1);

            var loaded = DiskImageSerializer.Load(path, out _, out _, encrypted ? "s3cret" : null, out _);
            Assert.True(loaded.TryGet("\\A.txt", out var node));
            Assert.Equal("mine"u8.ToArray(), node!.FileData!.ToArray((long)node.FileInfo.FileSize));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A save cancelled while segments are being written leaves the old image and no temporary file.
    /// </summary>
    [Fact]
    public void Save_CancelledWhileWriting_KeepsTheOldImageAndRemovesTheTempFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            var map = new FileNodeMap();
            map.Add("\\", MakeDir());
            var files = Enumerable.Range(0, 100).Select(i => MakeFile([(byte)i])).ToList();
            for (var i = 0; i < files.Count; i++)
            {
                map.Add($"\\File{i:D3}.bin", files[i]);
            }

            DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                1, encryption: null, segmentTargetBytes: 1);
            var before = File.ReadAllBytes(path);
            files.ForEach(file => file.ContentVersion++);

            Assert.Throws<OperationCanceledException>(() =>
                DiskImageSerializer.SaveSegmentedIncrementalForTest(map, 1024 * 1024, "Label", path,
                    1, encryption: null, segmentTargetBytes: 1,
                    new DelegateProgress(_ => throw new OperationCanceledException())));

            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A cancellation arriving with the report that follows the replacement is too late to count.
    /// </summary>
    [Fact]
    public void Save_CancelledByTheReportAfterReplacing_Succeeds()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mdr");
        try
        {
            // An empty map has no segments, so the only report is the one after the replacement.
            DiskImageSerializer.SaveSegmentedIncrementalForTest(new FileNodeMap(), 1024 * 1024, "Label", path,
                1, encryption: null, segmentTargetBytes: 1,
                new DelegateProgress(_ => throw new OperationCanceledException()));

            Assert.True(File.Exists(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Segments in flight are bounded by count and by size, and one oversized segment still runs.
    /// </summary>
    /// <param name="inFlight">Segments in flight.</param>
    /// <param name="inFlightMegabytes">Their content size.</param>
    /// <param name="nextMegabytes">The next segment's content size.</param>
    /// <param name="expected">Whether the next segment must wait.</param>
    [Theory]
    [InlineData(0, 0, 1024, false)]
    [InlineData(1, 4, 4, false)]
    [InlineData(4, 16, 4, true)]
    [InlineData(1, 200, 100, true)]
    [InlineData(1, 1024, 4, true)]
    public void MustDrainBeforeNextSegment_CountOrSizeLimit_IsRespected(
        int inFlight, int inFlightMegabytes, int nextMegabytes, bool expected)
    {
        const long Megabyte = 1024 * 1024;

        var result = DiskImageSerializer.MustDrainBeforeNextSegment(
            inFlight, window: 4, inFlightMegabytes * Megabyte, nextMegabytes * Megabyte);

        Assert.Equal(expected, result);
    }

    /// <summary>
    /// Progress sink that runs a callback synchronously on the reporting thread, unlike
    /// <see cref="Progress{T}"/>, so a test can act at an exact point in a save.
    /// </summary>
    /// <param name="onReport">Called with each reported value.</param>
    private sealed class DelegateProgress(Action<double> onReport) : IProgress<double>
    {
        /// <inheritdoc/>
        public void Report(double value) => onReport(value);
    }

    private static FileNode MakeDir() => new()
    {
        FileInfo = { FileAttributes = (uint)FileAttributes.Directory },
    };

    private static FileNode MakeFile(byte[] content)
    {
        var aligned = FileNode.AlignToAllocationUnit((ulong)content.Length);

        return new()
        {
            FileInfo =
            {
                FileAttributes = (uint)FileAttributes.Normal,
                FileSize = (ulong)content.Length,
                AllocationSize = aligned,
            },
            FileData = FileContent.FromSpan(content, aligned),
        };
    }
}
