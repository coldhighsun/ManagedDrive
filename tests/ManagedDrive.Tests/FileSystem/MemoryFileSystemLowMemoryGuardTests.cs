using System.Runtime.InteropServices;

namespace ManagedDrive.Tests;

public sealed class MemoryFileSystemLowMemoryGuardTests
{
    private const int StatusInsufficientResources = unchecked((int)0xC000009A);

    // The guard charges memory when backing arrays are actually allocated, not when allocation
    // size grows: growth is sparse and costs nothing until bytes are written into it.

    [Fact]
    public void Create_PreallocatingBelowLowMemoryReserve_Succeeds()
    {
        var fs = new MemoryFileSystem(1024 * 1024 * 1024, "Label", availableMemoryProvider: () => 0);

        var status = fs.Create("\\big.bin", 0, 0, (uint)FileAttributes.Normal, [], 64UL * 1024 * 1024,
            out _, out _, out _, out _);

        Assert.Equal(0, status);
    }

    [Fact]
    public void Overwrite_PreallocatingBelowLowMemoryReserve_Succeeds()
    {
        var fs = new MemoryFileSystem(1024 * 1024 * 1024, "Label", availableMemoryProvider: () => 0);
        fs.Create("\\file.bin", 0, 0, (uint)FileAttributes.Normal, [], 0,
            out var fileNode, out _, out _, out _);

        var status = fs.Overwrite(fileNode!, null!, (uint)FileAttributes.Normal, false, 64UL * 1024 * 1024, out _);

        Assert.Equal(0, status);
    }

    [Fact]
    public void SetFileSize_GrowingSparseFileBelowLowMemoryReserve_Succeeds()
    {
        var fs = new MemoryFileSystem(1024 * 1024 * 1024, "Label", availableMemoryProvider: () => 0);
        fs.Create("\\file.bin", 0, 0, (uint)FileAttributes.Normal, [], 0,
            out var fileNode, out _, out _, out _);

        var status = fs.SetFileSize(fileNode!, null!, 64UL * 1024 * 1024, true, out _);

        Assert.Equal(0, status);
    }

    [Fact]
    public void SetFileSize_GrowingWrittenTailBelowLowMemoryReserve_ReturnsInsufficientResources()
    {
        // The tail chunk already holds data, so growing the allocation reallocates it for real.
        // Start with just enough headroom for the first write's 512-byte chunk, so the grow below
        // can't be covered by the cached reading and must re-query.
        var available = MemoryHeadroomBudget.ReserveBytes + 512;
        var fs = new MemoryFileSystem(1024 * 1024 * 1024, "Label", availableMemoryProvider: () => available);
        fs.Create("\\file.bin", 0, 0, (uint)FileAttributes.Normal, [], 0,
            out var fileNode, out _, out _, out _);
        Assert.Equal(0, WriteBytes(fs, fileNode!, 0, 100, out _));
        available = 0;

        var status = fs.SetFileSize(fileNode!, null!, 4096, true, out _);

        Assert.Equal(StatusInsufficientResources, status);
    }

    [Fact]
    public void Write_IntoPreallocatedRangeBelowLowMemoryReserve_ReturnsInsufficientResources()
    {
        // Preallocating is free, but writing into the preallocated range materializes real memory,
        // so it must still be guarded - otherwise preallocate-then-write bypasses the guard.
        var fs = new MemoryFileSystem(1024 * 1024 * 1024, "Label", availableMemoryProvider: () => 0);
        fs.Create("\\file.bin", 0, 0, (uint)FileAttributes.Normal, [], 64UL * 1024 * 1024,
            out var fileNode, out _, out _, out _);
        Assert.Equal(0, fs.SetFileSize(fileNode!, null!, 64UL * 1024 * 1024, false, out _));

        var status = WriteBytes(fs, fileNode!, 1024 * 1024, 4096, out var bytesTransferred);

        Assert.Equal(StatusInsufficientResources, status);
        Assert.Equal(0u, bytesTransferred);
    }

    [Fact]
    public void Write_ExtendingFileDeniedByLowMemoryGuard_LeavesFileSizeUnchanged()
    {
        var fs = new MemoryFileSystem(1024 * 1024 * 1024, "Label", availableMemoryProvider: () => 0);
        fs.Create("\\file.bin", 0, 0, (uint)FileAttributes.Normal, [], 0,
            out var fileNode, out _, out _, out _);

        var status = WriteBytes(fs, fileNode!, 0, 4096, out _);

        Assert.Equal(StatusInsufficientResources, status);
        Assert.Equal(0UL, ((FileNode)fileNode!).FileInfo.FileSize);
    }

    [Fact]
    public void Write_ExtendingFileBelowLowMemoryReserve_ReturnsInsufficientResources()
    {
        var fs = new MemoryFileSystem(1024 * 1024 * 1024, "Label", availableMemoryProvider: () => 0);
        fs.Create("\\file.bin", 0, 0, (uint)FileAttributes.Normal, [], 0,
            out var fileNode, out _, out _, out _);

        var data = new byte[] { 1, 2, 3, 4 };
        var ptr = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, ptr, data.Length);
            var status = fs.Write(fileNode!, null!, ptr, 0, (uint)data.Length, false, false,
                out var bytesTransferred, out _);

            Assert.Equal(StatusInsufficientResources, status);
            Assert.Equal(0u, bytesTransferred);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    [Fact]
    public void Write_OverAlreadyWrittenBytesBelowLowMemoryReserve_Succeeds()
    {
        // Rewriting bytes whose backing memory already exists allocates nothing, so the guard
        // must not block it even when available memory is (now) reported as zero.
        var available = 1024UL * 1024 * 1024;
        var fs = new MemoryFileSystem(1024 * 1024, "Label", availableMemoryProvider: () => available);
        fs.Create("\\file.bin", 0, 0, (uint)FileAttributes.Normal, [], 0,
            out var fileNode, out _, out _, out _);
        Assert.Equal(0, WriteBytes(fs, fileNode!, 0, 4096, out _));

        available = 0;

        var status = WriteBytes(fs, fileNode!, 0, 4096, out var bytesTransferred);

        Assert.Equal(0, status);
        Assert.Equal(4096u, bytesTransferred);
    }

    [Fact]
    public void GrowingWrites_ReuseCachedReading_InsteadOfQueryingEveryTime()
    {
        var queries = 0;
        var fs = new MemoryFileSystem(1024 * 1024 * 1024, "Label", availableMemoryProvider: () =>
        {
            queries++;
            return 4UL * 1024 * 1024 * 1024;
        });
        fs.Create("\\file.bin", 0, 0, (uint)FileAttributes.Normal, [], 0,
            out var fileNode, out _, out _, out _);

        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(0, AppendBytes(fs, fileNode!, 512));
        }

        // Plenty of headroom, so one reading covers every write inside the refresh window. Allow
        // a few extra in case a slow CI machine stalls past the window mid-loop; querying on every
        // write would be 100.
        Assert.InRange(queries, 1, 5);
    }

    [Fact]
    public void GrowingWrite_BeyondCachedHeadroom_RequeriesAndRecoversOnceMemoryFrees()
    {
        const ulong reserve = 256UL * 1024 * 1024;
        var available = reserve + 1024;
        var queries = 0;
        var fs = new MemoryFileSystem(1024 * 1024 * 1024, "Label", availableMemoryProvider: () =>
        {
            queries++;
            return available;
        });
        fs.Create("\\file.bin", 0, 0, (uint)FileAttributes.Normal, [], 0,
            out var fileNode, out _, out _, out _);

        Assert.Equal(0, AppendBytes(fs, fileNode!, 1024));
        available = reserve; // the 1 KiB just granted is no longer free

        // The cached budget is used up, so the next growth must re-query rather than trust it.
        Assert.Equal(StatusInsufficientResources, AppendBytes(fs, fileNode!, 512));
        Assert.Equal(2, queries);

        available = reserve + 1024 * 1024;

        // A denial is never sticky: the budget is still short, so this re-queries and sees the
        // memory that was freed in the meantime.
        Assert.Equal(0, AppendBytes(fs, fileNode!, 512));
        Assert.Equal(3, queries);
    }

    private static int WriteBytes(MemoryFileSystem fs, object fileNode, ulong offset, int count, out uint bytesTransferred)
    {
        var ptr = Marshal.AllocHGlobal(count);
        try
        {
            return fs.Write(fileNode, null!, ptr, offset, (uint)count, writeToEndOfFile: false,
                constrainedIo: false, out bytesTransferred, out _);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static int AppendBytes(MemoryFileSystem fs, object fileNode, int count)
    {
        var ptr = Marshal.AllocHGlobal(count);
        try
        {
            return fs.Write(fileNode, null!, ptr, 0, (uint)count, writeToEndOfFile: true,
                constrainedIo: false, out _, out _);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    /// <summary>
    /// A refused extending write gives back the disk capacity its growth reserved.
    /// </summary>
    [Fact]
    public void Write_ExtendingFileDeniedByLowMemoryGuard_ReleasesTheReservedCapacity()
    {
        var fs = new MemoryFileSystem(1024 * 1024 * 1024, "Label", availableMemoryProvider: () => 0);
        fs.Create("\\file.bin", 0, 0, (uint)FileAttributes.Normal, [], 0,
            out var fileNode, out _, out _, out _);

        var status = WriteBytes(fs, fileNode!, 1024 * 1024, 4096, out _);

        Assert.Equal(StatusInsufficientResources, status);
        Assert.Equal(0UL, ((FileNode)fileNode!).FileInfo.AllocationSize);
        Assert.Equal(0UL, fs.NodeMap.GetTotalAllocated());
    }

    /// <summary>
    /// A handle left on a file that was replaced wholesale cannot grow it, and that is not
    /// reported as the disk being full.
    /// </summary>
    [Fact]
    public void Write_GrowingAReplacedFile_ReturnsFileDeletedWithoutReportingDiskFull()
    {
        var fs = new MemoryFileSystem(1024 * 1024, "Label");
        fs.Create("\\file.bin", 0, 0, (uint)FileAttributes.Normal, [], 0,
            out var fileNode, out _, out _, out _);
        var rejections = new List<WriteRejectionReason>();
        fs.WriteRejected += rejections.Add;
        Assert.True(fs.TryReplaceContents(new MemoryFileSystem(1024 * 1024, "Empty").NodeMap, out _));

        var status = WriteBytes(fs, fileNode!, 0, 4096, out _);

        Assert.Equal(MemoryFileSystem.StatusFileDeleted, status);
        Assert.Empty(rejections);
    }

    /// <summary>
    /// A refused extension of a file that already has content leaves its sizes as they were.
    /// </summary>
    [Fact]
    public async Task Write_ExtendingAFileWithContentDenied_KeepsItsSizes()
    {
        var available = ulong.MaxValue;
        var fs = new MemoryFileSystem(1024 * 1024 * 1024, "Label", availableMemoryProvider: () => available);
        fs.Create("\\file.bin", 0, 0, (uint)FileAttributes.Normal, [], 0,
            out var fileNode, out _, out _, out _);
        // Whole chunks, so the later growth is sparse and it is the write itself that is refused.
        Assert.Equal(0, WriteBytes(fs, fileNode!, 0, FileContent.ChunkSize * 2, out _));
        var node = (FileNode)fileNode!;
        var fileSize = node.FileInfo.FileSize;
        var allocationSize = node.FileInfo.AllocationSize;
        available = 0;

        // The budget trusts what it last read for a short while.
        await Task.Delay(TimeSpan.FromMilliseconds(MemoryHeadroomBudget.DefaultRefreshMs * 3), TestContext.Current.CancellationToken);

        var status = WriteBytes(fs, fileNode!, 512 * 1024 * 1024, 4096, out _);

        Assert.Equal(StatusInsufficientResources, status);
        Assert.Equal(fileSize, node.FileInfo.FileSize);
        Assert.Equal(allocationSize, node.FileInfo.AllocationSize);
        Assert.Equal(allocationSize, fs.NodeMap.GetTotalAllocated());
    }

    /// <summary>
    /// Setting the size of a replaced file, or overwriting it with a preallocation, reports it as
    /// deleted.
    /// </summary>
    [Fact]
    public void SetFileSizeAndOverwrite_GrowingAReplacedFile_ReturnFileDeleted()
    {
        var fs = new MemoryFileSystem(1024 * 1024, "Label");
        fs.Create("\\file.bin", 0, 0, (uint)FileAttributes.Normal, [], 0,
            out var fileNode, out var fileDesc, out _, out _);
        Assert.True(fs.TryReplaceContents(new MemoryFileSystem(1024 * 1024, "Empty").NodeMap, out _));

        var resized = fs.SetFileSize(fileNode!, fileDesc!, 4096, false, out _);
        var overwritten = fs.Overwrite(fileNode!, fileDesc!, (uint)FileAttributes.Normal, false, 4096, out _);

        Assert.Equal(MemoryFileSystem.StatusFileDeleted, resized);
        Assert.Equal(MemoryFileSystem.StatusFileDeleted, overwritten);
    }

    /// <summary>
    /// A refused write into preallocated space keeps the preallocation.
    /// </summary>
    [Fact]
    public void Write_IntoPreallocatedSpaceDenied_KeepsTheAllocation()
    {
        var fs = new MemoryFileSystem(1024 * 1024 * 1024, "Label", availableMemoryProvider: () => 0);
        fs.Create("\\file.bin", 0, 0, (uint)FileAttributes.Normal, [], 0,
            out var fileNode, out var fileDesc, out _, out _);
        Assert.Equal(0, fs.SetFileSize(fileNode!, fileDesc!, FileContent.ChunkSize * 4, true, out _));
        var node = (FileNode)fileNode!;

        var status = WriteBytes(fs, fileNode!, 0, 4096, out _);

        Assert.Equal(StatusInsufficientResources, status);
        Assert.Equal(0UL, node.FileInfo.FileSize);
        Assert.Equal((ulong)FileContent.ChunkSize * 4, node.FileInfo.AllocationSize);
    }

    /// <summary>
    /// Preallocating past the capacity on overwrite is a full disk, not a deleted file.
    /// </summary>
    [Fact]
    public void Overwrite_PreallocatingPastCapacity_ReturnsDiskFull()
    {
        var fs = new MemoryFileSystem(1024 * 1024, "Label");
        fs.Create("\\file.bin", 0, 0, (uint)FileAttributes.Normal, [], 0,
            out var fileNode, out var fileDesc, out _, out _);

        var status = fs.Overwrite(fileNode!, fileDesc!, (uint)FileAttributes.Normal, false, 2 * 1024 * 1024, out _);

        Assert.Equal(unchecked((int)0xC000007F), status);
    }
}
