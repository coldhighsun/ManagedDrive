using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace ManagedDrive.Tests;

public sealed class SnapshotStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ManagedDrive.Tests." + Guid.NewGuid());

    public SnapshotStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public void WriteBlob_ContentChangesAfterHashing_FilesBlobUnderHashOfWrittenBytes()
    {
        var blobDirectory = Path.Combine(_dir, "blobs");
        byte[] original = [1, 2, 3, 4];
        byte[] changed = [9, 9, 9, 9];
        var content = FileContent.FromSpan(original, 512);

        var hash = SnapshotStore.WriteBlob(
            blobDirectory, content, original.Length, 0, cek: null,
            beforeBlobWrite: () => WriteBytes(content, 0, changed));

        Assert.Equal(SHA256.HashData(changed), hash);
        Assert.False(File.Exists(SnapshotStore.HashToBlobPath(blobDirectory, SHA256.HashData(original))));
        var blob = File.ReadAllBytes(SnapshotStore.HashToBlobPath(blobDirectory, hash));
        Assert.Equal(changed, blob[1..]); // after the flag byte
    }

    [Fact]
    public void WriteBlob_ContentUnchanged_FilesBlobUnderHashOfContent()
    {
        var blobDirectory = Path.Combine(_dir, "blobs");
        byte[] data = [1, 2, 3, 4];
        var content = FileContent.FromSpan(data, 512);

        var hash = SnapshotStore.WriteBlob(blobDirectory, content, data.Length, 3, cek: null);

        Assert.Equal(SHA256.HashData(data), hash);
        Assert.True(File.Exists(SnapshotStore.HashToBlobPath(blobDirectory, hash)));
        Assert.Single(Directory.EnumerateFiles(blobDirectory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void WriteBlob_ExistingPlaintextBlobWithCek_ReplacesItWithEncryptedBlob()
    {
        var blobDirectory = Path.Combine(_dir, "blobs");
        byte[] data = [1, 2, 3, 4];
        var content = FileContent.FromSpan(data, 512);
        SnapshotStore.WriteBlob(blobDirectory, content, data.Length, 0, cek: null);

        var hash = SnapshotStore.WriteBlob(blobDirectory, content, data.Length, 0, DiskImageSerializer.GenerateCek());

        var blob = File.ReadAllBytes(SnapshotStore.HashToBlobPath(blobDirectory, hash));
        Assert.NotEqual(0, blob[0] & 0b010);
        Assert.Single(Directory.EnumerateFiles(blobDirectory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void WriteBlob_ExistingEncryptedBlobWithoutCek_ReplacesItWithPlaintextBlob()
    {
        var blobDirectory = Path.Combine(_dir, "blobs");
        byte[] data = [1, 2, 3, 4];
        var content = FileContent.FromSpan(data, 512);
        SnapshotStore.WriteBlob(blobDirectory, content, data.Length, 0, DiskImageSerializer.GenerateCek());

        var hash = SnapshotStore.WriteBlob(blobDirectory, content, data.Length, 0, cek: null);

        var blob = File.ReadAllBytes(SnapshotStore.HashToBlobPath(blobDirectory, hash));
        Assert.Equal(0, blob[0] & 0b010);
        Assert.Equal(data, blob[1..]);
    }

    [Fact]
    public void WriteBlob_ExistingBlobWithMatchingEncryption_ReusesIt()
    {
        var blobDirectory = Path.Combine(_dir, "blobs");
        byte[] data = [1, 2, 3, 4];
        var content = FileContent.FromSpan(data, 512);
        var cek = DiskImageSerializer.GenerateCek();
        var hash = SnapshotStore.WriteBlob(blobDirectory, content, data.Length, 0, cek);
        var blobPath = SnapshotStore.HashToBlobPath(blobDirectory, hash);
        var original = File.ReadAllBytes(blobPath);

        SnapshotStore.WriteBlob(blobDirectory, content, data.Length, 0, cek);

        // A rewrite would pick a fresh random nonce, so identical bytes mean the blob was reused.
        Assert.Equal(original, File.ReadAllBytes(blobPath));
    }

    [Fact]
    public void WriteBlob_ExistingBlobLockedExclusively_ReusesItInsteadOfThrowing()
    {
        var blobDirectory = Path.Combine(_dir, "blobs");
        byte[] data = [1, 2, 3, 4];
        var content = FileContent.FromSpan(data, 512);
        var hash = SnapshotStore.WriteBlob(blobDirectory, content, data.Length, 0, cek: null);
        var blobPath = SnapshotStore.HashToBlobPath(blobDirectory, hash);

        byte[] result;
        using (new FileStream(blobPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = SnapshotStore.WriteBlob(blobDirectory, content, data.Length, 0, cek: null);
        }

        Assert.Equal(hash, result);
        Assert.Single(Directory.EnumerateFiles(blobDirectory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Write_EncryptedSnapshotAfterPlaintextSnapshotOfSameContent_LoadsWithCek()
    {
        var data = Enumerable.Range(0, 512).Select(i => (byte)i).ToArray();
        var map = new FileNodeMap();
        map.Add("\\", new() { FileInfo = { FileAttributes = (uint)FileAttributes.Directory } });
        map.Add("\\a.bin", new()
        {
            FileData = FileContent.FromSpan(data, 512),
            FileInfo = { FileAttributes = (uint)FileAttributes.Normal, FileSize = 512, AllocationSize = 512 },
        });
        var blobDirectory = Path.Combine(_dir, "blobs");
        var cek = DiskImageSerializer.GenerateCek();
        SnapshotStore.Write(map, 1 << 20, "label", Path.Combine(_dir, "plain.mdr"), blobDirectory, 3, cek: null);
        var encryptedIndexPath = Path.Combine(_dir, "encrypted.mdr");

        SnapshotStore.Write(map, 1 << 20, "label", encryptedIndexPath, blobDirectory, 3, cek);
        var loaded = SnapshotStore.Load(encryptedIndexPath, blobDirectory, out _, out _, cek);

        Assert.True(loaded.TryGet("\\a.bin", out var node));
        Assert.Equal(data, node!.FileData!.ToArray(512));
    }

    [Fact]
    public void Write_FileSizeAheadOfContentLength_RecordsSizeMatchingStoredBytes()
    {
        // Mirrors a node caught mid-resize: FileSize already past the content's current length.
        var map = new FileNodeMap();
        map.Add("\\", new() { FileInfo = { FileAttributes = (uint)FileAttributes.Directory } });
        var data = Enumerable.Range(0, 512).Select(i => (byte)i).ToArray();
        map.Add("\\a.bin", new()
        {
            FileData = FileContent.FromSpan(data, 512),
            FileInfo = { FileAttributes = (uint)FileAttributes.Normal, FileSize = 4096, AllocationSize = 4096 },
        });
        var indexPath = Path.Combine(_dir, "snap.mdr");
        var blobDirectory = Path.Combine(_dir, "blobs");

        SnapshotStore.Write(map, 1 << 20, "label", indexPath, blobDirectory, 3, cek: null);
        var loaded = SnapshotStore.Load(indexPath, blobDirectory, out _, out _, cek: null);

        Assert.True(loaded.TryGet("\\a.bin", out var node));
        Assert.Equal(512UL, node!.FileInfo.FileSize);
        Assert.Equal(data, node.FileData!.ToArray(512));
    }

    /// <summary>
    /// The header's capacity is the larger of the capacity passed in and the one read once every
    /// node is written, so a capacity that grew during the write is recorded and a smaller one
    /// read at the end (or none) leaves the starting value.
    /// </summary>
    /// <param name="finalCapacity">The capacity read at the end, or <c>0</c> for no provider.</param>
    /// <param name="expected">The capacity the loaded header must hold.</param>
    [Theory]
    [InlineData(4UL << 20, 4UL << 20)]
    [InlineData(1UL << 19, 1UL << 20)]
    [InlineData(0UL, 1UL << 20)]
    public void Write_FinalCapacityProvider_HeaderHoldsLargerCapacity(ulong finalCapacity, ulong expected)
    {
        var map = new FileNodeMap();
        map.Add("\\", new() { FileInfo = { FileAttributes = (uint)FileAttributes.Directory } });
        var data = Enumerable.Range(0, 512).Select(i => (byte)i).ToArray();
        map.Add("\\a.bin", new()
        {
            FileData = FileContent.FromSpan(data, 512),
            FileInfo = { FileAttributes = (uint)FileAttributes.Normal, FileSize = 512, AllocationSize = 512 },
        });
        var indexPath = Path.Combine(_dir, "snap.mdr");
        var blobDirectory = Path.Combine(_dir, "blobs");
        Func<ulong>? provider = finalCapacity == 0 ? null : () => finalCapacity;

        SnapshotStore.Write(map, 1 << 20, "label", indexPath, blobDirectory, 3, cek: null, finalCapacityBytes: provider);
        var loaded = SnapshotStore.Load(indexPath, blobDirectory, out var capacity, out var label, cek: null);

        Assert.Equal(expected, capacity);
        Assert.Equal("label", label);
        Assert.True(loaded.TryGet("\\a.bin", out var node));
        Assert.Equal(data, node!.FileData!.ToArray(512));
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

    [Theory]
    [InlineData(@"C:\disks\disk.mdr", @"C:\disks\disk.snapblobs")]
    [InlineData(@"C:\disks\my.image.mdr", @"C:\disks\my.image.snapblobs")]
    [InlineData(@"C:\disks\noext", @"C:\disks\noext.snapblobs")]
    [InlineData(@"C:\disks\disk.img", @"C:\disks\disk.img.snapblobs")]
    [InlineData(@"C:\disks\DISK.MDR", @"C:\disks\DISK.snapblobs")]
    public void ComputeBlobDirectory_AppendsSnapblobsSuffixNextToImage(string mainImagePath, string expected)
    {
        var result = SnapshotStore.ComputeBlobDirectory(mainImagePath);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void ComputeBlobDirectory_NoDirectoryComponent_ResolvesRelativeToCurrentDirectory()
    {
        var result = SnapshotStore.ComputeBlobDirectory("disk.mdr");

        Assert.Equal("disk.snapblobs", result);
    }

    [Fact]
    public void HashToBlobPath_ShardsIntoTwoCharacterSubfolderFromHashHexPrefix()
    {
        var hash = Convert.FromHexString("ab34ef0000000000000000000000000000000000000000000000000000000000");
        var directory = @"C:\disks\disk.snapblobs";

        var result = SnapshotStore.HashToBlobPath(directory, hash);

        Assert.Equal(
            Path.Combine(directory, "ab", "ab34ef0000000000000000000000000000000000000000000000000000000000.blob"),
            result);
    }

    [Fact]
    public void HashToBlobPath_IsLowercaseRegardlessOfCasingConventions()
    {
        var hash = new byte[] { 0xAB, 0xCD, 0xEF };
        var directory = @"C:\disks\disk.snapblobs";

        var result = SnapshotStore.HashToBlobPath(directory, hash);
        var fileName = Path.GetFileName(result);

        Assert.DoesNotContain(fileName, char.IsUpper);
    }

    [Fact]
    public void HashToBlobPath_DifferentHashes_ProduceDifferentPaths()
    {
        var directory = @"C:\disks\disk.snapblobs";
        var first = SnapshotStore.HashToBlobPath(directory, [0x01, 0x02, 0x03]);
        var second = SnapshotStore.HashToBlobPath(directory, [0x04, 0x05, 0x06]);

        Assert.NotEqual(first, second);
    }

    /// <summary>
    /// A blob another key wrote is replaced, so the new snapshot can be read back.
    /// </summary>
    [Fact]
    public void WriteBlob_ExistingBlobUnderAnotherKey_RewritesIt()
    {
        var blobDirectory = Path.Combine(_dir, "blobs");
        byte[] data = [1, 2, 3, 4];
        var content = FileContent.FromSpan(data, 512);
        var key = DiskImageSerializer.GenerateCek();
        var hash = SnapshotStore.WriteBlob(blobDirectory, content, data.Length, 0, DiskImageSerializer.GenerateCek());
        var path = SnapshotStore.HashToBlobPath(blobDirectory, hash);
        var foreign = File.ReadAllBytes(path);

        SnapshotStore.WriteBlob(blobDirectory, content, data.Length, 0, key);
        var rewritten = File.ReadAllBytes(path);
        SnapshotStore.WriteBlob(blobDirectory, content, data.Length, 0, key);

        Assert.NotEqual(foreign, rewritten);
        Assert.Equal(rewritten, File.ReadAllBytes(path));
    }

    /// <summary>
    /// The write buffer grows with the content and still splits it at the chunk size.
    /// </summary>
    /// <param name="length">Plaintext length.</param>
    [Theory]
    [InlineData(10)]
    [InlineData(200_000)]
    [InlineData(1_000_000)]
    public void ChunkedWriteStream_GrowingBuffer_RoundTripsAndAuthenticatesTheEnd(int length)
    {
        const int ChunkSize = 300_000;
        var data = new byte[length];
        new Random(1).NextBytes(data);
        var key = DiskImageSerializer.GenerateCek();
        var baseNonce = new byte[12];
        var output = new MemoryStream();
        using (var writer = new ChunkedGcm.WriteStream(output, key, baseNonce, ChunkSize))
        {
            for (var offset = 0; offset < length; offset += 70_001)
            {
                writer.Write(data.AsSpan(offset, Math.Min(70_001, length - offset)));
            }

            writer.Complete();
        }

        output.Position = 0;
        var read = new byte[length];
        using (var reader = new ChunkedGcm.ReadStream(output, key, baseNonce))
        {
            reader.ReadExactly(read);
        }

        Assert.Equal(data, read);
        output.Position = 0;
        Assert.True(ChunkedGcm.EndsUnderKey(output, key, baseNonce));
        output.Position = 0;
        Assert.False(ChunkedGcm.EndsUnderKey(output, DiskImageSerializer.GenerateCek(), baseNonce));
    }

    /// <summary>
    /// An encrypted blob whose key cannot be checked, being in the legacy layout or cut short, is
    /// written again.
    /// </summary>
    /// <param name="legacyLayout">Whether to damage the layout flag rather than the length.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WriteBlob_ExistingEncryptedBlobThatCannotBeChecked_RewritesIt(bool legacyLayout)
    {
        var blobDirectory = Path.Combine(_dir, "blobs");
        byte[] data = [1, 2, 3, 4];
        var content = FileContent.FromSpan(data, 512);
        var key = DiskImageSerializer.GenerateCek();
        var hash = SnapshotStore.WriteBlob(blobDirectory, content, data.Length, 0, key);
        var path = SnapshotStore.HashToBlobPath(blobDirectory, hash);
        var original = File.ReadAllBytes(path);
        var damaged = original[..^1];
        if (legacyLayout)
        {
            damaged = [.. original];
            damaged[0] &= unchecked((byte)~0b100);
        }

        File.WriteAllBytes(path, damaged);

        SnapshotStore.WriteBlob(blobDirectory, content, data.Length, 0, key);

        var rewritten = File.ReadAllBytes(path);
        Assert.Equal(original.Length, rewritten.Length);
        Assert.Equal(original[0], rewritten[0]);
    }

    /// <summary>
    /// An encrypted blob that cannot be opened is not trusted to hold the right key.
    /// </summary>
    [Fact]
    public void WriteBlob_ExistingEncryptedBlobHeldExclusively_FailsInsteadOfReusingIt()
    {
        var blobDirectory = Path.Combine(_dir, "blobs");
        byte[] data = [1, 2, 3, 4];
        var content = FileContent.FromSpan(data, 512);
        var key = DiskImageSerializer.GenerateCek();
        var hash = SnapshotStore.WriteBlob(blobDirectory, content, data.Length, 0, key);
        using var held = new FileStream(SnapshotStore.HashToBlobPath(blobDirectory, hash), FileMode.Open, FileAccess.Read, FileShare.None);

        var failure = Record.Exception(() => SnapshotStore.WriteBlob(blobDirectory, content, data.Length, 0, key));

        Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
    }

    /// <summary>
    /// A chunk length no writer produces means the stream is not one of ours.
    /// </summary>
    /// <param name="length">The length field of the first chunk.</param>
    [Theory]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public void EndsUnderKey_ImpossibleChunkLength_ReturnsFalse(int length)
    {
        var source = new MemoryStream([.. BitConverter.GetBytes(length), .. new byte[32]]);

        var result = ChunkedGcm.EndsUnderKey(source, DiskImageSerializer.GenerateCek(), new byte[12]);

        Assert.False(result);
    }
}
