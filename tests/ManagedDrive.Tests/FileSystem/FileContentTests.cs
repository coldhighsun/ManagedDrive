using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace ManagedDrive.Tests;

public class FileContentTests
{
    [Fact]
    public void FromSpan_ThenToArray_RoundTripsLeadingBytes()
    {
        var content = FileContent.FromSpan([1, 2, 3, 4, 5], 512);

        Assert.Equal(512, content.Length);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, content.ToArray(5));
    }

    [Fact]
    public void FromSpan_ZeroesBytesBeyondData()
    {
        var content = FileContent.FromSpan([9, 9, 9], 512);

        var tail = content.ToArray(512);
        Assert.Equal(9, tail[0]);
        Assert.All(tail[3..], b => Assert.Equal(0, b));
    }

    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    [InlineData(32768)]
    [InlineData(FileContent.ChunkSize + 512)]
    public void CreateZeroed_DoesNotMaterializeAnyChunks(int alignedLength)
    {
        var content = FileContent.CreateZeroed((ulong)alignedLength);

        // Nothing has been written yet, so every chunk must stay sparse (null) until touched.
        Assert.Equal(0, content.BackingByteCount);
    }

    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    [InlineData(32768)]
    public void WriteFrom_SmallFile_MaterializesOnlyRightSizedTailChunk(int alignedLength)
    {
        var content = FileContent.CreateZeroed((ulong)alignedLength);

        WriteBytes(content, 0, [1, 2, 3]);

        // Writing into the terminal chunk must not pay a whole 64 KiB chunk: it's right-sized.
        Assert.Equal(alignedLength, content.BackingByteCount);
    }

    [Fact]
    public void WriteFrom_MultiChunkFile_MaterializesOnlyTouchedChunk()
    {
        var content = FileContent.CreateZeroed(FileContent.ChunkSize * 4);

        WriteBytes(content, 0, [1, 2, 3]);

        // Only the first (touched) chunk materializes; the other three stay sparse.
        Assert.Equal(FileContent.ChunkSize, content.BackingByteCount);
    }

    [Fact]
    public void GrowAcrossChunkBoundary_PromotesWrittenTailToFullChunk_NewTailStaysSparse()
    {
        var content = FileContent.CreateZeroed(4096);
        WriteBytes(content, 0, [1, 2, 3]);
        Assert.Equal(4096, content.BackingByteCount);

        content.Resize(FileContent.ChunkSize + 512);

        // The written 4 KiB tail is promoted to a full chunk; the newly exposed 512-byte tail was
        // never written, so it stays sparse instead of materializing a second small array.
        Assert.Equal(FileContent.ChunkSize, content.BackingByteCount);
    }

    [Fact]
    public void GrowMaterializedTailPastFirstChunk_JumpsStraightToFullChunk()
    {
        var content = FileContent.CreateZeroed(FileContent.ChunkSize + 512);
        WriteBytes(content, FileContent.ChunkSize, [1, 2, 3]);

        // A fresh tail chunk is still right-sized to its first write.
        Assert.Equal(512, content.BackingByteCount);

        content.Resize(FileContent.ChunkSize + 1024);

        // Growing it again means the file is being appended to: go straight to a full chunk
        // instead of doubling (512 -> 1024 -> ... -> 64 KiB) and copying at every step.
        Assert.Equal(FileContent.ChunkSize, content.BackingByteCount);
        Assert.Equal(new byte[] { 1, 2, 3 }, ReadBytes(content, FileContent.ChunkSize, 3));
    }

    [Fact]
    public void GrowMaterializedFirstChunk_StillDoublesCapacity()
    {
        var content = FileContent.CreateZeroed(512);
        WriteBytes(content, 0, [1, 2, 3]);

        content.Resize(1024);

        // A small single-chunk file keeps power-of-two growth so it doesn't pay a whole 64 KiB.
        Assert.Equal(1024, content.BackingByteCount);
    }

    [Fact]
    public void ReadTo_SparseRegion_ReturnsZeroWithoutMaterializing()
    {
        var content = FileContent.CreateZeroed(FileContent.ChunkSize * 2);

        var bytes = ReadBytes(content, 0, FileContent.ChunkSize * 2);

        Assert.All(bytes, b => Assert.Equal(0, b));
        Assert.Equal(0, content.BackingByteCount);
    }

    [Fact]
    public void Clone_PreservesSparsenessOfUnwrittenChunks()
    {
        var original = FileContent.CreateZeroed(FileContent.ChunkSize * 2);
        WriteBytes(original, 0, [1, 2, 3]);

        var clone = original.Clone();

        // Only the chunk the source actually wrote to should materialize in the clone.
        Assert.Equal(FileContent.ChunkSize, clone.BackingByteCount);
        Assert.Equal(new byte[] { 1, 2, 3 }, ReadBytes(clone, 0, 3));
    }

    [Fact]
    public void WriteFrom_ReadTo_RoundTripsAcrossChunkBoundary()
    {
        var length = FileContent.ChunkSize * 3;
        var content = FileContent.CreateZeroed((ulong)length);

        // A pattern straddling the first chunk boundary.
        var pattern = new byte[400];
        for (var i = 0; i < pattern.Length; i++)
        {
            pattern[i] = (byte)(i % 251 + 1);
        }

        var offset = FileContent.ChunkSize - 150; // spans chunk 0 -> chunk 1
        WriteBytes(content, offset, pattern);

        Assert.Equal(pattern, ReadBytes(content, offset, pattern.Length));
    }

    [Fact]
    public void WriteFrom_ReadTo_RoundTripsSpanningManyChunks()
    {
        var length = FileContent.ChunkSize * 4;
        var content = FileContent.CreateZeroed((ulong)length);

        var pattern = new byte[FileContent.ChunkSize * 2 + 77];
        RandomNumberGenerator.Fill(pattern);

        WriteBytes(content, 100, pattern);

        Assert.Equal(pattern, ReadBytes(content, 100, pattern.Length));
    }

    [Fact]
    public void Resize_Grow_ExposesZeros()
    {
        var content = FileContent.FromSpan([1, 2, 3], 512);

        content.Resize(4096);

        Assert.Equal(4096, content.Length);
        Assert.All(ReadBytes(content, 512, 4096 - 512), b => Assert.Equal(0, b));
    }

    [Fact]
    public void Resize_ShrinkThenGrow_DoesNotLeakStaleData()
    {
        // Fill the first two chunks with non-zero data, shrink into chunk 0, then grow back and
        // confirm the re-exposed region reads as zero rather than the old data.
        var content = FileContent.CreateZeroed(FileContent.ChunkSize * 2);
        var filler = new byte[FileContent.ChunkSize * 2];
        Array.Fill(filler, (byte)0xAB);
        WriteBytes(content, 0, filler);

        content.Resize(1024);
        content.Resize(FileContent.ChunkSize * 2);

        // Bytes past the retained 1024 must be zero, not 0xAB.
        var exposed = ReadBytes(content, 1024, FileContent.ChunkSize);
        Assert.All(exposed, b => Assert.Equal(0, b));
    }

    [Fact]
    public void Clone_ProducesIndependentContent()
    {
        var original = FileContent.FromSpan([1, 2, 3], 512);
        var clone = original.Clone();

        WriteBytes(original, 0, [9, 9, 9]);

        Assert.Equal(new byte[] { 1, 2, 3 }, clone.ToArray(3));
    }

    [Fact]
    public void CopyTo_WritesLeadingBytes()
    {
        var content = FileContent.FromSpan([1, 2, 3, 4], 512);
        using var ms = new MemoryStream();

        content.CopyTo(ms, 4);

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, ms.ToArray());
    }

    [Fact]
    public void HashInto_MatchesSha256OfLeadingBytes()
    {
        var data = new byte[FileContent.ChunkSize + 500];
        RandomNumberGenerator.Fill(data);
        var content = FileContent.FromSpan(data, FileNode.AlignToAllocationUnit((ulong)data.Length));

        using var incremental = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        content.HashInto(incremental, data.Length);

        Assert.Equal(SHA256.HashData(data), incremental.GetHashAndReset());
    }

    [Fact]
    public void FillFromStream_ShortStream_LeavesRemainderZero()
    {
        var content = FileContent.CreateZeroed(512);
        using var source = new MemoryStream([1, 2, 3]);

        content.FillFromStream(source, 10);

        var bytes = content.ToArray(10);
        Assert.Equal(new byte[] { 1, 2, 3, 0, 0, 0, 0, 0, 0, 0 }, bytes);
    }

    [Fact]
    public void AsReadOnlyStream_ReadsLeadingBytesAcrossChunks()
    {
        var data = new byte[FileContent.ChunkSize + 123];
        RandomNumberGenerator.Fill(data);
        var content = FileContent.FromSpan(data, FileNode.AlignToAllocationUnit((ulong)data.Length));

        using var stream = content.AsReadOnlyStream(data.Length);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);

        Assert.Equal(data, copy.ToArray());
    }

    // The members below are handed a byte count computed from the node's FileSize before they
    // take the content lock, so a concurrent truncation can leave the count past Length. They
    // must still produce exactly that many bytes (zero-padded) rather than throw, or a save
    // racing a truncate fails outright and the image's length prefix no longer matches its data.

    [Fact]
    public void CopyTo_CountBeyondShrunkLength_PadsWithZeros()
    {
        var content = FileContent.FromSpan(Filled(FileContent.ChunkSize * 2, 7), FileContent.ChunkSize * 2);
        content.Resize(512);
        using var ms = new MemoryStream();

        content.CopyTo(ms, FileContent.ChunkSize * 2);

        var expected = new byte[FileContent.ChunkSize * 2];
        Array.Fill(expected, (byte)7, 0, 512);
        Assert.Equal(expected, ms.ToArray());
    }

    [Fact]
    public void HashInto_CountBeyondShrunkLength_HashesZeroPaddedBytes()
    {
        var content = FileContent.FromSpan(Filled(FileContent.ChunkSize * 2, 7), FileContent.ChunkSize * 2);
        content.Resize(512);

        using var incremental = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        content.HashInto(incremental, FileContent.ChunkSize * 2);

        var expected = new byte[FileContent.ChunkSize * 2];
        Array.Fill(expected, (byte)7, 0, 512);
        Assert.Equal(SHA256.HashData(expected), incremental.GetHashAndReset());
    }

    [Fact]
    public void AsReadOnlyStream_ContentShrunkMidRead_PadsWithZeros()
    {
        var content = FileContent.FromSpan(Filled(FileContent.ChunkSize * 2, 7), FileContent.ChunkSize * 2);
        using var stream = content.AsReadOnlyStream(FileContent.ChunkSize * 2);
        var buffer = new byte[FileContent.ChunkSize * 2];

        var first = stream.Read(buffer, 0, 1024);
        content.Resize(512);
        var rest = 0;
        int read;
        while ((read = stream.Read(buffer, first + rest, buffer.Length - first - rest)) > 0)
        {
            rest += read;
        }

        var expected = new byte[FileContent.ChunkSize * 2];
        Array.Fill(expected, (byte)7, 0, 1024);
        Assert.Equal(expected.Length, first + rest);
        Assert.Equal(expected, buffer);
    }

    [Fact]
    public void ToArray_CountBeyondShrunkLength_PadsWithZeros()
    {
        var content = FileContent.FromSpan(Filled(FileContent.ChunkSize * 2, 7), FileContent.ChunkSize * 2);
        content.Resize(512);

        var bytes = content.ToArray(FileContent.ChunkSize * 2);

        var expected = new byte[FileContent.ChunkSize * 2];
        Array.Fill(expected, (byte)7, 0, 512);
        Assert.Equal(expected, bytes);
    }

    [Fact]
    public void WriteCost_MatchesBytesTheWriteMaterializes()
    {
        var content = FileContent.CreateZeroed(FileContent.ChunkSize * 3 + 1024);
        var data = new byte[FileContent.ChunkSize + 100];

        var cost = content.WriteCost(FileContent.ChunkSize - 50, (uint)data.Length);
        WriteBytes(content, FileContent.ChunkSize - 50, data);

        Assert.Equal(content.BackingByteCount, cost);
        Assert.Equal(0, content.WriteCost(FileContent.ChunkSize - 50, (uint)data.Length));
    }

    [Fact]
    public void WriteCost_TerminalChunk_UsesRightSizedCapacity()
    {
        var content = FileContent.CreateZeroed(FileContent.ChunkSize + 1024);

        var cost = content.WriteCost(FileContent.ChunkSize, 10);
        WriteBytes(content, FileContent.ChunkSize, new byte[10]);

        Assert.Equal(1024, cost);
        Assert.Equal(1024, content.BackingByteCount);
    }

    [Fact]
    public void ResizeCost_SparseContent_IsZero()
    {
        var content = FileContent.CreateZeroed(512);

        Assert.Equal(0, content.ResizeCost(64UL * 1024 * 1024));
    }

    [Fact]
    public void ResizeCost_GrowingWrittenTerminalChunk_MatchesNewCapacity()
    {
        var content = FileContent.FromSpan(new byte[100], 512);

        var cost = content.ResizeCost(4096);
        content.Resize(4096);

        Assert.Equal(4096, cost);
        Assert.Equal(4096, content.BackingByteCount);
    }

    [Fact]
    public void ResizeCost_PromotingWrittenTerminalChunk_CountsFullChunk()
    {
        var content = FileContent.FromSpan(new byte[100], 512);

        Assert.Equal(FileContent.ChunkSize, content.ResizeCost(FileContent.ChunkSize * 2));
        Assert.Equal(0, content.ResizeCost(256));
    }

    [Fact]
    public void CloneCost_MatchesBytesTheCloneMaterializes()
    {
        var content = FileContent.CreateZeroed(FileContent.ChunkSize * 3 + 1024);
        WriteBytes(content, 10, new byte[10]);                             // chunk 0 (full)
        WriteBytes(content, FileContent.ChunkSize * 3 + 5, new byte[10]); // terminal (right-sized)

        var cost = content.CloneCost();
        var clone = content.Clone();

        Assert.Equal(clone.BackingByteCount, cost);
        Assert.Equal(FileContent.ChunkSize + 1024, cost);
    }

    [Fact]
    public void FillFromStream_BelowLowMemoryReserve_ThrowsBeforeAllocating()
    {
        var content = FileContent.CreateZeroed(FileContent.ChunkSize * 4);
        using var source = new MemoryStream(new byte[FileContent.ChunkSize * 4]);

        Assert.Throws<InsufficientMemoryException>(() =>
            content.FillFromStream(source, FileContent.ChunkSize * 4, new MemoryHeadroomBudget(() => 0)));

        Assert.Equal(0, content.BackingByteCount);
        Assert.Equal(0, source.Position);
    }

    [Fact]
    public void FillFromStream_ChargesBudgetForTheChunksItMaterializes()
    {
        const ulong reserve = MemoryHeadroomBudget.ReserveBytes;
        var available = reserve + FileContent.ChunkSize + 1024;
        var budget = new MemoryHeadroomBudget(() => available, refreshMs: int.MaxValue);
        var content = FileContent.CreateZeroed(FileContent.ChunkSize + 1024);
        using var source = new MemoryStream(new byte[FileContent.ChunkSize + 1024]);

        content.FillFromStream(source, FileContent.ChunkSize + 1024, budget);

        // The fill used up exactly the cached headroom, so any further charge is refused.
        available = 0;
        Assert.Equal(FileContent.ChunkSize + 1024, content.BackingByteCount);
        Assert.True(budget.WouldExceed(1));
    }

    private static byte[] Filled(int length, byte value)
    {
        var data = new byte[length];
        Array.Fill(data, value);
        return data;
    }

    [Fact]
    public void DiscardRange_WithinOneChunk_ZeroesOnlyTheRange()
    {
        var content = FileContent.FromSpan(Enumerable.Repeat((byte)0xAA, 1024).ToArray(), 1024);

        content.DiscardRange(10, 100);

        var bytes = content.ToArray(1024);
        Assert.All(bytes[..10], b => Assert.Equal(0xAA, b));
        Assert.All(bytes[10..110], b => Assert.Equal(0, b));
        Assert.All(bytes[110..], b => Assert.Equal(0xAA, b));
        Assert.Equal(1024, content.Length);
    }

    [Fact]
    public void DiscardRange_CoveringWholeChunks_ReturnsThemToSparse()
    {
        const int length = FileContent.ChunkSize * 3;
        var content = FileContent.FromSpan(Enumerable.Repeat((byte)0xAA, length).ToArray(), length);

        content.DiscardRange(100, length);

        // Chunk 0 is only partially covered, so it stays materialized (cleared past offset 100);
        // chunks 1 and 2 are fully covered and released.
        Assert.Equal(FileContent.ChunkSize, content.BackingByteCount);
        var bytes = content.ToArray(length);
        Assert.All(bytes[..100], b => Assert.Equal(0xAA, b));
        Assert.All(bytes[100..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void DiscardRange_PastLength_IsClampedAndDoesNotThrow()
    {
        var content = FileContent.FromSpan([1, 2, 3], 512);

        content.DiscardRange(1, ulong.MaxValue);
        content.DiscardRange(4096, 10);

        Assert.Equal(new byte[] { 1, 0, 0 }, content.ToArray(3));
    }

    private static void WriteBytes(FileContent content, long offset, byte[] data)
    {
        var ptr = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, ptr, data.Length);
            content.WriteFrom(ptr, (ulong)offset, (uint)data.Length);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static byte[] ReadBytes(FileContent content, long offset, int length)
    {
        var ptr = Marshal.AllocHGlobal(length);
        try
        {
            content.ReadTo((ulong)offset, ptr, (uint)length);
            var buffer = new byte[length];
            Marshal.Copy(ptr, buffer, 0, length);
            return buffer;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
    /// <summary>
    /// A slow destination must not keep the content locked: while <see cref="FileContent.CopyTo"/>
    /// is blocked inside the destination's write, another thread can still write to the content.
    /// </summary>
    [Fact(Timeout = 15_000)]
    public async Task CopyTo_BlockedDestination_DoesNotBlockConcurrentWrites()
    {
        var content = FileContent.FromSpan([1, 2, 3, 4], 4096);
        using var writeDone = new ManualResetEventSlim();
        var destination = new CallbackStream(() =>
        {
            var writer = Task.Run(() =>
            {
                var ptr = Marshal.AllocHGlobal(4);
                try
                {
                    Marshal.Copy(new byte[] { 9, 9, 9, 9 }, 0, ptr, 4);
                    content.WriteFrom(ptr, 0, 4);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }

                writeDone.Set();
            }, TestContext.Current.CancellationToken);

            // Would deadlock (and time out here) if CopyTo still held the content's lock.
            Assert.True(writeDone.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            writer.GetAwaiter().GetResult();
        });

        await Task.Run(() => content.CopyTo(destination, 8), TestContext.Current.CancellationToken);

        Assert.True(destination.WasCalled);
    }

    /// <summary>
    /// A read in the middle of its copy must not keep other reads of the same content out.
    /// </summary>
    [Fact]
    public async Task ReadTo_WhileAnotherReadIsCopying_Completes()
    {
        var content = FileContent.FromSpan([1, 2, 3], 512);
        using var paused = new PausedRead(content);
        var first = StartThread(() => ReadBytes(content, 0, 3));
        paused.WaitUntilPaused();

        var second = await StartThread(() => ReadBytes(content, 0, 3))
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(first.IsCompleted);
        paused.Release();

        Assert.Equal(new byte[] { 1, 2, 3 }, second);
        Assert.Equal(new byte[] { 1, 2, 3 }, await first.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Every member that changes the chunks must wait until the reads in progress have finished,
    /// and must not have changed anything they still have to copy.
    /// </summary>
    /// <param name="member">Name of the mutating member under test.</param>
    [Theory]
    [InlineData(nameof(FileContent.Resize))]
    [InlineData(nameof(FileContent.TryResize))]
    [InlineData(nameof(FileContent.DiscardRange))]
    [InlineData(nameof(FileContent.WriteFrom))]
    [InlineData(nameof(FileContent.TryWriteFrom))]
    [InlineData(nameof(FileContent.FillFromStream))]
    public async Task Mutation_WhileReadIsCopying_WaitsForTheReadToEnd(string member)
    {
        var content = FileContent.FromSpan([1, 2, 3], 512);
        using var paused = new PausedRead(content);
        var reader = StartThread(() => ReadBytes(content, 0, 3));
        paused.WaitUntilPaused();

        using var writerStarted = new ManualResetEventSlim();
        var writer = StartThread(() =>
        {
            writerStarted.Set();
            Mutate(content, member);
            return true;
        });
        Assert.True(writerStarted.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);

        Assert.False(writer.IsCompleted);
        Assert.Equal(512, content.Length);
        paused.Release();

        Assert.Equal(new byte[] { 1, 2, 3 }, await reader.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        await writer.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A range reaching past a shrunk content reads as zero there, including the bytes the shrink
    /// left behind in the kept chunk, instead of throwing.
    /// </summary>
    [Fact]
    public void ReadTo_RangeBeyondShrunkLength_PadsWithZeros()
    {
        var content = FileContent.FromSpan(Filled(FileContent.ChunkSize * 2, 7), FileContent.ChunkSize * 2);
        content.Resize(512);

        var bytes = ReadBytes(content, 0, FileContent.ChunkSize * 2);

        var expected = new byte[FileContent.ChunkSize * 2];
        Array.Fill(expected, (byte)7, 0, 512);
        Assert.Equal(expected, bytes);
    }

    /// <summary>
    /// A read overlapping whole-content overwrites sees one of them entirely, never a mixture.
    /// </summary>
    [Fact]
    public async Task ReadTo_RacingOverwrites_NeverSeesATornWrite()
    {
        const int length = FileContent.ChunkSize * 4;
        var content = FileContent.FromSpan(Filled(length, 1), length);
        var first = Filled(length, 1);
        var second = Filled(length, 2);

        await RaceReadersAsync(
            () =>
            {
                WriteBytes(content, 0, second);
                WriteBytes(content, 0, first);
            },
            () =>
            {
                var bytes = ReadBytes(content, 0, length);
                Assert.False(bytes.AsSpan().ContainsAnyExcept(bytes[0]));
            });
    }

    /// <summary>
    /// While the first chunk is released, reallocated, promoted to full size and the content
    /// truncated again, a read sees the leading bytes either all discarded or all written.
    /// </summary>
    [Fact]
    public async Task ReadTo_RacingResizeAndDiscard_SeesNoPartialState()
    {
        const int prefix = 512;
        var content = FileContent.FromSpan(Filled(prefix, 7), prefix);
        var head = Filled(prefix, 7);
        var tail = Filled(1024, 9);

        await RaceReadersAsync(
            () =>
            {
                content.DiscardRange(0, prefix);
                WriteBytes(content, 0, head);
                content.Resize(FileContent.ChunkSize * 3);
                WriteBytes(content, FileContent.ChunkSize * 2, tail);
                content.Resize(prefix);
            },
            () =>
            {
                // Reaches past the truncated length, so it also races the clipping.
                var bytes = ReadBytes(content, 0, FileContent.ChunkSize);
                Assert.True(bytes[0] is 0 or 7);
                Assert.False(bytes.AsSpan(0, prefix).ContainsAnyExcept(bytes[0]));
                Assert.False(bytes.AsSpan(prefix).ContainsAnyExcept((byte)0));
            });
    }

    /// <summary>
    /// Calls the mutating member of <paramref name="content"/> named <paramref name="member"/>.
    /// </summary>
    /// <param name="content">The content to change; at least 512 bytes long.</param>
    /// <param name="member">Name of the member to call.</param>
    private static void Mutate(FileContent content, string member)
    {
        var budget = new MemoryHeadroomBudget(() => ulong.MaxValue);
        var ptr = Marshal.AllocHGlobal(4);
        try
        {
            Marshal.Copy(new byte[] { 9, 9, 9, 9 }, 0, ptr, 4);
            switch (member)
            {
                case nameof(FileContent.Resize):
                    content.Resize(1024);
                    break;
                case nameof(FileContent.TryResize):
                    Assert.True(content.TryResize(1024, budget));
                    break;
                case nameof(FileContent.DiscardRange):
                    content.DiscardRange(0, 4);
                    break;
                case nameof(FileContent.WriteFrom):
                    content.WriteFrom(ptr, 0, 4);
                    break;
                case nameof(FileContent.TryWriteFrom):
                    Assert.True(content.TryWriteFrom(ptr, 0, 4, budget));
                    break;
                case nameof(FileContent.FillFromStream):
                    content.FillFromStream(new MemoryStream([9, 9, 9, 9]), 4, budget);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(member), member, null);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    /// <summary>
    /// Runs <paramref name="read"/> repeatedly on several threads while <paramref name="write"/>
    /// runs repeatedly on the calling thread, and rethrows the first failure of a reader. Writing
    /// starts only once every reader is reading, so the two are sure to overlap.
    /// </summary>
    /// <param name="write">One round of mutations.</param>
    /// <param name="read">One read and its assertions.</param>
    private static async Task RaceReadersAsync(Action write, Action read)
    {
        const int readerCount = 4;
        using var stop = new CancellationTokenSource();
        using var reading = new CountdownEvent(readerCount);
        var readers = Enumerable.Range(0, readerCount)
            .Select(_ => StartThread(() =>
            {
                try
                {
                    read();
                }
                finally
                {
                    reading.Signal();
                }

                while (!stop.IsCancellationRequested)
                {
                    read();
                }

                return true;
            }))
            .ToArray();

        try
        {
            Assert.True(reading.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            for (var i = 0; i < 200; i++)
            {
                write();
            }
        }
        finally
        {
            stop.Cancel();
        }

        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="body"/> on a dedicated thread, so a blocked one cannot starve the
    /// thread pool, and surfaces its exception through the returned task.
    /// </summary>
    /// <param name="body">The work to run.</param>
    /// <returns>The task completing with the result of <paramref name="body"/>.</returns>
    private static Task<T> StartThread<T>(Func<T> body) =>
        Task.Factory.StartNew(body, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>
    /// Holds the first <see cref="FileContent.ReadTo"/> of one content inside the read, between
    /// registering and copying, until <see cref="Release"/> or disposal.
    /// </summary>
    private sealed class PausedRead : IDisposable
    {
        /// <summary>
        /// Set once the read has reached the pause.
        /// </summary>
        private readonly ManualResetEventSlim _paused = new();

        /// <summary>
        /// Set to let the paused read continue.
        /// </summary>
        private readonly ManualResetEventSlim _release = new();

        /// <summary>
        /// Non-zero once a read has been picked to pause.
        /// </summary>
        private int _taken;

        /// <summary>
        /// Installs the hook for <paramref name="content"/>. Reads of other contents, from tests
        /// running in parallel, pass straight through.
        /// </summary>
        /// <param name="content">The content whose first read is paused.</param>
        public PausedRead(FileContent content)
        {
            FileContent.ReadRegistered = read =>
            {
                if (read == content && Interlocked.Exchange(ref _taken, 1) == 0)
                {
                    _paused.Set();
                    _release.Wait(TimeSpan.FromSeconds(30));
                }
            };
        }

        /// <summary>
        /// Removes the hook and releases the read. The events are left to the garbage collector,
        /// since the read may still be leaving its wait.
        /// </summary>
        public void Dispose()
        {
            FileContent.ReadRegistered = null;
            Release();
        }

        /// <summary>
        /// Lets the paused read continue.
        /// </summary>
        public void Release() => _release.Set();

        /// <summary>
        /// Blocks until a read has reached the pause.
        /// </summary>
        public void WaitUntilPaused() =>
            Assert.True(_paused.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Write-only stream that runs a callback on its first write.
    /// </summary>
    /// <param name="onFirstWrite">The action to run when the first write arrives.</param>
    private sealed class CallbackStream(Action onFirstWrite) : Stream
    {
        /// <summary>
        /// Gets whether the callback has run.
        /// </summary>
        public bool WasCalled { get; private set; }

        /// <inheritdoc />
        public override bool CanRead => false;
        /// <inheritdoc />
        public override bool CanSeek => false;
        /// <inheritdoc />
        public override bool CanWrite => true;
        /// <inheritdoc />
        public override long Length => throw new NotSupportedException();
        /// <inheritdoc />
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        /// <inheritdoc />
        public override void Flush() { }
        /// <inheritdoc />
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        /// <inheritdoc />
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        /// <inheritdoc />
        public override void SetLength(long value) => throw new NotSupportedException();

        /// <inheritdoc />
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (!WasCalled)
            {
                WasCalled = true;
                onFirstWrite();
            }
        }
    }
}
