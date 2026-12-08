using System.IO.Compression;
using System.Security.Cryptography;

namespace ManagedDrive.Core.Snapshots;

/// <summary>
/// Reads and writes the content-addressable snapshot storage format: a small per-snapshot
/// index file (magic <c>"MDRS"</c>) referencing file content by SHA-256 hash into a shared
/// blob directory, so identical file content is stored only once across all snapshots of a
/// given main image. Unlike <see cref="DiskImageSerializer"/> (which this format deliberately
/// does not touch or share code with), the index itself is not gzip-compressed as a whole;
/// only individual blobs are compressed.
/// </summary>
internal static class SnapshotStore
{
    /// <summary>
    /// Logger for recoverable anomalies found in a snapshot while loading it.
    /// </summary>
    private static readonly ILogger Logger = AppLog.CreateLogger(typeof(SnapshotStore));

    private const int BlobFlagCompressed = 0b001;
    private const int BlobFlagEncrypted = 0b010;

    /// <summary>
    /// Marks a blob's encrypted payload as chunked AES-256-GCM (see <see cref="ChunkedGcm"/>)
    /// rather than the legacy whole-blob single-shot layout. Only meaningful when
    /// <see cref="BlobFlagEncrypted"/> is also set. Never set for blobs written before this
    /// flag existed, so old blobs keep loading via the legacy branch in <see cref="ReadBlob"/>.
    /// </summary>
    private const int BlobFlagChunked = 0b100;

    /// <summary>
    /// Marks a blob's compressed payload as Zstd rather than gzip. Only meaningful when
    /// <see cref="BlobFlagCompressed"/> is also set. Never set for blobs written before Zstd
    /// support existed (they stay gzip forever, since content-addressed blobs are never rewritten
    /// once they exist), so old blobs keep loading via the gzip branch in <see cref="ReadBlob"/>.
    /// </summary>
    private const int BlobFlagZstd = 0b1000;

    private const int BlobNonceSize = 12;
    private const int BlobTagSize = 16;
    /// <summary>
    /// The snapshot index version written by this build. Version 2 appends each node's reparse
    /// buffer (symbolic link or junction) to its metadata record; version 1 indexes stay readable.
    /// </summary>
    private const int Version = 2;

    /// <summary>
    /// The first snapshot index version whose node records carry the reparse field.
    /// </summary>
    private const int ReparseVersion = 2;
    private static readonly byte[] Magic = "MDRS"u8.ToArray();

    /// <summary>
    /// Cheap summary of a snapshot index file: its total logical (pre-dedup, uncompressed)
    /// content size, and the set of blob hashes (lowercase hex) it references.
    /// </summary>
    internal readonly record struct SnapshotSummary(long LogicalSizeBytes, IReadOnlySet<string> ReferencedHashesHex);

    /// <summary>
    /// One node's identity within a snapshot, as read cheaply from the index without touching
    /// any blob: its path, whether it is a directory, its logical file size, and (for files)
    /// the SHA-256 hash of its content.
    /// </summary>
    internal readonly record struct SnapshotEntry(
        string Path, bool IsDirectory, ulong FileSize, byte[]? Hash, byte[]? ReparseData);

    /// <summary>
    /// Returns the shared blob directory for snapshots of <paramref name="mainImagePath"/>.
    /// </summary>
    internal static string ComputeBlobDirectory(string mainImagePath)
    {
        var directory = Path.GetDirectoryName(mainImagePath);
        return Path.Combine(directory ?? string.Empty, SnapshotBaseName(mainImagePath) + ".snapblobs");
    }

    /// <summary>
    /// Returns the name that prefixes every snapshot file and the blob directory of
    /// <paramref name="mainImagePath"/>: the file name without its <c>.mdr</c> extension, or the
    /// full file name for any other extension, so <c>disk.mdr</c> and <c>disk.img</c> in the
    /// same folder don't share (and prune or garbage-collect) each other's snapshots.
    /// </summary>
    /// <param name="mainImagePath">The main image the snapshots belong to.</param>
    /// <returns>The snapshot base name.</returns>
    internal static string SnapshotBaseName(string mainImagePath) =>
        string.Equals(Path.GetExtension(mainImagePath), ".mdr", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(mainImagePath)
            : Path.GetFileName(mainImagePath);

    /// <summary>
    /// Returns the on-disk path for the blob with the given content hash, sharded into a
    /// 2-character subfolder to avoid an unbounded flat directory.
    /// </summary>
    internal static string HashToBlobPath(string blobDirectory, byte[] hash)
    {
        var hex = Convert.ToHexStringLower(hash);
        return Path.Combine(blobDirectory, hex[..2], hex + ".blob");
    }

    /// <summary>
    /// Reads the snapshot index file at <paramref name="indexPath"/>, resolving every
    /// referenced blob from <paramref name="blobDirectory"/>, and returns a populated
    /// <see cref="FileNodeMap"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// Thrown when the index file is not a valid snapshot, its version is unsupported, or a
    /// referenced blob is missing or corrupt, or the snapshot holds two names that differ only by
    /// case and <paramref name="caseSensitive"/> is <c>false</c>.
    /// </exception>
    /// <param name="caseSensitive">
    /// <c>true</c> to build a map in which names that differ only by case are different entries.
    /// </param>
    internal static FileNodeMap Load(
        string indexPath,
        string blobDirectory,
        out ulong capacityBytes,
        out string volumeLabel,
        byte[]? cek,
        bool caseSensitive = false)
    {
        using var stream = new FileStream(indexPath, FileMode.Open, FileAccess.Read);
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: false);

        var hasReparse = ReadHeader(reader) >= ReparseVersion;

        capacityBytes = reader.ReadUInt64();
        volumeLabel = reader.ReadString();

        var nodeMap = new FileNodeMap(caseSensitive);
        var count = reader.ReadInt32();

        // A negative count would restore a corrupt index as an empty disk, wiping the live one.
        if (count < 0)
        {
            throw new InvalidDataException($"Invalid snapshot node count: {count}.");
        }

        var maxNodeBytes = DiskImageSerializer.MaxNodeBytesFor(capacityBytes);

        for (var i = 0; i < count; i++)
        {
            var (path, header) = ReadNodeHeader(reader, hasReparse);

            // Sizes come from the file and size the content's chunk table before any data is read.
            if (header.AllocationSize > maxNodeBytes || header.FileSize > maxNodeBytes)
            {
                throw new InvalidDataException(
                    $"Snapshot entry '{path}' claims a size larger than the disk's capacity; the snapshot is corrupted.");
            }

            var node = new FileNode
            {
                FileInfo = header.ToFileInfo(),
                FileSecurity = header.Security,
            };

            // The root is never a link; one that claims to be comes from a damaged snapshot and is
            // restored as a plain directory so it can't break the drive.
            var reparseData = header.ReparseData;
            if (path == "\\" && reparseData is not null)
            {
                Logger.LogWarning("Ignoring reparse data on the root directory of a snapshot.");
                reparseData = null;
            }

            node.ApplyReparseData(reparseData);

            if (!node.IsDirectory)
            {
                var marker = reader.ReadByte();
                if (marker == 1)
                {
                    var hash = reader.ReadBytes(32);
                    node.FileData = ReadBlob(blobDirectory, hash, path, header.FileSize, header.AllocationSize, cek);
                }
                else
                {
                    node.FileData = FileContent.CreateZeroed(FileNode.AlignToAllocationUnit(header.AllocationSize));
                }
            }

            nodeMap.AddLoaded(path, node);
        }

        nodeMap.RepairParentCasing();
        foreach (var path in nodeMap.RemoveInvalidStreams())
        {
            Logger.LogWarning("Dropped invalid alternate data stream '{Path}' while loading a snapshot.", path);
        }

        return nodeMap;
    }

    /// <summary>
    /// Reads every node's path, directory flag, logical size, and (for files) content hash from
    /// the snapshot index at <paramref name="indexPath"/>, without reading any blob content.
    /// </summary>
    internal static List<SnapshotEntry> ReadEntries(string indexPath)
    {
        using var stream = new FileStream(indexPath, FileMode.Open, FileAccess.Read);
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: false);

        var hasReparse = ReadHeader(reader) >= ReparseVersion;

        _ = reader.ReadUInt64(); // capacityBytes
        _ = reader.ReadString(); // volumeLabel

        var count = reader.ReadInt32();
        if (count < 0)
        {
            throw new InvalidDataException($"Invalid node count {count} in snapshot index.");
        }

        // Capped so a corrupt count can't force a huge up-front allocation; the reads below
        // hit end-of-stream long before a bogus count is reached.
        var entries = new List<SnapshotEntry>(Math.Min(count, 4096));

        for (var i = 0; i < count; i++)
        {
            var (path, header) = ReadNodeHeader(reader, hasReparse);
            var isDirectory = (header.FileAttributes & (uint)FileAttributes.Directory) != 0;

            byte[]? hash = null;
            if (!isDirectory)
            {
                var marker = reader.ReadByte();
                if (marker == 1)
                {
                    hash = reader.ReadBytes(32);
                }
            }

            entries.Add(new(path, isDirectory, header.FileSize, hash, header.ReparseData));
        }

        return entries;
    }

    /// <summary>
    /// Reads only the header and per-node hash markers of the snapshot index at
    /// <paramref name="indexPath"/>, without reading any blob content.
    /// </summary>
    internal static SnapshotSummary ReadSummary(string indexPath)
    {
        long logicalSize = 0;
        var referenced = new HashSet<string>();

        foreach (var entry in ReadEntries(indexPath))
        {
            logicalSize += (long)entry.FileSize;
            if (entry.Hash is not null)
            {
                referenced.Add(Convert.ToHexStringLower(entry.Hash));
            }
        }

        return new(logicalSize, referenced);
    }

    /// <summary>
    /// Writes <paramref name="nodeMap"/> as a snapshot index file at <paramref name="indexPath"/>,
    /// writing any not-yet-seen file content to <paramref name="blobDirectory"/> as a
    /// content-addressed blob.
    /// </summary>
    /// <param name="nodeMap">The nodes to write.</param>
    /// <param name="capacityBytes">The disk's capacity, written into the header.</param>
    /// <param name="volumeLabel">The disk's volume label.</param>
    /// <param name="indexPath">The index file to write.</param>
    /// <param name="blobDirectory">The shared blob directory.</param>
    /// <param name="level">The compression level.</param>
    /// <param name="cek">The content encryption key, or <c>null</c> for an unencrypted snapshot.</param>
    /// <param name="progress">Optional progress reporter, updated with a fraction in [0, 1].</param>
    /// <param name="finalCapacityBytes">
    /// When set, read once every node is written; a larger value is written over the header's
    /// capacity before the index file is moved into place, so the header is never smaller than a
    /// node a capacity grown during the write let in.
    /// </param>
    internal static void Write(
        FileNodeMap nodeMap,
        ulong capacityBytes,
        string volumeLabel,
        string indexPath,
        string blobDirectory,
        int level,
        byte[]? cek,
        IProgress<double>? progress = null,
        Func<ulong>? finalCapacityBytes = null)
    {
        ZstdLevels.ThrowIfInvalid(level);
        Directory.CreateDirectory(blobDirectory);

        var tempPath = indexPath + ".tmp";

        try
        {
            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write))
            {
                using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                {
                    writer.Write(Magic);
                    writer.Write(Version);
                    writer.Write((byte)0); // reserved

                    writer.Flush();
                    var capacityOffset = stream.Position;
                    writer.Write(capacityBytes);
                    writer.Write(volumeLabel);

                    var nodes = nodeMap.GetAllNodes();
                    writer.Write(nodes.Count);

                    if (nodes.Count == 0)
                    {
                        progress?.Report(1.0);
                    }
                    else
                    {
                        var written = 0;
                        var throttle = new ProgressThrottle();
                        foreach (var kvp in nodes)
                        {
                            WriteNode(writer, kvp.Key, kvp.Value, blobDirectory, level, cek);
                            written++;
                            throttle.Report(progress, (double)written / nodes.Count);
                        }
                    }

                    if (finalCapacityBytes?.Invoke() is { } finalCapacity && finalCapacity > capacityBytes)
                    {
                        // The fixed-size capacity field is overwritten in the temp file, which is
                        // only moved into place below, so no reader sees the smaller value.
                        writer.Flush();
                        stream.Position = capacityOffset;
                        writer.Write(finalCapacity);
                        writer.Flush();
                        stream.Seek(0, SeekOrigin.End);
                    }

                    writer.Flush();
                }

                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, indexPath, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup of the partial temp file.
            }

            throw;
        }
    }

    /// <summary>
    /// Stores the first <paramref name="length"/> bytes of <paramref name="data"/> as a
    /// content-addressed blob, unless a blob with that content and the same encryption state
    /// already exists, and returns the SHA-256 hash the blob is stored under. Streams
    /// <paramref name="data"/> straight from <see cref="FileContent"/> through Zstd compression
    /// and (when <paramref name="cek"/> is set) chunked AES-256-GCM encryption directly into the
    /// destination file — no whole-file buffer is ever materialized, so a single blob's size is
    /// not limited by <see cref="MemoryStream"/>'s ~2 GB cap. New encrypted blobs always use the
    /// chunked layout (<see cref="ChunkedGcm"/>, flagged via <see cref="BlobFlagChunked"/>); see
    /// <see cref="ReadBlob"/> for the legacy whole-blob layout this format replaces. New compressed
    /// blobs are always flagged <see cref="BlobFlagZstd"/> — nothing writes gzip anymore, but blobs
    /// written before this flag existed stay gzip forever since content-addressed blobs already on
    /// disk are only rewritten when they can't stand in for a new one (see <see cref="IsReusableBlob"/>).
    /// <para>
    /// The file may still be written to while this runs, so the content is read twice: once to
    /// hash it and check whether the blob already exists, then again to write a new blob. The
    /// blob is named after a hash taken of the bytes actually written, not the first pass's, so a
    /// write landing between the two passes can't leave a blob whose bytes differ from its name,
    /// which dedup would then hand to every later snapshot of that content.
    /// </para>
    /// </summary>
    /// <param name="blobDirectory">The shared blob directory for snapshots of the main image.</param>
    /// <param name="data">The file content to store as a blob.</param>
    /// <param name="length">The number of bytes of <paramref name="data"/> to store.</param>
    /// <param name="level">The compression level to use, or <c>0</c> to skip compression.</param>
    /// <param name="cek">The content encryption key to encrypt the blob under, or <see langword="null"/> to leave it unencrypted.</param>
    /// <param name="beforeBlobWrite">Test seam invoked between the two passes.</param>
    internal static byte[] WriteBlob(string blobDirectory, FileContent data, long length, int level, byte[]? cek, Action? beforeBlobWrite = null)
    {
        byte[] hash;
        using (var incrementalHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            data.HashInto(incrementalHash, length);
            hash = incrementalHash.GetHashAndReset();
        }

        var encrypted = cek is not null;
        var blobPath = HashToBlobPath(blobDirectory, hash);
        if (IsReusableBlob(blobPath, cek))
        {
            return hash;
        }

        beforeBlobWrite?.Invoke();
        Directory.CreateDirectory(Path.GetDirectoryName(blobPath)!);

        var compress = level != ZstdLevels.None;
        var flag = (compress ? BlobFlagCompressed | BlobFlagZstd : 0) | (encrypted ? BlobFlagEncrypted | BlobFlagChunked : 0);

        var tempPath = blobPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using var writtenHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        try
        {
            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write))
            {
                stream.WriteByte((byte)flag);

                Stream target = stream;
                ChunkedGcm.WriteStream? chunkedStream = null;
                if (cek is not null)
                {
                    var baseNonce = RandomNumberGenerator.GetBytes(BlobNonceSize);
                    stream.Write(baseNonce);
                    chunkedStream = new(stream, cek, baseNonce, ChunkedGcm.ChunkSize);
                    target = chunkedStream;
                }

                try
                {
                    if (compress)
                    {
                        var zstd = new ParallelZstd.WriteStream(target, level);
                        try
                        {
                            data.CopyTo(new HashingWriteStream(zstd, writtenHash), length);
                        }
                        finally
                        {
                            // Explicitly disposed (rather than relying on leaveOpen semantics further
                            // up the chain) so every outstanding chunk is compressed and flushed before
                            // the chunked encryption below is completed.
                            zstd.Dispose();
                        }
                    }
                    else
                    {
                        data.CopyTo(new HashingWriteStream(target, writtenHash), length);
                    }

                    chunkedStream?.Complete();
                }
                finally
                {
                    // Disposed unconditionally (not just on the success path) so a failure partway
                    // through the copy above still releases the AesGcm handle chunkedStream owns.
                    chunkedStream?.Dispose();
                }

                stream.Flush(flushToDisk: true);
            }

            var actualHash = writtenHash.GetHashAndReset();
            if (!actualHash.AsSpan().SequenceEqual(hash))
            {
                // The content changed since the first pass; file the blob under what was written.
                hash = actualHash;
                blobPath = HashToBlobPath(blobDirectory, hash);
                Directory.CreateDirectory(Path.GetDirectoryName(blobPath)!);
            }

            // Overwriting is safe: a blob under this name was either rejected above because its
            // encryption state or key doesn't match (every snapshot of this disk is read with the
            // disk's current key, so it would leak plaintext or be unreadable), or it appeared since and
            // holds the same content. That avoids re-reading the existing blob's flag here.
            File.Move(tempPath, blobPath, overwrite: true);
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && IsReusableBlob(blobPath, cek))
        {
            // Another writer already created this content-addressed blob; its bytes are
            // equivalent modulo compression, so no correctness issue. Clean up our temp file.
            TryDelete(tempPath);
        }
        catch
        {
            // Anything else (e.g. disk full) means no blob exists under this hash; surface it
            // rather than record a hash that points at nothing.
            TryDelete(tempPath);
            throw;
        }

        return hash;
    }

    /// <summary>
    /// Returns whether the blob at <paramref name="blobPath"/> exists, matches the requested
    /// encryption state and, if encrypted, ends under the key, so it can stand in for a freshly
    /// written blob.
    /// </summary>
    /// <param name="blobPath">The content-addressed blob path to inspect.</param>
    /// <param name="cek">The key the blob must be readable under, or <see langword="null"/> for a plaintext one.</param>
    private static bool IsReusableBlob(string blobPath, byte[]? cek)
    {
        try
        {
            using var stream = new FileStream(blobPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var flag = stream.ReadByte();
            if (flag < 0 || ((flag & BlobFlagEncrypted) != 0) != (cek is not null))
            {
                return false;
            }

            if (cek is null)
            {
                return true;
            }

            // The directory may hold blobs of another key (the image path now names a place another
            // disk used). A legacy unchunked blob can't be checked cheaply and is written again.
            if ((flag & BlobFlagChunked) == 0)
            {
                return false;
            }

            var baseNonce = new byte[BlobNonceSize];
            stream.ReadExactly(baseNonce);
            return ChunkedGcm.EndsUnderKey(stream, cek, baseNonce);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (EndOfStreamException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The blob exists but can't be opened right now (e.g. held exclusively by a scanner, or
            // pending deletion). A plaintext blob falls back to a plain existence check rather than
            // fail the snapshot; an encrypted one can't be trusted without checking its key.
            return cek is null && File.Exists(blobPath);
        }
    }

    /// <summary>
    /// Deletes <paramref name="path"/>, ignoring any failure.
    /// </summary>
    /// <param name="path">The file to delete.</param>
    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    /// <summary>
    /// Creates the exception for an encrypted blob failing authentication. Blobs are encrypted
    /// under the disk's CEK, which the password has already unwrapped (snapshots are discarded
    /// whenever the disk gets a new CEK), so a failure means the blob is damaged, not that the
    /// password is wrong.
    /// </summary>
    /// <param name="nodePath">Path of the node whose content the blob holds.</param>
    /// <param name="hash">The blob's content hash.</param>
    /// <param name="inner">The authentication failure.</param>
    /// <returns>The exception to throw.</returns>
    private static InvalidDataException CorruptBlob(string nodePath, byte[] hash, CryptographicException inner) =>
        new($"Snapshot blob for '{nodePath}' (hash {Convert.ToHexStringLower(hash)}) is corrupted: its encrypted data failed integrity verification.", inner);

    /// <summary>
    /// Reads the blob for <paramref name="hash"/> straight into a <see cref="FileContent"/> via
    /// <see cref="FileContent.FillFromStream(Stream, long)"/>, decrypting (chunked or legacy whole-blob, see
    /// <see cref="WriteBlob"/>) and decompressing on the fly rather than materializing the
    /// ciphertext, plaintext, and decompressed bytes as three separate whole-file buffers.
    /// </summary>
    private static FileContent ReadBlob(string blobDirectory, byte[] hash, string nodePath, ulong fileSize, ulong allocationSize, byte[]? cek)
    {
        var blobPath = HashToBlobPath(blobDirectory, hash);
        if (!File.Exists(blobPath))
        {
            throw new InvalidDataException(
                $"Snapshot blob missing for '{nodePath}' (hash {Convert.ToHexStringLower(hash)}); the snapshot is incomplete or corrupted.");
        }

        using var stream = new FileStream(blobPath, FileMode.Open, FileAccess.Read);
        var flag = stream.ReadByte();
        var compressed = (flag & BlobFlagCompressed) != 0;
        var encrypted = (flag & BlobFlagEncrypted) != 0;
        var chunked = (flag & BlobFlagChunked) != 0;
        var useZstd = (flag & BlobFlagZstd) != 0;

        Stream plaintextStream;

        // Set only when plaintextStream is a wrapper this method constructed (ChunkedGcm.ReadStream
        // or the legacy MemoryStream) and so must dispose itself — tracked at construction time
        // rather than reconstructed later from reference-equality checks, so ownership is
        // unambiguous by construction instead of by bookkeeping.
        IDisposable? ownedPlaintextStream = null;
        byte[]? legacyPlaintext = null;

        if (!encrypted)
        {
            plaintextStream = stream;
        }
        else
        {
            if (cek is null)
            {
                throw new ImagePasswordRequiredException();
            }

            if (chunked)
            {
                var baseNonce = new byte[BlobNonceSize];
                stream.ReadExactly(baseNonce);
                var chunkedStream = new ChunkedGcm.ReadStream(stream, cek, baseNonce);
                plaintextStream = chunkedStream;
                ownedPlaintextStream = chunkedStream;
            }
            else
            {
                // Legacy whole-blob layout: a single AES-256-GCM ciphertext covering the entire
                // (already gzip-compressed) payload. Kept only so pre-existing blobs keep loading.
                var nonce = new byte[BlobNonceSize];
                stream.ReadExactly(nonce);
                var tag = new byte[BlobTagSize];
                stream.ReadExactly(tag);

                using var cipherStream = new MemoryStream();
                stream.CopyTo(cipherStream);
                var ciphertext = cipherStream.ToArray();

                var plaintext = new byte[ciphertext.Length];
                try
                {
                    using var aesGcm = new AesGcm(cek, BlobTagSize);
                    aesGcm.Decrypt(nonce, ciphertext, tag, plaintext);
                }
                catch (CryptographicException ex)
                {
                    throw CorruptBlob(nodePath, hash, ex);
                }

                legacyPlaintext = plaintext;
                var legacyStream = new MemoryStream(plaintext, writable: false);
                plaintextStream = legacyStream;
                ownedPlaintextStream = legacyStream;
            }
        }

        // leaveOpen: true so disposing sourceStream never cascades into plaintextStream — its
        // disposal is handled unambiguously below via ownedPlaintextStream instead.
        Stream sourceStream;
        IDisposable? ownedSourceStream = null;
        if (compressed)
        {
            sourceStream = useZstd
                ? new ParallelZstd.ReadStream(plaintextStream)
                : new GZipStream(plaintextStream, CompressionMode.Decompress, leaveOpen: true);
            ownedSourceStream = sourceStream;
        }
        else
        {
            sourceStream = plaintextStream;
        }

        var aligned = FileNode.AlignToAllocationUnit(allocationSize);
        var content = FileContent.CreateZeroed(aligned);
        long filled;

        try
        {
            filled = content.FillFromStream(sourceStream, (long)fileSize);
        }
        catch (CryptographicException ex)
        {
            throw CorruptBlob(nodePath, hash, ex);
        }
        finally
        {
            ownedSourceStream?.Dispose();
            ownedPlaintextStream?.Dispose();

            if (legacyPlaintext is not null)
            {
                SecureZero.All(legacyPlaintext);
            }
        }

        if ((ulong)filled != fileSize)
        {
            throw new InvalidDataException(
                $"Snapshot blob for '{nodePath}' (hash {Convert.ToHexStringLower(hash)}) has unexpected length " +
                $"{filled} bytes; expected {fileSize}. The snapshot may be corrupted.");
        }

        // The blob is named by the SHA-256 of its plaintext content, so damage that keeps the
        // length intact (bit rot in an unencrypted blob) is detectable here rather than being
        // restored silently and then reused by every later snapshot.
        using (var contentHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            content.HashInto(contentHash, (long)fileSize);
            if (!CryptographicOperations.FixedTimeEquals(contentHash.GetHashAndReset(), hash))
            {
                throw new InvalidDataException(
                    $"Snapshot blob for '{nodePath}' (hash {Convert.ToHexStringLower(hash)}) does not match its content. " +
                    "The snapshot may be corrupted.");
            }
        }

        return content;
    }

    /// <summary>
    /// Validates the snapshot index header and returns its version.
    /// </summary>
    /// <param name="reader">The reader positioned at the start of the index.</param>
    /// <returns>The index's version, which is 1 or <see cref="Version"/>.</returns>
    private static int ReadHeader(BinaryReader reader)
    {
        var magic = reader.ReadBytes(4);
        if (!magic.SequenceEqual(Magic))
        {
            throw new InvalidDataException("Not a valid ManagedDrive snapshot file.");
        }

        var version = reader.ReadInt32();
        if (version is not (1 or Version))
        {
            throw new InvalidDataException($"Unsupported snapshot version: {version}.");
        }

        _ = reader.ReadByte(); // reserved
        return version;
    }

    private readonly record struct NodeHeader(
        uint FileAttributes,
        ulong AllocationSize,
        ulong FileSize,
        ulong CreationTime,
        ulong LastAccessTime,
        ulong LastWriteTime,
        ulong ChangeTime,
        ulong IndexNumber,
        uint HardLinks,
        byte[]? Security,
        byte[]? ReparseData)
    {
        public Fsp.Interop.FileInfo ToFileInfo() => new()
        {
            FileAttributes = FileAttributes,
            AllocationSize = AllocationSize,
            FileSize = FileSize,
            CreationTime = CreationTime,
            LastAccessTime = LastAccessTime,
            LastWriteTime = LastWriteTime,
            ChangeTime = ChangeTime,
            IndexNumber = IndexNumber,
            HardLinks = HardLinks,
        };
    }

    private static (string Path, NodeHeader Header) ReadNodeHeader(BinaryReader reader, bool hasReparse)
    {
        var metadata = NodeMetadataIO.ReadMetadata(reader, hasReparse);
        var fileInfo = metadata.FileInfo;

        var header = new NodeHeader(
            FileAttributes: fileInfo.FileAttributes,
            AllocationSize: fileInfo.AllocationSize,
            FileSize: fileInfo.FileSize,
            CreationTime: fileInfo.CreationTime,
            LastAccessTime: fileInfo.LastAccessTime,
            LastWriteTime: fileInfo.LastWriteTime,
            ChangeTime: fileInfo.ChangeTime,
            IndexNumber: fileInfo.IndexNumber,
            HardLinks: fileInfo.HardLinks,
            Security: metadata.Security,
            ReparseData: metadata.ReparseData);

        return (metadata.Path, header);
    }

    private static void WriteNode(BinaryWriter writer, string path, FileNode node, string blobDirectory, int level, byte[]? cek)
    {
        // The disk stays mounted while a snapshot is written, so capture the node's metadata and
        // content reference once (Overwrite can swap FileData, a write can resize it) and record
        // sizes describing exactly the bytes stored below. Otherwise a file resized mid-snapshot
        // records a FileSize its blob doesn't match, and restoring the snapshot fails.
        var info = node.FileInfo;
        var security = node.FileSecurity;

        if (node.IsDirectory)
        {
            NodeMetadataIO.WriteMetadata(writer, path, info, security, includeReparse: true, node.ReparseData);
            return;
        }

        var data = node.FileData;
        var length = data is null ? 0L : (long)Math.Min(info.FileSize, (ulong)data.Length);
        info.FileSize = (ulong)length;
        info.AllocationSize = Math.Max(info.AllocationSize, FileNode.AlignToAllocationUnit((ulong)length));
        NodeMetadataIO.WriteMetadata(writer, path, info, security, includeReparse: true, node.ReparseData);

        if (length == 0)
        {
            writer.Write((byte)0); // EmptyFile marker
            return;
        }

        var hash = WriteBlob(blobDirectory, data!, length, level, cek);

        writer.Write((byte)1); // HasBlob marker
        writer.Write(hash);
    }

    /// <summary>
    /// Write-only pass-through stream that feeds every byte written to it into an incremental
    /// hash, so a blob's name can be derived from exactly the bytes that went into it.
    /// </summary>
    private sealed class HashingWriteStream(Stream inner, IncrementalHash hash) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            hash.AppendData(buffer);
            inner.Write(buffer);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
