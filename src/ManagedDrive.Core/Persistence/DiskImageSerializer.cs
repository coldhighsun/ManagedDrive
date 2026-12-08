using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;

namespace ManagedDrive.Core.Persistence;

/// <summary>
/// Encryption parameters for <see cref="DiskImageSerializer.Save"/>: a password used to wrap the
/// content-encryption key (CEK), and the CEK itself. Callers (<see cref="RamDisk"/>) generate the
/// CEK once when encryption is first enabled and reuse it across saves — only the password (and
/// therefore the wrapping) changes when the user changes their password, so previously written
/// nodes/snapshot blobs (encrypted under the same CEK) remain decryptable without re-encryption.
/// </summary>
public readonly record struct ImageEncryptionInfo(string Password, byte[] Cek);

/// <summary>
/// Serializes and deserializes the contents of an in-memory file system to and from a binary
/// image file so that RAM disk data can survive application restarts.
/// </summary>
/// <remarks>
/// Image format (little-endian binary):
/// <list type="bullet">
///   <item>4-byte magic "MDRD"</item>
///   <item>Int32 version (currently 5)</item>
///   <item>Byte holding the Zstd level (0 = none) (version 2+ only; absent in version 1, which is always uncompressed)</item>
///   <item>Byte IsEncrypted (version 3+ only; absent/false in earlier versions)</item>
///   <item>UInt64 capacity in bytes (always plaintext, so callers can preview it without a password)</item>
///   <item>length-prefixed UTF-8 string volume label (always plaintext, same reason)</item>
///   <item>
///     When encrypted (version 3+): Salt(16), PBKDF2 iterations (Int32), key-wrap nonce (12),
///     key-wrap tag (16), wrapped content-encryption key (32) — the password-derived key only
///     wraps this randomly generated CEK; actual data is always encrypted with the CEK, so
///     changing the password never requires re-encrypting existing data.
///   </item>
///   <item>
///     Version 3 (legacy, still readable): data nonce (12), data tag (16), then the entire
///     remaining file is one AES-256-GCM ciphertext blob wrapping the whole gzip-compressed
///     node region. Requires materializing the whole node region as a single byte array on
///     both save and load, which is capped by <see cref="AesGcm"/>'s single-shot API and by
///     managed-array limits at roughly 2 GB — kept only so old images keep loading.
///   </item>
///   <item>
///     Version 4+ when encrypted: a random 12-byte base nonce, then a sequence of
///     chunks, each independently AES-256-GCM encrypted so no single buffer needs to hold the
///     whole node region. Each chunk is [Int32 ciphertext length][16-byte tag][ciphertext
///     bytes], terminated by a zero-length chunk. Per-chunk nonces are derived from the base
///     nonce by XOR-ing its last 4 bytes with the big-endian chunk index, guaranteeing a unique
///     nonce per chunk under the same key/base nonce (see <see cref="ChunkedGcm.DeriveChunkNonce(byte[], int)"/>).
///     Identical layout for both version 4 and 5 — only the compression algorithm wrapped inside
///     differs.
///   </item>
///   <item>When not encrypted (any version): the node region follows directly, compressed whenever the level is not <c>0</c>, streamed straight from/to the file rather than buffered.</item>
///   <item>
///     Compression algorithm is determined entirely by the file's version, not by any separate
///     field: versions 1-4 use gzip/deflate (<see cref="GZipStream"/>), read-only — nothing writes
///     gzip anymore. Version 5 (current) uses Zstd (<see cref="ZstdSharp"/>) for both writing and
///     reading, which compresses substantially faster than gzip at a comparable ratio.
///   </item>
///   <item>
///     Version 5's Zstd-compressed node region (whether encrypted or not) is itself a sequence of
///     independently compressed chunks framed as [Int32 compressed length][compressed bytes],
///     terminated by a zero-length chunk — mirroring <see cref="ChunkedGcm"/>'s chunk framing. This
///     lets both <see cref="ParallelZstd.WriteStream"/> and <see cref="ParallelZstd.ReadStream"/>
///     compress/decompress chunks concurrently across a worker pool while still writing/reading
///     them in original order, since chunk boundaries are known up front rather than requiring a
///     full decompress pass to discover. Encrypted images wrap this chunk sequence in
///     <see cref="ChunkedGcm"/>'s own (independently sized) chunking, so the two chunk boundaries
///     do not line up — that's fine, since Zstd's chunk framing is entirely self-describing.
///   </item>
///   <item>Node region contents: Int32 node count, then for each node: path, metadata, security descriptor bytes, file data bytes</item>
///   <item>
///     Version 6 (segmented node region; written by <see cref="SaveIncremental"/>, which is what
///     <see cref="RamDisk.SaveToImage"/> uses for every production auto-save and manual save):
///     replaces the single continuous node region with a sequence of independently compressed and
///     (when encrypted) independently encrypted <em>segments</em>, each covering a contiguous run
///     of nodes. <see cref="SaveIncremental"/> reuses the on-disk bytes of a segment verbatim,
///     without recompressing or re-encrypting it, whenever every node in that segment is unchanged
///     since the prior save (tracked per-node via <see cref="FileNode.SavedContentVersion"/>,
///     <see cref="FileNode.SavedMetadataVersion"/>, and <see cref="FileNode.SavedSegmentIndex"/>),
///     falling back to a full rewrite when there is no compatible existing image to reuse (first
///     save, or the existing image predates version 6). Layout after the plaintext capacity/label
///     (and, when encrypted, the same key-wrap fields as version
///     3+ — but no single file-level base nonce, since each segment carries its own nonce):
///     <list type="bullet">
///       <item>Int32 segment count</item>
///       <item>
///         Per segment: Int32 node count, Int64 payload length, 32-byte SHA-256 hash of the
///         segment's uncompressed plaintext (for future incremental-save change detection and
///         integrity checking), and — only when encrypted — a 12-byte nonce and 16-byte GCM tag
///         for that segment.
///       </item>
///       <item>
///         Segment payloads follow back to back, each exactly its indexed payload length: when
///         encrypted, one AES-256-GCM ciphertext per segment, encrypted with the single-shot
///         <see cref="AesGcm"/> API and so, like version 3's whole-image blob, capped near 2 GB —
///         <see cref="SaveIncremental"/> avoids ever hitting that cap by diverting the whole save to
///         the non-segmented <see cref="Save"/> instead whenever a single node's content approaches
///         it (see <see cref="MaxSafeSegmentNodeBytes"/>); the plaintext of each (post-decryption, if
///         encrypted) is itself Zstd-compressed using the same <see cref="ParallelZstd"/> chunk
///         framing as version 5 when compression is enabled, or the raw node bytes when it is not.
///       </item>
///     </list>
///   </item>
///   <item>
///     Version 7 (current): every node record ends its metadata with an Int32 reparse-buffer length
///     (0 for an ordinary node) followed by that many bytes of <c>REPARSE_DATA_BUFFER</c>, which is
///     how a symbolic link or junction is stored. The header carries one extra byte after
///     IsEncrypted selecting the node-region layout: 1 = segmented, exactly as version 6
///     (<see cref="SaveIncremental"/>, which always writes this); 0 = one continuous region, exactly
///     as version 5 (<see cref="Save"/>, only when the disk holds links - without any it keeps
///     writing version 5, which older builds can read). Version 6 segments lack the reparse field,
///     so they are never reused verbatim: the first save over a version 6 image rewrites it in full.
///   </item>
/// </list>
/// </remarks>
public static class DiskImageSerializer
{
    private const int CekSize = 32;

    /// <summary>
    /// Rough per-node size of the fixed metadata fields <see cref="WriteNode"/> emits, excluding
    /// the path. Only used to pre-size a segment's plaintext buffer.
    /// </summary>
    private const int EstimatedNodeMetadataBytes = 128;

    /// <summary>
    /// Buffer size for the image file's <see cref="FileStream"/>. Save/Load are purely sequential,
    /// large-volume I/O, so a larger-than-default (4 KB) buffer cuts the number of read/write
    /// syscalls substantially — this matters most for uncompressed images, where node metadata is
    /// written directly to this stream in many small <see cref="BinaryWriter"/> calls rather than
    /// through a buffering <see cref="System.IO.Compression.GZipStream"/>.
    /// </summary>
    private const int FileStreamBufferSize = 1024 * 1024;

    /// <summary>
    /// Most PBKDF2 iterations accepted from an image header. The count is read before the password
    /// is checked, so without a bound a crafted image could stall the load for hours in key
    /// derivation. Well above <see cref="Pbkdf2Iterations"/> to leave room for raising it later.
    /// </summary>
    private const int MaxPbkdf2Iterations = 10_000_000;

    /// <summary>
    /// A segment always holds at least one whole node's content (see <see cref="SegmentTargetBytes"/>),
    /// so a single node whose own content approaches this size can't safely be built by
    /// <see cref="BuildSegmentPayload"/>, which buffers a segment's plaintext in one
    /// <see cref="MemoryStream"/> and (when encrypted) encrypts it with <see cref="AesGcm"/>'s
    /// single-shot API — both capped near 2 GB. <see cref="SaveIncremental"/> checks node content
    /// against this (deliberately conservative, well under that ceiling) threshold and diverts the
    /// whole save to the non-segmented <see cref="Save"/>, which streams without any such limit,
    /// rather than let the segmented writer overflow.
    /// </summary>
    private const ulong MaxSafeSegmentNodeBytes = 1UL * 1024 * 1024 * 1024;

    /// <summary>
    /// PBKDF2-HMAC-SHA256 iterations used to wrap the content-encryption key on every save. The
    /// count is stored in each image header, so images written with an earlier value (210,000)
    /// still load and older builds can read images written with this one.
    /// </summary>
    internal const int Pbkdf2Iterations = 600_000;

    private const int NonceSize = 12;
    private const int SaltSize = 16;
    private const int SegmentedVersion = 6;

    /// <summary>
    /// Version 7: every node record also carries the reparse buffer of a symbolic link or junction
    /// (see <see cref="NodeMetadataIO"/>). The header holds one extra byte after IsEncrypted that
    /// selects the node-region layout: <see cref="LayoutSegmented"/> (what
    /// <see cref="SaveIncremental"/> writes) or <see cref="LayoutContinuous"/> (version 5's layout,
    /// what <see cref="Save"/> writes when the disk has links).
    /// </summary>
    private const int ReparseVersion = 7;

    /// <summary>
    /// Version 7 layout byte for the segmented node region (the version 6 layout).
    /// </summary>
    private const byte LayoutSegmented = 1;

    /// <summary>
    /// Version 7 layout byte for the single continuous node region (the version 5 layout).
    /// </summary>
    private const byte LayoutContinuous = 0;

    /// <summary>
    /// Target uncompressed byte size per segment in a version 6 image, based on summed
    /// <see cref="Fsp.Interop.FileInfo.AllocationSize"/> of the nodes placed into it. A segment
    /// always gets at least one node even if that single node's allocation size alone exceeds this
    /// target, so segment size has no hard upper bound. Chosen as a middle ground: small enough
    /// that a typical save touching a handful of files only has to rewrite a handful of segments,
    /// large enough that Zstd compression ratio and the fixed per-segment overhead (GCM tag, hash,
    /// index entry) don't dominate.
    /// </summary>
    private const long SegmentTargetBytes = 4L * 1024 * 1024;

    /// <summary>
    /// How much node content the segments being built or waiting to be written may hold together
    /// during a save. A segment bigger than this on its own is built with nothing else in flight.
    /// </summary>
    private const long MaxInFlightSegmentBytes = 256L * 1024 * 1024;

    /// <summary>
    /// Whether a save has to write out a finished segment before it starts building the next one.
    /// </summary>
    /// <param name="inFlight">Segments started and not yet written.</param>
    /// <param name="window">The most segments to have in flight.</param>
    /// <param name="inFlightBytes">Content of the segments in flight.</param>
    /// <param name="nextBytes">Content of the segment about to start.</param>
    /// <returns><see langword="true"/> when the next segment must wait.</returns>
    internal static bool MustDrainBeforeNextSegment(int inFlight, int window, long inFlightBytes, long nextBytes) =>
        inFlight > 0 && (inFlight >= window || inFlightBytes + nextBytes > MaxInFlightSegmentBytes);

    private const int Sha256Size = 32;
    private const int TagSize = 16;
    private const int Version = 5;

    /// <summary>
    /// Logger for recoverable anomalies found in an existing image while saving over it.
    /// </summary>
    private static readonly ILogger Logger = AppLog.CreateLogger(typeof(DiskImageSerializer));

    private static readonly byte[] Magic = "MDRD"u8.ToArray();

    /// <summary>
    /// Generates a fresh random 256-bit content-encryption key for use when encryption is first
    /// enabled on a disk.
    /// </summary>
    public static byte[] GenerateCek() => RandomNumberGenerator.GetBytes(CekSize);

    /// <summary>
    /// Deletes the <c>.tmp</c> file a save writes next to <paramref name="imagePath"/>, which is
    /// left behind when the process is killed during the save. Best effort: a file that cannot be
    /// deleted is left alone, as the image itself is unaffected. A save still writing its temp file
    /// keeps it open without delete sharing, so it is never deleted from under that save.
    /// </summary>
    /// <param name="imagePath">The disk image whose leftover temp file should be removed.</param>
    /// <returns><see langword="true"/> when a leftover file was deleted.</returns>
    public static bool DeleteStaleTempFile(string imagePath)
    {
        var tempPath = imagePath + ".tmp";
        try
        {
            if (!File.Exists(tempPath))
            {
                return false;
            }

            File.Delete(tempPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads a disk image from <paramref name="imagePath"/> and returns a populated
    /// <see cref="FileNodeMap"/> along with the stored capacity and volume label.
    /// </summary>
    /// <param name="imagePath">Source image file path.</param>
    /// <param name="capacityBytes">Receives the capacity stored in the image.</param>
    /// <param name="volumeLabel">Receives the volume label stored in the image.</param>
    /// <param name="password">
    /// Password to unlock the image, or <see langword="null"/> if it is not encrypted.
    /// </param>
    /// <param name="cek">
    /// Receives the unwrapped content-encryption key when the image is encrypted, so the caller
    /// (<see cref="RamDisk"/>) can reuse it for subsequent saves/snapshots without re-deriving it
    /// from the password. <see langword="null"/> when the image is not encrypted.
    /// </param>
    /// <returns>
    /// A <see cref="FileNodeMap"/> pre-populated with the nodes from the image.
    /// </returns>
    /// <exception cref="InvalidDataException">
    /// Thrown when the file does not contain a valid ManagedDrive image, the version is
    /// unsupported, or the image is corrupted (including encrypted data failing integrity
    /// verification once the password has been accepted).
    /// </exception>
    /// <exception cref="ImagePasswordRequiredException">
    /// Thrown when the image is encrypted but <paramref name="password"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ImagePasswordIncorrectException">
    /// Thrown when <paramref name="password"/> does not match the one the image was encrypted with.
    /// </exception>
    /// <param name="progress">
    /// Optional progress reporter, updated with the fraction of the image file's raw bytes read
    /// so far (<c>stream.Position / stream.Length</c>), each time a node finishes loading. This is
    /// a proxy for actual node-content progress (the file may be compressed/encrypted), but it is
    /// monotonic and reflects real I/O progress. The total decompressed content size isn't known
    /// up front (no such field in the header), so this is the best available signal.
    /// </param>
    /// <param name="caseSensitive">
    /// <c>true</c> to build the node map so names that differ only by case are different entries.
    /// When <c>false</c> (the default) the map is case-insensitive and an image holding two such
    /// names is refused with <see cref="InvalidDataException"/> instead of silently dropping one.
    /// </param>
    public static FileNodeMap Load(
        string imagePath,
        out ulong capacityBytes,
        out string volumeLabel,
        string? password,
        out byte[]? cek,
        IProgress<double>? progress = null,
        bool caseSensitive = false)
    {
        using var stream = new FileStream(imagePath, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            BufferSize = FileStreamBufferSize,
            Options = FileOptions.SequentialScan,
        });

        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: false);

        ReadHeader(reader, out var version, out var level, out var isEncrypted, out var segmented);
        cek = null;

        Action? reportTick = progress is null
            ? null
            : () => progress.Report(stream.Length > 0 ? (double)stream.Position / stream.Length : 1.0);

        return version <= 2
            ? LoadLegacy(stream, reader, version, level, out capacityBytes, out volumeLabel, caseSensitive, reportTick)
            : LoadCurrent(stream, reader, version, segmented, level, isEncrypted, password, out capacityBytes, out volumeLabel, out cek, caseSensitive, reportTick);
    }

    /// <summary>
    /// Reads only the capacity, volume label and encryption status from <paramref name="imagePath"/>
    /// without loading any file nodes and without requiring a password, for cheaply previewing an
    /// image before a full <see cref="Load"/>.
    /// </summary>
    /// <param name="imagePath">Source image file path.</param>
    /// <param name="capacityBytes">Receives the capacity stored in the image.</param>
    /// <param name="volumeLabel">Receives the volume label stored in the image.</param>
    /// <param name="isEncrypted">Receives whether the image is password-protected.</param>
    /// <exception cref="InvalidDataException">
    /// Thrown when the file does not contain a valid ManagedDrive image or the version is
    /// unsupported.
    /// </exception>
    public static void PeekHeader(
        string imagePath,
        out ulong capacityBytes,
        out string volumeLabel,
        out bool isEncrypted)
    {
        using var stream = new FileStream(imagePath, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            BufferSize = FileStreamBufferSize,
            Options = FileOptions.SequentialScan,
        });
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: false);

        ReadHeader(reader, out var version, out var level, out isEncrypted, out _);

        if (version <= 2)
        {
            // Legacy layout: capacity/label are inside the optionally compressed payload.
            using var payloadReader = OpenLegacyPayloadReader(stream, reader, version, level);
            capacityBytes = payloadReader.ReadUInt64();
            volumeLabel = payloadReader.ReadString();
        }
        else
        {
            // Version 3+ layout: capacity/label are always plaintext header fields.
            capacityBytes = reader.ReadUInt64();
            volumeLabel = reader.ReadString();
        }
    }

    /// <summary>
    /// Writes the full contents of <paramref name="nodeMap"/> to <paramref name="imagePath"/>,
    /// creating or overwriting the file.
    /// </summary>
    /// <param name="nodeMap">Node map to serialize.</param>
    /// <param name="capacityBytes">Configured capacity of the disk in bytes.</param>
    /// <param name="volumeLabel">Volume label string.</param>
    /// <param name="imagePath">Destination file path.</param>
    /// <param name="level">Compression level applied to the payload; <c>0</c> disables compression.</param>
    /// <param name="encryption">
    /// Password/content-encryption-key pair to protect the image, or <see langword="null"/>
    /// to save unencrypted.
    /// </param>
    /// <param name="progress">
    /// Optional progress reporter, updated with a fraction in [0, 1] as each node is written,
    /// weighted by each node's allocation size against <see cref="FileNodeMap.GetTotalAllocated"/>
    /// (falls back to an even per-node fraction when the total is zero, e.g. all-empty-directories).
    /// The subsequent gzip compression and (when encrypting) AES-256-GCM chunk encryption happen
    /// as nodes stream through and are not individually reported.
    /// </param>
    /// <param name="finalCapacityBytes">
    /// When set, read once every node is written; a larger value is written over the header's
    /// capacity before the temp file replaces <paramref name="imagePath"/>, so the header is never
    /// smaller than a node a capacity grown during the write let in. The capacity is a plaintext
    /// field outside the encrypted region and its authentication, as
    /// <see cref="TrySetCapacityInPlace"/> relies on too.
    /// </param>
    public static void Save(
        FileNodeMap nodeMap,
        ulong capacityBytes,
        string volumeLabel,
        string imagePath,
        int level,
        ImageEncryptionInfo? encryption = null,
        IProgress<double>? progress = null,
        Func<ulong>? finalCapacityBytes = null)
    {
        ZstdLevels.ThrowIfInvalid(level);
        var compress = level != ZstdLevels.None;

        // Version 5 has no field for a reparse buffer, so a disk with links is written as version 7
        // (continuous layout) instead; a disk without any keeps version 5, which older builds read.
        var includeReparse = nodeMap.GetAllNodes().Any(kvp => kvp.Value.ReparseData is not null);
        var directory = Path.GetDirectoryName(imagePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Write to a sibling temp file and flush it to disk before atomically replacing the
        // real image path, so a process kill mid-write (e.g. during a Windows shutdown) never
        // leaves the actual image truncated — worst case is a stray .tmp file.
        var tempPath = imagePath + ".tmp";

        try
        {
            using (var stream = new FileStream(tempPath, new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                BufferSize = FileStreamBufferSize,
                Options = FileOptions.SequentialScan,
            }))
            {
                using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                {
                    writer.Write(Magic);
                    writer.Write(includeReparse ? ReparseVersion : Version);
                    writer.Write((byte)level);
                    writer.Write((byte)(encryption is not null ? 1 : 0));
                    if (includeReparse)
                    {
                        writer.Write(LayoutContinuous);
                    }

                    writer.Flush();
                    var capacityOffset = stream.Position;
                    writer.Write(capacityBytes);
                    writer.Write(volumeLabel);

                    if (encryption is { } enc)
                    {
                        var salt = RandomNumberGenerator.GetBytes(SaltSize);
                        var wrappedCek = WrapCek(enc.Cek, enc.Password, salt, Pbkdf2Iterations, out var wrapNonce,
                            out var wrapTag);
                        writer.Write(salt);
                        writer.Write(Pbkdf2Iterations);
                        writer.Write(wrapNonce);
                        writer.Write(wrapTag);
                        writer.Write(wrappedCek);

                        var baseNonce = RandomNumberGenerator.GetBytes(NonceSize);
                        writer.Write(baseNonce);
                        writer.Flush();

                        // Node data streams straight into chunked AES-GCM encryption below —
                        // never buffered whole, so there is no ~2 GB ceiling on disk content.
                        using var chunkedStream = new ChunkedGcm.WriteStream(stream, enc.Cek, baseNonce, ChunkedGcm.ChunkSize);
                        WriteNodeRegion(chunkedStream, compress, level, nodeMap, includeReparse, progress);
                        chunkedStream.Complete();
                    }
                    else
                    {
                        writer.Flush();
                        WriteNodeRegion(stream, compress, level, nodeMap, includeReparse, progress);
                    }

                    if (finalCapacityBytes?.Invoke() is { } finalCapacity && finalCapacity > capacityBytes)
                    {
                        // The fixed-size field is overwritten in the temp file, which only replaces
                        // the image below, so no reader ever sees the smaller value.
                        writer.Flush();
                        stream.Position = capacityOffset;
                        writer.Write(finalCapacity);
                        writer.Flush();
                        stream.Seek(0, SeekOrigin.End);
                    }
                }

                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, imagePath, overwrite: true);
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
    /// Changes the capacity stored in the header of an existing version 7 segmented image by
    /// overwriting that fixed-width field in place, so a capacity-only change does not force the
    /// whole image (potentially gigabytes of reused segments) to be copied again. Nothing but those
    /// eight bytes is touched; segment payloads, the segment index and the key-wrap fields are
    /// independent of the capacity. A decrease is only done when the caller vouches that the image
    /// holds exactly the disk's nodes: an image that holds more (stale, or nodes the load dropped)
    /// could contain more than the new capacity and would then fail to load. The continuous layouts
    /// still written (version 5, and version 7 continuous for links) are raised the same way, since
    /// their capacity is the same plaintext field outside the encrypted region; they are never
    /// lowered, because without a segment index the node count cannot be checked.
    /// </summary>
    /// <param name="imagePath">Path of the existing image.</param>
    /// <param name="newCapacityBytes">The new capacity in bytes.</param>
    /// <param name="nodeCountForDecrease">
    /// For a capacity below the one in the image: the number of nodes the image must hold (its
    /// segment index is summed and compared) for the decrease to be written. <see langword="null"/>
    /// never allows a decrease.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the image now records <paramref name="newCapacityBytes"/> (or
    /// already did); <see langword="false"/> when the file is missing, not a version 5 or 7 image,
    /// would need a disallowed decrease, or could not be written — the caller must then save
    /// in full.
    /// </returns>
    internal static bool TrySetCapacityInPlace(string imagePath, ulong newCapacityBytes, int? nodeCountForDecrease = null)
    {
        try
        {
            using var stream = new FileStream(imagePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);

            ReadHeader(reader, out var version, out _, out var isEncrypted, out var segmented);
            var segmentedV7 = version == ReparseVersion && segmented;
            var continuous = version == Version || (version == ReparseVersion && !segmented);
            if (!segmentedV7 && !continuous)
            {
                LogCapacityPatchRefused(imagePath, "it is not a version 5 or version 7 image");
                return false;
            }

            // ReadHeader leaves the reader at the capacity field.
            var capacityOffset = stream.Position;
            var currentCapacity = reader.ReadUInt64();
            if (newCapacityBytes == currentCapacity)
            {
                return true;
            }

            if (newCapacityBytes < currentCapacity && !segmentedV7)
            {
                // Only a segment index tells how many nodes the image holds.
                LogCapacityPatchRefused(imagePath, "a decrease needs a segmented image, and this one is continuous");
                return false;
            }

            if (newCapacityBytes < currentCapacity && !HoldsExactlyNodes(reader, isEncrypted, nodeCountForDecrease))
            {
                LogCapacityPatchRefused(
                    imagePath, "a decrease needs an image holding exactly the disk's nodes, and this one does not");
                return false;
            }

            // One write of eight bytes that sit inside the first disk sector, so it lands entirely
            // or not at all; there is no temp-file-and-rename step for an in-place patch.
            var capacityBytes = new byte[sizeof(ulong)];
            BinaryPrimitives.WriteUInt64LittleEndian(capacityBytes, newCapacityBytes);
            stream.Position = capacityOffset;
            stream.Write(capacityBytes);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException)
        {
            LogCapacityPatchRefused(imagePath, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Logs why <see cref="TrySetCapacityInPlace"/> left the image alone, so a slow exit save that
    /// follows (the dirty-mark fallback rewrites the whole image) can be explained from the log.
    /// </summary>
    /// <param name="imagePath">Path of the image.</param>
    /// <param name="reason">Why the capacity was not patched in place.</param>
    private static void LogCapacityPatchRefused(string imagePath, string reason)
    {
        Logger.LogInformation(
            "Did not change the capacity of '{ImagePath}' in place ({Reason}); a full save is needed.",
            imagePath, reason);
    }

    /// <summary>
    /// Whether the segment index of the image <paramref name="reader"/> is reading describes
    /// exactly <paramref name="expectedNodeCount"/> nodes. The reader must be just past the capacity
    /// field; it is left at an unspecified position.
    /// </summary>
    /// <param name="reader">The reader positioned after the capacity field.</param>
    /// <param name="isEncrypted">Whether the image carries key-wrap fields and per-segment nonces.</param>
    /// <param name="expectedNodeCount">The node count to compare with, or <see langword="null"/>.</param>
    /// <returns>
    /// <see langword="false"/> when <paramref name="expectedNodeCount"/> is <see langword="null"/>,
    /// the index does not fit the file, or the counts differ.
    /// </returns>
    private static bool HoldsExactlyNodes(BinaryReader reader, bool isEncrypted, int? expectedNodeCount)
    {
        if (expectedNodeCount is not { } expected)
        {
            return false;
        }

        reader.ReadString(); // volume label
        if (isEncrypted)
        {
            SkipKeyWrapFields(reader);
        }

        return TryReadSegmentIndex(reader, isEncrypted) is { } entries &&
            entries.Sum(entry => (long)entry.NodeCount) == expected;
    }

    /// <summary>
    /// Writes the version 6 segmented image format (see the class remarks) to
    /// <paramref name="imagePath"/>, reusing the segments of any existing image already there that
    /// are still fully clean instead of recompressing/re-encrypting the whole disk. When
    /// <paramref name="imagePath"/> already holds a version 6 image written with the same
    /// compression level and encryption state, segments whose member nodes are all unchanged since
    /// that save (see <see cref="FileNode.SavedContentVersion"/>/<see cref="FileNode.SavedMetadataVersion"/>)
    /// are copied verbatim — no recompression, no re-encryption — and only segments containing new,
    /// modified, or removed nodes are rewritten. Otherwise (first save, prior image missing or not
    /// version 6, or its compression/encryption settings differ) this falls back to a full
    /// segmented rewrite, which then becomes the base a later call can build on.
    /// </summary>
    /// <param name="nodeMap">Node map to serialize.</param>
    /// <param name="capacityBytes">Configured capacity of the disk in bytes.</param>
    /// <param name="volumeLabel">Volume label string.</param>
    /// <param name="imagePath">Destination file path.</param>
    /// <param name="level">Compression level applied to the payload; <c>0</c> disables compression.</param>
    /// <param name="encryption">
    /// Password/content-encryption-key pair to protect the image, or <see langword="null"/>
    /// to save unencrypted.
    /// </param>
    /// <param name="progress">Optional progress reporter, updated with a fraction in [0, 1].</param>
    /// <param name="forceFullRewrite">
    /// When <see langword="true"/>, skips segment reuse entirely and performs a full
    /// <see cref="SaveSegmented"/> rewrite, as if no existing image were present. Callers must set
    /// this after rotating the content-encryption key (e.g. removing and re-adding a password)
    /// while an existing image on disk may still be encrypted under the previous key — segment
    /// reuse only compares the encrypted/unencrypted flag, not key identity, so reusing that
    /// image's segments verbatim under a new key would leave the image undecryptable even with the
    /// correct new password.
    /// </param>
    public static void SaveIncremental(
        FileNodeMap nodeMap,
        ulong capacityBytes,
        string volumeLabel,
        string imagePath,
        int level,
        ImageEncryptionInfo? encryption = null,
        IProgress<double>? progress = null,
        bool forceFullRewrite = false)
    {
        ZstdLevels.ThrowIfInvalid(level);

        if (nodeMap.GetAllNodes().Any(kvp => kvp.Value.FileInfo.AllocationSize > MaxSafeSegmentNodeBytes))
        {
            Save(nodeMap, capacityBytes, volumeLabel, imagePath, level, encryption, progress);
            return;
        }

        if (forceFullRewrite)
        {
            SaveSegmented(nodeMap, capacityBytes, volumeLabel, imagePath, level, encryption, progress,
                SegmentTargetBytes);
            return;
        }

        SaveSegmentedIncremental(nodeMap, capacityBytes, volumeLabel, imagePath, level, encryption, progress,
                SegmentTargetBytes);
    }

    /// <summary>
    /// Test-only entry point into <see cref="SaveSegmented"/> that exposes
    /// <paramref name="segmentTargetBytes"/> directly, so tests can force small test fixtures to
    /// split across multiple segments without needing megabytes of node content. Production
    /// callers always go through <see cref="SaveIncremental"/>, which uses the fixed
    /// <see cref="SegmentTargetBytes"/>.
    /// </summary>
    internal static void SaveSegmentedForTest(
        FileNodeMap nodeMap,
        ulong capacityBytes,
        string volumeLabel,
        string imagePath,
        int level,
        ImageEncryptionInfo? encryption,
        long segmentTargetBytes)
    {
        SaveSegmented(nodeMap, capacityBytes, volumeLabel, imagePath, level, encryption, progress: null,
            segmentTargetBytes);
    }

    /// <summary>
    /// Test-only entry point into <see cref="SaveSegmentedIncremental"/> that exposes
    /// <paramref name="segmentTargetBytes"/> directly, mirroring <see cref="SaveSegmentedForTest"/>.
    /// </summary>
    internal static void SaveSegmentedIncrementalForTest(
        FileNodeMap nodeMap,
        ulong capacityBytes,
        string volumeLabel,
        string imagePath,
        int level,
        ImageEncryptionInfo? encryption,
        long segmentTargetBytes,
        IProgress<double>? progress = null)
    {
        SaveSegmentedIncremental(nodeMap, capacityBytes, volumeLabel, imagePath, level, encryption, progress,
            segmentTargetBytes);
    }

    /// <summary>
    /// Serializes <paramref name="chunkNodes"/> into a single version 6 segment payload: writes
    /// each node, hashes the resulting plaintext, Zstd-compresses it (unless
    /// <paramref name="level"/> is <c>0</c>), and — when
    /// <paramref name="encryption"/> is supplied — AES-256-GCM encrypts it under a freshly
    /// generated nonce. Shared by <see cref="SaveSegmented"/>'s per-segment loop and
    /// <see cref="SaveSegmentedIncremental"/>'s rewrite-pool loop so the two write paths can't
    /// silently drift apart. <paramref name="onNodeWritten"/>, if given, is invoked once per node
    /// right after it's written, for callers that track written-byte progress.
    /// </summary>
    private static (byte[] Payload, byte[] ContentHash, byte[]? Nonce, byte[]? Tag) BuildSegmentPayload(
        IEnumerable<KeyValuePair<string, FileNode>> chunkNodes,
        int level,
        ImageEncryptionInfo? encryption,
        Action<FileNode>? onNodeWritten = null)
    {
        // Pre-size the plaintext buffer so it isn't grown by repeated doubling (each step a fresh
        // large-object-heap array plus a copy). Only an estimate: sizes may change concurrently
        // and the per-node metadata overhead is approximate, so the stream still grows if needed.
        long estimatedBytes = 0;
        foreach (var kvp in chunkNodes)
        {
            estimatedBytes += (long)kvp.Value.FileInfo.FileSize + EstimatedNodeMetadataBytes + kvp.Key.Length * 3;
        }

        using var plainStream = new MemoryStream((int)Math.Min(estimatedBytes, Array.MaxLength));
        using (var plainWriter = new BinaryWriter(plainStream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            foreach (var kvp in chunkNodes)
            {
                WriteNode(plainWriter, kvp.Key, kvp.Value, includeReparse: true);
                onNodeWritten?.Invoke(kvp.Value);
            }

            plainWriter.Flush();
        }

        // Work on the stream's own buffer instead of a ToArray() copy of it; everything past
        // plainLength is unused capacity.
        var plainBuffer = plainStream.GetBuffer();
        var plainLength = (int)plainStream.Length;
        try
        {
            var contentHash = SHA256.HashData(plainBuffer.AsSpan(0, plainLength));

            // The payload is retained until it is written out, so it must be exactly sized.
            // Compression already produces an exact-size array; uncompressed output needs a trimmed
            // copy of the plaintext buffer (unless it happens to be exactly full already).
            var compressed = level != ZstdLevels.None;
            byte[] payload;
            if (compressed)
            {
                payload = ParallelZstd.CompressFramed(plainBuffer, plainLength, level);
            }
            else if (encryption is null && plainBuffer.Length != plainLength)
            {
                payload = plainBuffer.AsSpan(0, plainLength).ToArray();
            }
            else
            {
                payload = plainBuffer;
            }

            if (encryption is not { } enc)
            {
                return (payload, contentHash, null, null);
            }

            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var tag = new byte[TagSize];
            using var aesGcm = new AesGcm(enc.Cek, TagSize);
            if (compressed)
            {
                // The compressed payload is a private, exactly-sized array: encrypt it in place.
                aesGcm.Encrypt(nonce, payload, payload, tag);
                return (payload, contentHash, nonce, tag);
            }

            // Uncompressed: encrypting into a fresh exact-size array doubles as the trim.
            var ciphertext = new byte[plainLength];
            aesGcm.Encrypt(nonce, plainBuffer.AsSpan(0, plainLength), ciphertext, tag);
            return (ciphertext, contentHash, nonce, tag);
        }
        finally
        {
            // An encrypted segment's plaintext never ends up in the payload, so scrub it rather than
            // leave the disk's contents in freed memory. Unencrypted, the buffer may be the payload.
            if (encryption is not null)
            {
                SecureZero.Range(plainBuffer, 0, plainLength);
            }
        }
    }

    /// <summary>
    /// Creates the exception for encrypted image data failing authentication under a CEK the
    /// password already unwrapped. That can only mean the data was damaged or tampered with;
    /// reporting it as a wrong password would send the user retrying passwords that can't help.
    /// </summary>
    /// <param name="inner">The authentication failure.</param>
    /// <returns>The exception to throw.</returns>
    private static InvalidDataException CorruptEncryptedData(CryptographicException inner) =>
        new("The image is corrupted: its encrypted data failed integrity verification.", inner);

    /// <summary>
    /// Decrypts (in place, when <paramref name="cek"/> is given), decompresses (when
    /// <paramref name="compressed"/>) and parses one version 6 segment's payload into its nodes,
    /// in file order. Safe to run concurrently for different segments.
    /// </summary>
    /// <param name="zstdParallelism">
    /// Degree of parallelism for decompressing the segment's Zstd chunks; <c>null</c> for the
    /// default (processor count).
    /// </param>
    /// <param name="maxNodeBytes">Upper bound, in bytes, on any single node's content size accepted while parsing.</param>
    /// <param name="hasReparse">Whether the segment's node records carry the reparse field (version 7).</param>
    /// <param name="cek">Content-encryption key to decrypt the segment, or <c>null</c> if unencrypted.</param>
    /// <param name="compressed">Whether the segment is compressed.</param>
    /// <param name="payload">The raw payload bytes read from the file, either plaintext or ciphertext.</param>
    /// <param name="segment">The segment's index entry, which contains the nonce and tag for decryption.</param>
    private static List<(string Path, FileNode Node)> DecodeSegment(
        byte[] payload,
        SegmentIndexEntry segment,
        byte[]? cek,
        bool compressed,
        int? zstdParallelism,
        ulong maxNodeBytes,
        bool hasReparse)
    {
        if (cek is null)
        {
            return ParseNodes(payload, segment, compressed, zstdParallelism, maxNodeBytes, hasReparse);
        }

        try
        {
            using var aesGcm = new AesGcm(cek, TagSize);
            aesGcm.Decrypt(segment.Nonce!, payload, segment.Tag!, payload);
        }
        catch (CryptographicException ex)
        {
            // See LoadChunkedEncrypted: past the CEK unwrap, a failure means damage, not a wrong password.
            throw CorruptEncryptedData(ex);
        }

        try
        {
            return ParseNodes(payload, segment, compressed, zstdParallelism, maxNodeBytes, hasReparse);
        }
        finally
        {
            // payload now holds this segment's decrypted plaintext (compressed node bytes, or the
            // node bytes themselves) — zeroed once it's been fully read, the same reasoning as the
            // chunk-buffer zeroing in ChunkedGcm/ParallelZstd.
            SecureZero.All(payload);
        }
    }

    /// <summary>
    /// Version 4/5's chunked encrypted node region: each chunk was independently AES-256-GCM
    /// encrypted on save, so decryption streams chunk-by-chunk via <see cref="ChunkedGcm.ReadStream"/>
    /// rather than requiring the whole region in memory at once. <paramref name="useZstd"/>
    /// distinguishes the compression algorithm wrapped inside (version 4 = gzip, version 5 = Zstd).
    /// </summary>
    private static FileNodeMap LoadChunkedEncrypted(
        FileStream stream,
        BinaryReader reader,
        byte[] cek,
        bool compressed,
        bool useZstd,
        ulong maxNodeBytes,
        bool hasReparse,
        bool caseSensitive,
        Action? reportTick = null)
    {
        var baseNonce = ReadFixedBytes(reader, NonceSize);

        try
        {
            using var chunkedStream = new ChunkedGcm.ReadStream(stream, cek, baseNonce);
            return ReadNodeRegion(chunkedStream, compressed, useZstd, maxNodeBytes, hasReparse, caseSensitive, reportTick);
        }
        catch (CryptographicException ex)
        {
            // The password already unwrapped the CEK, so it's right: a chunk failing
            // authentication under that CEK means the image itself is damaged.
            throw CorruptEncryptedData(ex);
        }
    }

    /// <summary>
    /// Reads a version 3 or 4 image: capacity/label are always plaintext header fields; the node
    /// region (from node count onward) is compressed and, when encrypted, additionally wrapped in
    /// AES-256-GCM using the content-encryption key unwrapped from the password. Version 3 wraps
    /// the whole node region as one ciphertext blob (legacy, kept only for backward compatibility);
    /// version 4 uses independently encrypted chunks so no single buffer needs to hold the entire
    /// node region — see the class remarks and <see cref="ChunkedGcm.ReadStream"/>.
    /// </summary>
    private static FileNodeMap LoadCurrent(
        FileStream stream,
        BinaryReader reader,
        int version,
        bool segmented,
        int level,
        bool isEncrypted,
        string? password,
        out ulong capacityBytes,
        out string volumeLabel,
        out byte[]? cek,
        bool caseSensitive,
        Action? reportTick = null)
    {
        capacityBytes = reader.ReadUInt64();
        volumeLabel = reader.ReadString();
        cek = null;
        var compressed = level != ZstdLevels.None;
        var maxNodeBytes = MaxNodeBytesFor(capacityBytes);

        if (segmented)
        {
            return LoadSegmented(reader, compressed, isEncrypted, password, maxNodeBytes, version >= ReparseVersion, out cek, caseSensitive, reportTick);
        }

        var useZstd = version >= 5;
        var hasReparse = version >= ReparseVersion;

        if (!isEncrypted)
        {
            // The node region is the last thing in the file for an unencrypted image, so
            // decompressing straight off the file stream (rather than buffering it) is safe —
            // the decompression stream simply reads until end of file.
            return ReadNodeRegion(stream, compressed, useZstd, maxNodeBytes, hasReparse, caseSensitive, reportTick);
        }

        if (password is null)
        {
            throw new ImagePasswordRequiredException();
        }

        var salt = ReadFixedBytes(reader, SaltSize);
        var iterations = reader.ReadInt32();
        var wrapNonce = ReadFixedBytes(reader, NonceSize);
        var wrapTag = ReadFixedBytes(reader, TagSize);
        var wrappedCek = ReadFixedBytes(reader, CekSize);

        var resolvedCek = UnwrapCek(wrappedCek, password, salt, iterations, wrapNonce, wrapTag);
        cek = resolvedCek;

        return version switch
        {
            3 => LoadLegacyEncryptedBlob(stream, reader, resolvedCek, compressed, maxNodeBytes, caseSensitive, reportTick),
            4 or 5 or ReparseVersion => LoadChunkedEncrypted(stream, reader, resolvedCek, compressed, useZstd, maxNodeBytes, hasReparse, caseSensitive, reportTick),
            _ => throw new InvalidDataException($"Unsupported image version: {version}."),
        };
    }

    /// <summary>
    /// Reads a version 1/2 image: capacity, label, node count, and nodes all live inside a
    /// single optionally gzip-compressed region right after the header — never encrypted.
    /// </summary>
    private static FileNodeMap LoadLegacy(
        FileStream stream,
        BinaryReader reader,
        int version,
        int level,
        out ulong capacityBytes,
        out string volumeLabel,
        bool caseSensitive,
        Action? reportTick = null)
    {
        using var payloadReader = OpenLegacyPayloadReader(stream, reader, version, level);
        capacityBytes = payloadReader.ReadUInt64();
        volumeLabel = payloadReader.ReadString();

        return ReadNodes(payloadReader, MaxNodeBytesFor(capacityBytes), hasReparse: false, caseSensitive, reportTick);
    }

    /// <summary>
    /// Version 3's whole-blob encrypted node region: a single AES-256-GCM ciphertext covering the
    /// entire (already gzip-compressed) node region. Requires materializing the whole region as
    /// one byte array, which is what version 4 exists to avoid — kept only so pre-existing images
    /// keep loading.
    /// </summary>
    private static FileNodeMap LoadLegacyEncryptedBlob(
        FileStream stream,
        BinaryReader reader,
        byte[] cek,
        bool compressed,
        ulong maxNodeBytes,
        bool caseSensitive,
        Action? reportTick = null)
    {
        var dataNonce = ReadFixedBytes(reader, NonceSize);
        var dataTag = ReadFixedBytes(reader, TagSize);
        var ciphertext = reader.ReadBytes((int)(stream.Length - stream.Position));

        var plaintext = new byte[ciphertext.Length];
        try
        {
            using var aesGcm = new AesGcm(cek, TagSize);
            aesGcm.Decrypt(dataNonce, ciphertext, dataTag, plaintext);
        }
        catch (CryptographicException ex)
        {
            // See LoadChunkedEncrypted: past the CEK unwrap, a failure means damage, not a wrong password.
            throw CorruptEncryptedData(ex);
        }

        try
        {
            // The whole ciphertext was already read off `stream` above, so `stream.Position` is
            // already at (or near) end-of-file here — reportTick will jump close to 1.0 on the
            // first node and stay there for the rest of this legacy (version 3) path.
            using var nodeRegionStream = new MemoryStream(plaintext, writable: false);
            return ReadNodeRegion(nodeRegionStream, compressed, useZstd: false, maxNodeBytes, hasReparse: false, caseSensitive, reportTick);
        }
        finally
        {
            SecureZero.All(plaintext);
        }
    }

    /// <summary>
    /// Reads a version 6 (segmented) image: after the plaintext capacity/label and, when
    /// encrypted, the same key-wrap fields as version 3+, reads the segment index and then each
    /// segment's payload in turn, decrypting (if encrypted), decompressing (if compressed) and
    /// parsing the segments concurrently, since each is independent, while adding their nodes to
    /// the map in file order. See the class remarks for the on-disk layout. Segment sizes are
    /// normally bounded by the writer to a few MB, so decrypting a segment's ciphertext with the
    /// single-shot <see cref="AesGcm"/> API here is safe in practice — <see cref="SaveIncremental"/>
    /// never writes a segment close to its ~2 GB ceiling, diverting to the non-segmented
    /// <see cref="Save"/> instead whenever a single node's content approaches it.
    /// </summary>
    private static FileNodeMap LoadSegmented(
        BinaryReader reader,
        bool compressed,
        bool isEncrypted,
        string? password,
        ulong maxNodeBytes,
        bool hasReparse,
        out byte[]? cek,
        bool caseSensitive,
        Action? reportTick)
    {
        cek = null;
        byte[]? resolvedCek = null;

        if (isEncrypted)
        {
            if (password is null)
            {
                throw new ImagePasswordRequiredException();
            }

            var salt = ReadFixedBytes(reader, SaltSize);
            var iterations = reader.ReadInt32();
            var wrapNonce = ReadFixedBytes(reader, NonceSize);
            var wrapTag = ReadFixedBytes(reader, TagSize);
            var wrappedCek = ReadFixedBytes(reader, CekSize);

            resolvedCek = UnwrapCek(wrappedCek, password, salt, iterations, wrapNonce, wrapTag);
            cek = resolvedCek;
        }

        var segments = TryReadSegmentIndex(reader, isEncrypted)
            ?? throw new InvalidDataException("The image's segment index doesn't match its size; the image is truncated or corrupted.");

        // Segments are independent, so they're decoded (decrypted, decompressed and parsed) on the
        // thread pool, while this thread keeps reading payloads off the file in order and adds the
        // decoded nodes to the map in that same order. At most `window` segments are in flight,
        // bounding the extra memory to that many raw payloads rather than the whole image.
        var window = Math.Max(1, Environment.ProcessorCount);
        var pending = new Queue<Task<List<(string Path, FileNode Node)>>>();
        var nodeMap = new FileNodeMap(caseSensitive);
        var nextSegmentToAdd = 0;

        void AddDecodedSegment(List<(string Path, FileNode Node)> nodes)
        {
            foreach (var (path, node) in nodes)
            {
                // Stamp the freshly-loaded node as already saved in this segment, so a subsequent
                // incremental save recognizes it as clean and reuses the segment verbatim instead
                // of treating every node as "never saved" (SavedSegmentIndex defaults to -1) and
                // rewriting the whole image on the very next save.
                node.SavedContentVersion = node.ContentVersion;
                node.SavedMetadataVersion = node.MetadataVersion;
                node.SavedSegmentIndex = nextSegmentToAdd;

                nodeMap.AddLoaded(path, node);
                reportTick?.Invoke();
            }

            nextSegmentToAdd++;
        }

        void DrainOne() => AddDecodedSegment(pending.Dequeue().GetAwaiter().GetResult());

        try
        {
            foreach (var segment in segments)
            {
                var payload = ReadSegmentPayload(reader, segment.PayloadLength);

                // A payload spanning several Zstd chunks (typically one large file on its own)
                // gains more from decompressing its own chunks in parallel than from a lone worker
                // thread, so it gets full parallelism instead of the parallelism=1 given to smaller
                // segments below. Its own chunk tasks (up to Environment.ProcessorCount of them)
                // would multiply with the window's worth of other in-flight segments otherwise, so
                // everything queued so far is drained first to keep at most one full-parallelism
                // decode in flight at a time — but it's still queued via Task.Run rather than run
                // inline here, so this thread keeps reading ahead instead of blocking on it (which
                // would tie up a pool thread while later work queues behind it).
                if (compressed && payload.Length >= ParallelZstd.ChunkSize)
                {
                    while (pending.Count > 0)
                    {
                        DrainOne();
                    }

                    pending.Enqueue(Task.Run(() => DecodeSegment(payload, segment, resolvedCek, compressed, zstdParallelism: null, maxNodeBytes, hasReparse)));
                    continue;
                }

                if (pending.Count >= window)
                {
                    DrainOne();
                }

                pending.Enqueue(Task.Run(() => DecodeSegment(payload, segment, resolvedCek, compressed, zstdParallelism: 1, maxNodeBytes, hasReparse)));
            }

            while (pending.Count > 0)
            {
                DrainOne();
            }
        }
        catch
        {
            // Let decodes already in flight finish before surfacing the failure, rather than
            // leaving them allocating content in the background for a load that has failed.
            foreach (var task in pending)
            {
                try
                {
                    task.GetAwaiter().GetResult();
                }
                catch
                {
                    // The first failure is the one being reported.
                }
            }

            throw;
        }

        nodeMap.SavedSegmentFingerprint = Fingerprint(segments);
        DropInvalidStreams(nodeMap);
        return nodeMap;
    }

    /// <summary>
    /// Removes the alternate data streams a loaded image holds that the file system could not have
    /// created (no file to belong to, or a directory; see <see cref="FileNodeMap.RemoveInvalidStreams"/>)
    /// and logs each one. Such a node is damage or a hand-made image. Nodes whose name has a colon
    /// without being a stream name are kept, so an image from an older build loses nothing.
    /// </summary>
    /// <param name="nodeMap">The freshly loaded node map.</param>
    private static void DropInvalidStreams(FileNodeMap nodeMap)
    {
        // First, so a stream is not dropped just because its path is cased differently from its file.
        var repaired = nodeMap.RepairParentCasing();
        if (repaired > 0)
        {
            Logger.LogInformation("Corrected the parent folder casing of {Count} loaded paths.", repaired);
        }

        foreach (var path in nodeMap.RemoveInvalidStreams())
        {
            Logger.LogWarning("Dropped invalid alternate data stream '{Path}' while loading an image.", path);
        }
    }

    /// <summary>
    /// Opens the reader over a version 1/2 image's single payload region — gzip-decompressing it
    /// first when the image is a compressed version 2 (version 1 is never compressed). Shared by
    /// <see cref="PeekHeader"/> (reads capacity/label only) and <see cref="LoadLegacy"/> (reads
    /// capacity/label, then the full node region) so both stay in sync on this legacy layout rule.
    /// </summary>
    private static BinaryReader OpenLegacyPayloadReader(FileStream stream, BinaryReader reader, int version, int level)
    {
        var compressed = version == 2 && level != ZstdLevels.None;
        return compressed
            ? new(new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true), System.Text.Encoding.UTF8)
            : reader;
    }

    private static List<(string Path, FileNode Node)> ParseNodes(byte[] payload, SegmentIndexEntry segment, bool compressed, int? zstdParallelism, ulong maxNodeBytes, bool hasReparse)
    {
        using var payloadStream = new MemoryStream(payload, writable: false);
        using var nodeStream = compressed ? new ParallelZstd.ReadStream(payloadStream, zstdParallelism) : null;

        // The segment's stored digest covers its plaintext node bytes, so bit rot in an
        // unencrypted image (encrypted ones are already authenticated) can't load silently.
        using var hashingStream = new HashingReadStream(nodeStream ?? (Stream)payloadStream);
        using var payloadReader = new BinaryReader(hashingStream, System.Text.Encoding.UTF8, leaveOpen: true);

        if (segment.NodeCount < 0)
        {
            throw new InvalidDataException($"Invalid segment node count: {segment.NodeCount}.");
        }

        // NodeCount comes from the file, so it only caps the initial capacity.
        var nodes = new List<(string Path, FileNode Node)>(Math.Clamp(segment.NodeCount, 0, 4096));
        for (var i = 0; i < segment.NodeCount; i++)
        {
            nodes.Add(ReadNode(payloadReader, maxNodeBytes, hasReparse));
        }

        var actualHash = hashingStream.DrainAndGetHash();
        if (hashingStream.DrainedByteCount > 0)
        {
            throw new InvalidDataException("A segment holds more data than its recorded node count; the image is corrupted.");
        }

        if (!CryptographicOperations.FixedTimeEquals(actualHash, segment.ContentHash))
        {
            throw new InvalidDataException("A segment's content does not match its recorded digest; the image is corrupted.");
        }

        return nodes;
    }

    /// <summary>
    /// Reads and validates the fixed image header up to and including the version-dependent flag
    /// bytes, leaving <paramref name="reader"/> at the capacity field.
    /// </summary>
    /// <param name="reader">The reader positioned at the start of the image.</param>
    /// <param name="version">The image's format version.</param>
    /// <param name="level">The compression level.</param>
    /// <param name="isEncrypted">Whether the image is password-protected.</param>
    /// <param name="segmented">
    /// Whether the node region uses the segmented layout: always for version 6, never before it,
    /// and chosen by the layout byte for version 7.
    /// </param>
    private static void ReadHeader(
            BinaryReader reader,
            out int version,
            out int level,
            out bool isEncrypted,
            out bool segmented)
    {
        var magic = reader.ReadBytes(4);
        if (!magic.SequenceEqual(Magic))
        {
            throw new InvalidDataException("Not a valid ManagedDrive image file.");
        }

        version = reader.ReadInt32();
        if (version is not (1 or 2 or 3 or 4 or 5 or SegmentedVersion or ReparseVersion))
        {
            throw new InvalidDataException($"Unsupported image version: {version}.");
        }

        level = version >= 2 ? (int)reader.ReadByte() : ZstdLevels.None;
        isEncrypted = version >= 3 && reader.ReadByte() != 0;

        if (version == ReparseVersion)
        {
            var layout = reader.ReadByte();
            segmented = layout switch
            {
                LayoutSegmented => true,
                LayoutContinuous => false,
                _ => throw new InvalidDataException($"Unsupported image layout: {layout}."),
            };
        }
        else
        {
            segmented = version == SegmentedVersion;
        }
    }

    private static (string Path, FileNode Node) ReadNode(BinaryReader reader, ulong maxNodeBytes, bool hasReparse = false)
    {
        var metadata = NodeMetadataIO.ReadMetadata(reader, hasReparse);
        var path = metadata.Path;

        var node = new FileNode
        {
            FileInfo = metadata.FileInfo,
            FileSecurity = metadata.Security,
        };

        // Also repairs the attribute bit and tag, which are derived from the buffer; a stored
        // reparse bit with no buffer (an image from before links were supported) is cleared. The
        // root is never a link (SetReparsePoint refuses it), so a root that claims to be one comes
        // from a damaged image: it is loaded as a plain directory rather than breaking the drive.
        var reparseData = metadata.ReparseData;
        if (path == "\\" && reparseData is not null)
        {
            Logger.LogWarning("Ignoring reparse data on the root directory of the image.");
            reparseData = null;
        }

        node.ApplyReparseData(reparseData);

        var dataLen = reader.ReadInt64();

        // Sizes come from the file, and CreateZeroed below sizes a chunk table from them before any
        // content is read, so a corrupt or hostile value must fail here instead of allocating
        // gigabytes. No file on a disk can be larger than the disk itself.
        if (node.FileInfo.AllocationSize > maxNodeBytes || node.FileInfo.FileSize > maxNodeBytes ||
            (dataLen > 0 && (ulong)dataLen > maxNodeBytes))
        {
            throw new InvalidDataException(
                $"File '{path}' claims a size larger than the disk's capacity; the image is corrupted.");
        }

        var storedDataLen = dataLen > 0 ? (ulong)dataLen : 0;
        var aligned = node.IsDirectory
            ? 0
            : FileNode.AlignToAllocationUnit(
                Math.Max(node.FileInfo.AllocationSize, Math.Max(storedDataLen, node.FileInfo.FileSize)));

        if (aligned > 0)
        {
            // Older builds could save a file caught growing with an AllocationSize (and FileSize)
            // out of step with its data. Size the content to cover all of them rather than fail
            // the whole load, keeping FileSize <= AllocationSize == content length as reads assume.
            // This also covers a preallocated file saved while still empty (FileSize 0, so no
            // data bytes, but AllocationSize > 0): writes within an existing allocation never
            // create content, so leaving FileData null there would silently drop them.
            node.FileInfo.AllocationSize = aligned;
            node.FileData = FileContent.CreateZeroed(aligned);

            // FillFromStream zero-pads a short read instead of throwing; a truncated image must
            // fail the load, or the next save would persist the zero-padded file as if it were
            // the real content.
            if (dataLen > 0)
            {
                var filled = node.FileData.FillFromStream(reader.BaseStream, dataLen);
                if (filled < dataLen)
                {
                    throw new InvalidDataException(
                        $"Image is truncated: file '{path}' has {filled:N0} of {dataLen:N0} bytes.");
                }
            }
        }
        else if (dataLen > 0)
        {
            // Skip data bytes for directories (should not occur in well-formed images)
            SkipBytes(reader.BaseStream, dataLen);
        }

        return (path, node);
    }

    /// <summary>
    /// Reads the node-count-prefixed node region from <paramref name="source"/>, transparently
    /// decompressing when <paramref name="compressed"/> is set — via Zstd when
    /// <paramref name="useZstd"/> is set (version 5, current), otherwise via gzip (versions 1-4,
    /// read-only). Mirrors <see cref="WriteNodeRegion"/>.
    /// </summary>
    private static FileNodeMap ReadNodeRegion(Stream source, bool compressed, bool useZstd, ulong maxNodeBytes, bool hasReparse, bool caseSensitive, Action? reportTick = null)
    {
        // leaveOpen is false for the compressed branches so disposing payloadReader disposes the
        // locally-constructed decompressing wrapper too — it owns no other references, and
        // ParallelZstd.ReadStream now owns native decompressor state that must be released.
        // source itself is always left open: it's owned by the caller, not this method.
        using var payloadReader = compressed
            ? useZstd
                ? new BinaryReader(new ParallelZstd.ReadStream(source), System.Text.Encoding.UTF8, leaveOpen: false)
                : new BinaryReader(new GZipStream(source, CompressionMode.Decompress, leaveOpen: true), System.Text.Encoding.UTF8, leaveOpen: false)
            : new BinaryReader(source, System.Text.Encoding.UTF8, leaveOpen: true);

        return ReadNodes(payloadReader, maxNodeBytes, hasReparse, caseSensitive, reportTick);
    }

    private static FileNodeMap ReadNodes(BinaryReader payloadReader, ulong maxNodeBytes, bool hasReparse, bool caseSensitive, Action? reportTick = null)
    {
        var nodeMap = new FileNodeMap(caseSensitive);
        var count = payloadReader.ReadInt32();

        // A negative count would make the loop below a silent no-op, loading a corrupt image as an
        // empty disk whose next auto-save then overwrites the recoverable file.
        if (count < 0)
        {
            throw new InvalidDataException($"Invalid node count: {count}.");
        }

        for (var i = 0; i < count; i++)
        {
            var (path, node) = ReadNode(payloadReader, maxNodeBytes, hasReparse);
            nodeMap.AddLoaded(path, node);
            reportTick?.Invoke();
        }

        DropInvalidStreams(nodeMap);
        return nodeMap;
    }

    /// <summary>
    /// Slack allowed above a disk's capacity when bounding a single node's size on load: a file's
    /// allocation is rounded up to the allocation unit, and older builds could save a file caught
    /// growing slightly out of step with the capacity check.
    /// </summary>
    private const ulong NodeSizeSlackBytes = 1UL << 30;

    /// <summary>
    /// Largest size a single node in an image of <paramref name="capacityBytes"/> may claim.
    /// </summary>
    /// <param name="capacityBytes">The capacity stored in the image header.</param>
    /// <returns>The capacity plus <see cref="NodeSizeSlackBytes"/>, saturating below <see cref="long.MaxValue"/>.</returns>
    internal static ulong MaxNodeBytesFor(ulong capacityBytes) =>
        capacityBytes >= long.MaxValue - NodeSizeSlackBytes ? long.MaxValue : capacityBytes + NodeSizeSlackBytes;

    /// <summary>
    /// Discards <paramref name="count"/> bytes from <paramref name="stream"/>, throwing if the
    /// stream ends first (works on non-seekable decompression streams).
    /// </summary>
    /// <param name="stream">The stream to skip in.</param>
    /// <param name="count">The number of bytes to discard.</param>
    private static void SkipBytes(Stream stream, long count)
    {
        var buffer = new byte[Math.Min(count, 81_920)];
        while (count > 0)
        {
            var take = (int)Math.Min(count, buffer.Length);
            stream.ReadExactly(buffer.AsSpan(0, take));
            count -= take;
        }
    }

    /// <summary>
    /// Reads exactly <paramref name="count"/> bytes of a fixed-size header field. Unlike
    /// <see cref="BinaryReader.ReadBytes"/> alone, which returns a shorter array when the stream
    /// ends early, this throws — otherwise a truncated header would hand a short salt or wrapped
    /// key to the key derivation and surface as "wrong password" instead of a damaged image.
    /// </summary>
    /// <param name="reader">The reader positioned at the field.</param>
    /// <param name="count">The exact field length in bytes.</param>
    /// <exception cref="EndOfStreamException">The stream ends before the field is complete.</exception>
    private static byte[] ReadFixedBytes(BinaryReader reader, int count)
    {
        var bytes = reader.ReadBytes(count);
        if (bytes.Length != count)
        {
            throw new EndOfStreamException("The image ends inside its header.");
        }

        return bytes;
    }

    /// <summary>
    /// Reads exactly <paramref name="payloadLength"/> bytes of a segment's payload from
    /// <paramref name="reader"/>. Unlike <see cref="BinaryReader.ReadBytes"/> alone, which returns
    /// a shorter array instead of throwing when the underlying stream ends early, this verifies
    /// the full length was read so a truncated/corrupted image fails loudly here rather than
    /// silently propagating a too-short payload alongside a stale, too-large recorded length.
    /// </summary>
    private static byte[] ReadSegmentPayload(BinaryReader reader, long payloadLength)
    {
        var payload = reader.ReadBytes(checked((int)payloadLength));
        if (payload.Length != payloadLength)
        {
            throw new EndOfStreamException("The image ends before its last segment.");
        }

        return payload;
    }

    /// <summary>
    /// Reports <paramref name="fraction"/> through <paramref name="progress"/> only if it's
    /// strictly greater than the last value reported, so concurrent callers racing on a shared
    /// <see cref="Parallel.For(int,int,Action{int})"/> loop can't make the reported progress jump
    /// backward relative to what was reported before it.
    /// </summary>
    private static void ReportMonotonic(IProgress<double>? progress, double fraction, Lock progressLock, ref double lastReportedFraction)
    {
        if (progress is null)
        {
            return;
        }

        lock (progressLock)
        {
            if (fraction > lastReportedFraction)
            {
                lastReportedFraction = fraction;
                progress.Report(fraction);
            }
        }
    }

    /// <summary>
    /// Writes a version 6 (segmented) image, grouping consecutive nodes (in the sorted order
    /// <see cref="FileNodeMap.GetAllNodes()"/> returns them) into segments whose summed allocation
    /// size is close to <paramref name="segmentTargetBytes"/>. This full rewrite still
    /// recompresses/re-encrypts every node on every call — used both as the very first save that
    /// establishes each node's <see cref="FileNode.SavedSegmentIndex"/> baseline, and as
    /// <see cref="SaveSegmentedIncremental"/>'s fallback whenever there is no compatible existing
    /// image to reuse segments from.
    /// </summary>
    private static void SaveSegmented(
        FileNodeMap nodeMap,
        ulong capacityBytes,
        string volumeLabel,
        string imagePath,
        int level,
        ImageEncryptionInfo? encryption,
        IProgress<double>? progress,
        long segmentTargetBytes)
    {
        var directory = Path.GetDirectoryName(imagePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Metadata versions are captured together with the paths: a node is written under its
        // snapshot path, so a later read could credit that stale path with a concurrent rename's
        // version and leave the rename out of every following incremental save.
        var nodes = nodeMap.GetAllNodes(out var capturedMetadataVersion);
        var totalBytes = nodeMap.GetTotalAllocated();

        // Captured per node before writing, so the post-save version bookkeeping below reflects
        // exactly the state that was actually persisted, not whatever a concurrent WinFsp write
        // might have bumped it to while this save was in flight.
        var capturedContentVersion = new ulong[nodes.Count];
        var nodeSegmentIndex = new int[nodes.Count];

        // Pass 1: decide segment boundaries by AllocationSize only (pure in-memory bookkeeping,
        // no compression yet) so segment count/order stays identical to the old sequential
        // behavior regardless of how pass 2 below is parallelized.
        var chunks = new List<List<KeyValuePair<string, FileNode>>>();
        var chunkBytes = new List<long>();
        var cursor = 0;

        while (cursor < nodes.Count)
        {
            var segmentIndex = chunks.Count;
            var chunk = new List<KeyValuePair<string, FileNode>>();
            long segmentBytes = 0;

            do
            {
                var kvp = nodes[cursor];
                capturedContentVersion[cursor] = kvp.Value.ContentVersion;
                nodeSegmentIndex[cursor] = segmentIndex;
                chunk.Add(kvp);
                segmentBytes += SegmentWeight(kvp.Key, kvp.Value);
                cursor++;
            }
            while (cursor < nodes.Count && segmentBytes < segmentTargetBytes);

            chunks.Add(chunk);
            chunkBytes.Add(segmentBytes);
        }

        ulong writtenBytes = 0;
        var progressLock = new Lock();
        var lastReportedFraction = -1.0;

        // Pass 2: compress/encrypt the segments in parallel while writing them out in order. Each
        // segment's BuildSegmentPayload call is otherwise single-threaded internally (a segment is
        // sized to produce exactly one ParallelZstd chunk), so parallelism has to come from running
        // multiple segments concurrently rather than from within one.
        var written = WriteSegmentedImage(
            imagePath, capacityBytes, volumeLabel, level, encryption,
            reuseSource: null, reused: [], chunkBytes,
            i =>
            {
                var chunk = chunks[i];
                var (payload, contentHash, nonce, tag) = BuildSegmentPayload(
                    chunk,
                    level,
                    encryption,
                    node => Interlocked.Add(ref writtenBytes, node.FileInfo.AllocationSize));
                ReportMonotonic(progress, totalBytes == 0 ? 1.0 : (double)Interlocked.Read(ref writtenBytes) / totalBytes, progressLock, ref lastReportedFraction);
                return (payload, new(chunk.Count, payload.Length, contentHash, nonce, tag));
            });
        nodeMap.SavedSegmentFingerprint = Fingerprint(written);

        // Only reached once the image has actually landed at imagePath. Record what was saved so
        // a future incremental save can tell which nodes are unchanged since this point, without
        // clobbering versions bumped by a WinFsp write that raced with this save (the CAS check
        // below).
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i].Value;
            if (node.SavedContentVersion == ulong.MaxValue || node.SavedContentVersion < capturedContentVersion[i])
            {
                node.SavedContentVersion = capturedContentVersion[i];
            }

            if (node.SavedMetadataVersion == ulong.MaxValue || node.SavedMetadataVersion < capturedMetadataVersion[i])
            {
                node.SavedMetadataVersion = capturedMetadataVersion[i];
            }

            node.SavedSegmentIndex = nodeSegmentIndex[i];
        }

        // Guaranteed final report: an empty disk (chunks.Count == 0) builds no segment above, so
        // nothing else would report 1.0.
        ReportSaved(progress, progressLock, ref lastReportedFraction);
    }

    /// <summary>
    /// Reports completion once the new image is in place. A cancellation raised by this report is
    /// ignored: the save has happened, and letting it surface would tell the caller otherwise.
    /// </summary>
    /// <param name="progress">The caller's progress reporter.</param>
    /// <param name="progressLock">Guards <paramref name="lastReportedFraction"/>.</param>
    /// <param name="lastReportedFraction">The highest fraction reported so far.</param>
    private static void ReportSaved(IProgress<double>? progress, Lock progressLock, ref double lastReportedFraction)
    {
        try
        {
            ReportMonotonic(progress, 1.0, progressLock, ref lastReportedFraction);
        }
        catch (OperationCanceledException)
        {
            // Too late to cancel.
        }
    }

    /// <summary>
    /// Writes a segmented image to a temporary file and then replaces <paramref name="imagePath"/>
    /// with it. The segment index has a fixed size per entry, so its space is reserved first and
    /// filled in once every payload is out; that way payloads are written as they are produced, and
    /// only a bounded window of them is in memory instead of the whole compressed image.
    /// </summary>
    /// <param name="imagePath">The image to replace.</param>
    /// <param name="capacityBytes">Capacity for the header.</param>
    /// <param name="volumeLabel">Volume label for the header.</param>
    /// <param name="level">Compression level for the header.</param>
    /// <param name="encryption">Key and password, or <see langword="null"/> for a plain image.</param>
    /// <param name="reuseSource">
    /// The old image that <paramref name="reused"/> payloads are copied from; closed before the
    /// replacement, since Windows refuses to replace a file with an open handle.
    /// </param>
    /// <param name="reused">Segments copied unchanged, written first, with their offset in the source.</param>
    /// <param name="newSegmentBytes">The content size of each segment to build.</param>
    /// <param name="buildSegment">
    /// Builds the segment of the given index; called concurrently on pool threads, at most
    /// <see cref="SaveParallelism.Max"/> at a time and within <see cref="MaxInFlightSegmentBytes"/>.
    /// </param>
    /// <returns>The index entries of the image written, in file order.</returns>
    private static SegmentIndexEntry[] WriteSegmentedImage(
        string imagePath,
        ulong capacityBytes,
        string volumeLabel,
        int level,
        ImageEncryptionInfo? encryption,
        Stream? reuseSource,
        IReadOnlyList<(SegmentIndexEntry Entry, long PayloadOffset)> reused,
        IReadOnlyList<long> newSegmentBytes,
        Func<int, (byte[] Payload, SegmentIndexEntry Entry)> buildSegment)
    {
        var entries = new SegmentIndexEntry[reused.Count + newSegmentBytes.Count];
        var tempPath = imagePath + ".tmp";
        try
        {
            using (var stream = new FileStream(tempPath, new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                BufferSize = FileStreamBufferSize,
            }))
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(Magic);
                writer.Write(ReparseVersion);
                writer.Write((byte)level);
                writer.Write((byte)(encryption is not null ? 1 : 0));
                writer.Write(LayoutSegmented);
                writer.Write(capacityBytes);
                writer.Write(volumeLabel);

                if (encryption is { } enc)
                {
                    var salt = RandomNumberGenerator.GetBytes(SaltSize);
                    var wrappedCek = WrapCek(enc.Cek, enc.Password, salt, Pbkdf2Iterations, out var wrapNonce, out var wrapTag);
                    writer.Write(salt);
                    writer.Write(Pbkdf2Iterations);
                    writer.Write(wrapNonce);
                    writer.Write(wrapTag);
                    writer.Write(wrappedCek);
                }

                writer.Write(entries.Length);
                writer.Flush();
                var indexOffset = stream.Position;
                writer.Write(new byte[entries.Length * SegmentIndexEntrySize(encryption is not null)]);
                writer.Flush();

                var count = 0;
                foreach (var (entry, payloadOffset) in reused)
                {
                    reuseSource!.Position = payloadOffset;
                    CopyExactly(reuseSource, stream, entry.PayloadLength);
                    entries[count++] = entry;
                }

                var window = SaveParallelism.Max;
                var pending = new Queue<(Task<(byte[] Payload, SegmentIndexEntry Entry)> Build, long Bytes)>();
                var pendingBytes = 0L;

                void WriteNext()
                {
                    var (build, bytes) = pending.Dequeue();
                    var (payload, entry) = build.GetAwaiter().GetResult();
                    stream.Write(payload);
                    entries[count++] = entry;
                    pendingBytes -= bytes;
                }

                try
                {
                    for (var i = 0; i < newSegmentBytes.Count; i++)
                    {
                        while (MustDrainBeforeNextSegment(pending.Count, window, pendingBytes, newSegmentBytes[i]))
                        {
                            WriteNext();
                        }

                        var index = i;
                        var build = Task.Run(() =>
                        {
                            using var lowPriority = SaveParallelism.EnterWorker();
                            return buildSegment(index);
                        });
                        pending.Enqueue((build, newSegmentBytes[i]));
                        pendingBytes += newSegmentBytes[i];
                    }

                    while (pending.Count > 0)
                    {
                        WriteNext();
                    }
                }
                finally
                {
                    // Only non-empty after a failure: let the builds in flight finish before it
                    // surfaces, so none still reads the disk or reports progress afterwards.
                    foreach (var (build, _) in pending)
                    {
                        try
                        {
                            build.GetAwaiter().GetResult();
                        }
                        catch
                        {
                            // The first failure is the one being reported.
                        }
                    }
                }

                stream.Position = indexOffset;
                foreach (var entry in entries)
                {
                    writer.Write(entry.NodeCount);
                    writer.Write(entry.PayloadLength);
                    writer.Write(entry.ContentHash);
                    if (encryption is not null)
                    {
                        writer.Write(entry.Nonce!);
                        writer.Write(entry.Tag!);
                    }
                }

                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            reuseSource?.Dispose();
            File.Move(tempPath, imagePath, overwrite: true);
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

        return entries;
    }

    /// <summary>
    /// The size of one entry of the segment index.
    /// </summary>
    /// <param name="isEncrypted">Whether entries carry a nonce and tag.</param>
    /// <returns>The size in bytes.</returns>
    private static int SegmentIndexEntrySize(bool isEncrypted) =>
        sizeof(int) + sizeof(long) + Sha256Size + (isEncrypted ? NonceSize + TagSize : 0);

    /// <summary>
    /// Identifies the payloads of a segmented image by its index. Two images agree only if their
    /// segments hold the same bytes under the same key, which is what reusing a segment relies on.
    /// </summary>
    /// <param name="entries">The index entries in file order.</param>
    /// <returns>A SHA-256 over the entries.</returns>
    private static byte[] Fingerprint(IReadOnlyList<SegmentIndexEntry> entries)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> sizes = stackalloc byte[sizeof(int) + sizeof(long)];
        foreach (var entry in entries)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(sizes, entry.NodeCount);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(sizes[sizeof(int)..], entry.PayloadLength);
            hash.AppendData(sizes);
            hash.AppendData(entry.ContentHash);
            hash.AppendData(entry.Nonce ?? []);
            hash.AppendData(entry.Tag ?? []);
        }

        return hash.GetHashAndReset();
    }

    /// <summary>
    /// Copies exactly <paramref name="count"/> bytes from <paramref name="source"/>'s current
    /// position to <paramref name="destination"/> through a pooled buffer, so a reused segment is
    /// never held in memory whole. Fails loudly if the source ends early, so a truncated old image
    /// can't silently produce a new image with a short segment.
    /// </summary>
    /// <param name="source">The stream to read from, positioned at the first byte to copy.</param>
    /// <param name="destination">The stream to append to.</param>
    /// <param name="count">The number of bytes to copy.</param>
    /// <exception cref="EndOfStreamException">The source has fewer than <paramref name="count"/> bytes left.</exception>
    private static void CopyExactly(Stream source, Stream destination, long count)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            while (count > 0)
            {
                var chunk = (int)Math.Min(count, buffer.Length);
                var read = source.Read(buffer, 0, chunk);
                if (read == 0)
                {
                    throw new EndOfStreamException("The image ends before its last segment.");
                }

                destination.Write(buffer, 0, read);
                count -= read;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Approximate size a node contributes to its segment when deciding segment boundaries: its
    /// allocation size plus a fixed per-node metadata cost and its path. Counting only the
    /// allocation size would let directories and empty files (size 0) pile up in one segment that
    /// grows without bound, which an in-memory segment buffer cannot hold past 2 GB.
    /// </summary>
    /// <param name="path">The node's full path.</param>
    /// <param name="node">The node.</param>
    /// <returns>The node's weight in bytes.</returns>
    private static long SegmentWeight(string path, FileNode node) =>
        (long)node.FileInfo.AllocationSize + SegmentNodeOverheadBytes + (path.Length * 2L);

    /// <summary>
    /// Fixed per-node metadata cost (attributes, timestamps, sizes, security descriptor header)
    /// counted by <see cref="SegmentWeight"/>.
    /// </summary>
    private const long SegmentNodeOverheadBytes = 256;

    private static void SaveSegmentedIncremental(
        FileNodeMap nodeMap,
        ulong capacityBytes,
        string volumeLabel,
        string imagePath,
        int level,
        ImageEncryptionInfo? encryption,
        IProgress<double>? progress,
        long segmentTargetBytes)
    {
        var isEncrypted = encryption is not null;

        if (!TryOpenOldSegmentIndex(imagePath, level, isEncrypted, out var oldStream, out var oldReader, out var oldSegments))
        {
            SaveSegmented(nodeMap, capacityBytes, volumeLabel, imagePath, level, encryption, progress,
                segmentTargetBytes);
            return;
        }

        // The node bookkeeping describes one particular file. Another one at the same path (a
        // restored backup, a sync tool's copy) may match in every setting and still hold other
        // content or another key in its segments.
        if (nodeMap.SavedSegmentFingerprint is not { } fingerprint || !fingerprint.AsSpan().SequenceEqual(Fingerprint(oldSegments)))
        {
            Logger.LogWarning(
                "Existing image '{ImagePath}' is not the one last saved or loaded; rewriting it in full.",
                imagePath);
            oldReader.Dispose();
            oldStream.Dispose();
            SaveSegmented(nodeMap, capacityBytes, volumeLabel, imagePath, level, encryption, progress,
                segmentTargetBytes);
            return;
        }

        {
            // Metadata versions captured with the paths, for the same reason as in SaveSegmented.
            var nodes = nodeMap.GetAllNodes(out var capturedMetadataVersion);

            // Group each live node's array position by the segment it belonged to as of the last
            // save. Positions whose node was never saved (or whose recorded segment no longer
            // exists in the old image) go straight into the rewrite pool.
            var byOldSegment = new Dictionary<int, List<int>>();
            var poolPositions = new List<int>();

            for (var pos = 0; pos < nodes.Count; pos++)
            {
                var savedSegment = nodes[pos].Value.SavedSegmentIndex;
                if (savedSegment < 0 || savedSegment >= oldSegments.Length)
                {
                    // savedSegment < 0 is the ordinary case: the node has never been through a
                    // segmented save. savedSegment >= oldSegments.Length should not happen — it
                    // would mean SavedSegmentIndex bookkeeping elsewhere pointed a node at a
                    // segment that doesn't exist in the image we just read — so flag that case
                    // specifically rather than silently folding it into "never saved".
                    System.Diagnostics.Debug.Assert(
                        savedSegment < 0,
                        $"Node '{nodes[pos].Key}' has SavedSegmentIndex {savedSegment}, out of range for " +
                        $"{oldSegments.Length} segment(s) in the existing image — SavedSegmentIndex bookkeeping bug?");

                    poolPositions.Add(pos);
                    continue;
                }

                if (!byOldSegment.TryGetValue(savedSegment, out var members))
                {
                    byOldSegment[savedSegment] = members = [];
                }

                members.Add(pos);
            }

            // A segment is reusable only if every node it originally held is still present
            // (matching node count rules out removals) and none of them changed (content or
            // metadata) since that save. Anything else — including the still-clean members of a
            // segment disqualified by one dirty sibling — goes into the rewrite pool, since reuse
            // only works at whole-segment granularity.
            var reusable = new bool[oldSegments.Length];
            for (var i = 0; i < oldSegments.Length; i++)
            {
                if (!byOldSegment.TryGetValue(i, out var members))
                {
                    // Every node that was in this segment is gone (all removed, or the whole
                    // segment shrank to nothing) — nothing to reuse or rewrite for it.
                    reusable[i] = false;
                    continue;
                }

                if (members.Count != oldSegments[i].NodeCount)
                {
                    // At least one member of this segment was removed since the last save. Its
                    // surviving members can't be reused as part of it (the old bytes cover a node
                    // that's gone) but they still need to be written somewhere.
                    reusable[i] = false;
                    poolPositions.AddRange(members);
                    continue;
                }

                var clean = true;
                foreach (var pos in members)
                {
                    var node = nodes[pos].Value;
                    if (node.ContentVersion != node.SavedContentVersion || node.MetadataVersion != node.SavedMetadataVersion)
                    {
                        clean = false;
                        break;
                    }
                }

                reusable[i] = clean;
                if (!clean)
                {
                    poolPositions.AddRange(members);
                }
            }

            var totalBytes = nodeMap.GetTotalAllocated();
            ulong writtenBytes = 0;
            var progressLock = new Lock();
            var lastReportedFraction = -1.0;

            // Single sequential pass over the old image's segment payload region: copy the bytes of
            // reusable segments, seek past (never buffer) the rest. Segment order in the file
            // matches oldSegments' order, so no random access is needed. Guarded by try/finally so
            // a corrupted/truncated old image (bad PayloadLength, premature EOF) still closes the
            // handle instead of leaking it on the way out. Reused segments are typically the bulk
            // of a large image's bytes, so progress is reported here too — otherwise a save where
            // most/everything is reused would sit at 0% through this whole pass and then jump
            // straight to done.
            // The old image stays open until its reusable payloads have been copied into the temp
            // file below (streamed, never held in memory: they are typically most of the image).
            // The guards close it on every exit path; it is also closed explicitly before the
            // File.Move, since Windows refuses to replace a file over an open handle to it (even a
            // shared-read one). Disposing twice is harmless.
            using var oldStreamGuard = oldStream;
            using var oldReaderGuard = oldReader;

            var reusedSegments = new List<(SegmentIndexEntry Entry, long PayloadOffset)>();
            var reusedOldIndexes = new List<int>();
            var oldPayloadOffset = oldStream.Position;
            for (var i = 0; i < oldSegments.Length; i++)
            {
                var entry = oldSegments[i];
                if (reusable[i])
                {
                    reusedSegments.Add((entry, oldPayloadOffset));
                    reusedOldIndexes.Add(i);

                    foreach (var pos in byOldSegment[i])
                    {
                        writtenBytes += nodes[pos].Value.FileInfo.AllocationSize;
                    }

                    ReportMonotonic(progress, totalBytes == 0 ? 1.0 : (double)writtenBytes / totalBytes, progressLock, ref lastReportedFraction);
                }

                oldPayloadOffset += entry.PayloadLength;
            }

            poolPositions.Sort();

            var capturedContentVersion = new ulong[nodes.Count];

            // Pass 1: decide rewrite-pool segment boundaries only (pure in-memory bookkeeping),
            // same rationale as SaveSegmented above.
            var poolChunks = new List<List<int>>();
            var poolChunkBytes = new List<long>();
            var cursor = 0;

            while (cursor < poolPositions.Count)
            {
                var chunkPositions = new List<int>();
                long segmentBytes = 0;

                do
                {
                    var pos = poolPositions[cursor];
                    var node = nodes[pos].Value;
                    capturedContentVersion[pos] = node.ContentVersion;
                    chunkPositions.Add(pos);
                    segmentBytes += SegmentWeight(nodes[pos].Key, node);
                    cursor++;
                }
                while (cursor < poolPositions.Count && segmentBytes < segmentTargetBytes);

                poolChunks.Add(chunkPositions);
                poolChunkBytes.Add(segmentBytes);
            }

            // Pass 2: copy the reused segments, then compress/encrypt the rewrite-pool segments
            // in parallel while writing them out — see SaveSegmented for why parallelism must be at
            // segment granularity.
            var writtenEntries = WriteSegmentedImage(
                imagePath, capacityBytes, volumeLabel, level, encryption,
                oldStream, reusedSegments, poolChunkBytes,
                i =>
                {
                    var chunkPositions = poolChunks[i];
                    var (payload, contentHash, nonce, tag) = BuildSegmentPayload(
                        chunkPositions.Select(pos => nodes[pos]),
                        level,
                        encryption,
                        node => Interlocked.Add(ref writtenBytes, node.FileInfo.AllocationSize));
                    ReportMonotonic(progress, totalBytes == 0 ? 1.0 : (double)Interlocked.Read(ref writtenBytes) / totalBytes, progressLock, ref lastReportedFraction);
                    return (payload, new(chunkPositions.Count, payload.Length, contentHash, nonce, tag));
                });
            nodeMap.SavedSegmentFingerprint = Fingerprint(writtenEntries);

            // Reused-segment members are left untouched: their SavedContentVersion/
            // SavedMetadataVersion already match what was just persisted (that equality was the
            // reuse criterion above), and touching them here could wrongly launder a mutation that
            // raced in after the criterion was checked but before this point — the bytes actually
            // on disk for that node are still the pre-race ones. Only the segment index they now
            // live at needs updating.
            var finalSegmentIndex = 0;
            foreach (var oldIndex in reusedOldIndexes)
            {
                foreach (var pos in byOldSegment[oldIndex])
                {
                    nodes[pos].Value.SavedSegmentIndex = finalSegmentIndex;
                }

                finalSegmentIndex++;
            }

            foreach (var chunkPositions in poolChunks)
            {
                foreach (var pos in chunkPositions)
                {
                    var node = nodes[pos].Value;
                    if (node.SavedContentVersion == ulong.MaxValue || node.SavedContentVersion < capturedContentVersion[pos])
                    {
                        node.SavedContentVersion = capturedContentVersion[pos];
                    }

                    if (node.SavedMetadataVersion == ulong.MaxValue || node.SavedMetadataVersion < capturedMetadataVersion[pos])
                    {
                        node.SavedMetadataVersion = capturedMetadataVersion[pos];
                    }

                    node.SavedSegmentIndex = finalSegmentIndex;
                }

                finalSegmentIndex++;
            }

            // Guaranteed final report: if every segment was reused (poolChunks empty) or the image
            // is empty (totalBytes == 0), nothing above may have reported 1.0 yet.
            ReportSaved(progress, progressLock, ref lastReportedFraction);
        }
    }

    /// <summary>
    /// Returns whether <paramref name="entries"/> describe exactly the
    /// <paramref name="payloadRegionBytes"/> bytes that follow the segment index: every node count
    /// and payload length non-negative, every payload small enough for
    /// <see cref="ReadSegmentPayload"/>, and the payload lengths summing to the region's size. The
    /// writer never appends anything after the last payload, so any mismatch means the image was
    /// truncated or damaged.
    /// </summary>
    private static bool SegmentIndexMatchesPayloadRegion(SegmentIndexEntry[] entries, long payloadRegionBytes)
    {
        var total = 0L;
        foreach (var entry in entries)
        {
            if (entry.NodeCount < 0 || entry.PayloadLength < 0 || entry.PayloadLength > int.MaxValue)
            {
                return false;
            }

            total += entry.PayloadLength;
            if (total > payloadRegionBytes)
            {
                return false;
            }
        }

        return total == payloadRegionBytes;
    }

    /// <summary>
    /// Opens <paramref name="imagePath"/> and reads through its header and segment index, iff it is
    /// a version 6 image whose compression level and encryption state match the current save
    /// request. Positioned at the start of the segment payload region on success. Never reads or
    /// requires a password — reusable segments are copied as opaque bytes, never decrypted.
    /// </summary>
    private static bool TryOpenOldSegmentIndex(
        string imagePath,
        int level,
        bool isEncrypted,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FileStream? stream,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BinaryReader? reader,
        out SegmentIndexEntry[] segments)
    {
        stream = null;
        reader = null;
        segments = [];

        if (!File.Exists(imagePath))
        {
            return false;
        }

        FileStream? candidateStream = null;
        try
        {
            candidateStream = new(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var candidateReader = new BinaryReader(candidateStream, System.Text.Encoding.UTF8, leaveOpen: true);

            var magic = candidateReader.ReadBytes(4);
            if (!magic.SequenceEqual(Magic))
            {
                candidateStream.Dispose();
                return false;
            }

            var version = candidateReader.ReadInt32();
            if (version != ReparseVersion)
            {
                candidateStream.Dispose();
                return false;
            }

            var oldLevel = (int)candidateReader.ReadByte();
            var oldIsEncrypted = candidateReader.ReadByte() != 0;
            if (oldLevel != level || oldIsEncrypted != isEncrypted || candidateReader.ReadByte() != LayoutSegmented)
            {
                candidateStream.Dispose();
                return false;
            }

            candidateReader.ReadUInt64(); // capacity — always rewritten fresh, not compared
            candidateReader.ReadString(); // volume label — always rewritten fresh, not compared

            if (isEncrypted)
            {
                // Key-wrap fields are rewritten fresh on every save (new salt/wrap-nonce), so their
                // values are irrelevant here — only their fixed byte length matters, to reach the
                // segment index. Reused segments' ciphertext stays valid regardless, since it was
                // never wrapped by these fields — only the content-encryption key (assumed, by
                // caller contract, to be the same key across saves once encryption is enabled) was
                // ever used to encrypt segment payloads.
                SkipKeyWrapFields(candidateReader);
            }

            if (TryReadSegmentIndex(candidateReader, isEncrypted) is not { } entries)
            {
                // A truncated (or otherwise damaged) old image: reusing it would fail mid-copy on
                // every save, forever, since the file never gets replaced. A full rewrite from
                // the in-memory tree replaces it instead.
                Logger.LogWarning(
                    "Existing image '{ImagePath}' has a segment index inconsistent with its size; rewriting it in full.",
                    imagePath);
                candidateStream.Dispose();
                return false;
            }

            stream = candidateStream;
            reader = candidateReader;
            segments = entries;
            return true;
        }
        catch
        {
            candidateStream?.Dispose();
            return false;
        }
    }

    /// <summary>
    /// Advances <paramref name="reader"/> past the key-wrap fields of an encrypted image header
    /// (salt, PBKDF2 iteration count, wrap nonce, wrap tag and wrapped key), which sit between the
    /// volume label and the segment index.
    /// </summary>
    /// <param name="reader">The reader positioned at the salt.</param>
    private static void SkipKeyWrapFields(BinaryReader reader)
    {
        reader.ReadBytes(SaltSize);
        reader.ReadInt32();
        reader.ReadBytes(NonceSize);
        reader.ReadBytes(TagSize);
        reader.ReadBytes(CekSize);
    }

    /// <summary>
    /// Reads a version 6 image's segment index, starting at its segment count, and checks it
    /// against the rest of the file before anything trusts it. The count is bounded by the bytes
    /// left before any array is sized from it, so a damaged or crafted count can't trigger a huge
    /// allocation; the entries must then describe exactly the payload region that follows (see
    /// <see cref="SegmentIndexMatchesPayloadRegion"/>).
    /// </summary>
    /// <param name="reader">
    /// Reader over a seekable image stream, positioned at the segment count. Left at the start of
    /// the payload region when the index is valid.
    /// </param>
    /// <param name="isEncrypted">Whether the entries carry a nonce and tag.</param>
    /// <returns>The entries, or <see langword="null"/> if the index doesn't fit the file.</returns>
    /// <exception cref="EndOfStreamException">The file ends before the segment count.</exception>
    private static SegmentIndexEntry[]? TryReadSegmentIndex(BinaryReader reader, bool isEncrypted)
    {
        var stream = reader.BaseStream;
        var segmentCount = reader.ReadInt32();
        var entrySize = SegmentIndexEntrySize(isEncrypted);
        if (segmentCount < 0 || segmentCount > (stream.Length - stream.Position) / entrySize)
        {
            return null;
        }

        var entries = new SegmentIndexEntry[segmentCount];
        for (var i = 0; i < segmentCount; i++)
        {
            var nodeCount = reader.ReadInt32();
            var payloadLength = reader.ReadInt64();
            var contentHash = ReadFixedBytes(reader, Sha256Size);
            byte[]? nonce = null;
            byte[]? tag = null;
            if (isEncrypted)
            {
                nonce = ReadFixedBytes(reader, NonceSize);
                tag = ReadFixedBytes(reader, TagSize);
            }

            entries[i] = new(nodeCount, payloadLength, contentHash, nonce, tag);
        }

        return SegmentIndexMatchesPayloadRegion(entries, stream.Length - stream.Position) ? entries : null;
    }

    /// <summary>
    /// Derives the key-encryption key from <paramref name="password"/> and unwraps the image's
    /// content-encryption key with it.
    /// </summary>
    /// <param name="wrappedCek">The wrapped CEK from the image header.</param>
    /// <param name="password">The password the user supplied.</param>
    /// <param name="salt">The PBKDF2 salt from the image header.</param>
    /// <param name="iterations">The PBKDF2 iteration count from the image header.</param>
    /// <param name="nonce">The key-wrap nonce from the image header.</param>
    /// <param name="tag">The key-wrap authentication tag from the image header.</param>
    /// <returns>The unwrapped CEK.</returns>
    /// <exception cref="InvalidDataException">
    /// <paramref name="iterations"/> is outside 1..<see cref="MaxPbkdf2Iterations"/>.
    /// </exception>
    /// <exception cref="ImagePasswordIncorrectException">The password doesn't unwrap the CEK.</exception>
    private static byte[] UnwrapCek(
            byte[] wrappedCek,
            string password,
            byte[] salt,
            int iterations,
            byte[] nonce,
            byte[] tag)
    {
        if (iterations is < 1 or > MaxPbkdf2Iterations)
        {
            throw new InvalidDataException(
                $"The image's key-derivation iteration count ({iterations}) is out of range; the image is corrupted.");
        }

        var kek = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, CekSize);
        try
        {
            var cek = new byte[wrappedCek.Length];
            try
            {
                using var aesGcm = new AesGcm(kek, TagSize);
                aesGcm.Decrypt(nonce, wrappedCek, tag, cek);
            }
            catch (CryptographicException)
            {
                throw new ImagePasswordIncorrectException();
            }

            return cek;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    /// <summary>
    /// Derives the key-encryption key from <paramref name="password"/> and wraps
    /// <paramref name="cek"/> with it.
    /// </summary>
    /// <param name="cek">The content-encryption key to wrap.</param>
    /// <param name="password">The password to derive the wrapping key from.</param>
    /// <param name="salt">The PBKDF2 salt.</param>
    /// <param name="iterations">The PBKDF2 iteration count.</param>
    /// <param name="nonce">Receives the random key-wrap nonce.</param>
    /// <param name="tag">Receives the key-wrap authentication tag.</param>
    /// <returns>The wrapped CEK.</returns>
    private static byte[] WrapCek(
            byte[] cek,
            string password,
            byte[] salt,
            int iterations,
            out byte[] nonce,
            out byte[] tag)
    {
        var kek = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, CekSize);
        try
        {
            nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var wrapped = new byte[cek.Length];
            var localTag = new byte[TagSize];
            using (var aesGcm = new AesGcm(kek, TagSize))
            {
                aesGcm.Encrypt(nonce, cek, wrapped, localTag);
            }

            tag = localTag;
            return wrapped;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    private static void WriteNode(BinaryWriter writer, string path, FileNode node, bool includeReparse)
    {
        // The disk stays mounted while it's saved, so capture the node's metadata and content
        // reference once (Overwrite can swap FileData, a write can resize it) and record sizes
        // describing exactly the bytes stored below. Otherwise a file growing mid-save records an
        // AllocationSize smaller than its data, and the image fails to load. CopyTo writes exactly
        // the prefixed length even if the content shrinks meanwhile.
        var info = node.FileInfo;
        var data = node.IsDirectory ? null : node.FileData;
        var length = data is null ? 0UL : Math.Min(info.FileSize, (ulong)data.Length);

        if (!node.IsDirectory)
        {
            info.FileSize = length;
            info.AllocationSize = Math.Max(info.AllocationSize, FileNode.AlignToAllocationUnit(length));
        }

        NodeMetadataIO.WriteMetadata(writer, path, info, node.FileSecurity, includeReparse, node.ReparseData);
        writer.Write((long)length);

        if (length > 0)
        {
            data!.CopyTo(writer.BaseStream, (long)length);
        }
    }

    /// <summary>
    /// Writes the node-count-prefixed node region for <paramref name="nodeMap"/> directly into
    /// <paramref name="target"/>, Zstd-compressing on the fly (in parallel across chunks, see
    /// <see cref="ParallelZstd"/>) when <paramref name="compress"/> is set. Never materializes the
    /// whole region as a single in-memory buffer, so disk content of any size can be saved
    /// regardless of the ~2 GB limit on <see cref="MemoryStream"/>/managed arrays. The
    /// <see cref="ParallelZstd.WriteStream"/> (when used) is explicitly disposed here — rather than
    /// relying on <see cref="BinaryWriter"/>'s own disposal with <c>leaveOpen: true</c>, which
    /// would skip it — so every outstanding chunk is compressed and flushed before
    /// <paramref name="target"/> is used for anything else.
    /// </summary>
    private static void WriteNodeRegion(
        Stream target,
        bool compress,
        int level,
        FileNodeMap nodeMap,
        bool includeReparse,
        IProgress<double>? progress)
    {
        var payloadStream = compress
            ? new ParallelZstd.WriteStream(target, level)
            : target;
        var succeeded = false;

        try
        {
            using var payloadWriter = new BinaryWriter(payloadStream, System.Text.Encoding.UTF8, leaveOpen: true);

            // The caller checked beforehand whether the disk has links and so whether this writes
            // version 7 records. A link created after that check (the disk stays mounted while it
            // saves) can't be stored in a version 5 record and is left out rather than written as a
            // broken plain file; the next save sees it and writes version 7.
            var allNodes = nodeMap.GetAllNodes();
            var nodes = includeReparse ? allNodes : allNodes.Where(kvp => kvp.Value.ReparseData is null).ToList();
            if (nodes.Count != allNodes.Count)
            {
                Logger.LogWarning(
                    "Skipped {Count} symbolic link(s)/junction(s) created while a version {Version} image was being written.",
                    allNodes.Count - nodes.Count,
                    Version);
            }

            payloadWriter.Write(nodes.Count);

            var totalBytes = nodeMap.GetTotalAllocated();

            if (nodes.Count == 0 || totalBytes == 0)
            {
                // Nothing to weight progress by (e.g. all-empty-directories case) — fall back to
                // a simple per-node fraction so progress still reaches 1.0 deterministically.
                var written = 0;
                var throttle = new ProgressThrottle();
                foreach (var kvp in nodes)
                {
                    WriteNode(payloadWriter, kvp.Key, kvp.Value, includeReparse);
                    written++;
                    throttle.Report(progress, (double)written / nodes.Count);
                }

                if (nodes.Count == 0)
                {
                    progress?.Report(1.0);
                }
            }
            else
            {
                ulong writtenBytes = 0;
                var throttle = new ProgressThrottle();
                foreach (var kvp in nodes)
                {
                    WriteNode(payloadWriter, kvp.Key, kvp.Value, includeReparse);
                    writtenBytes += kvp.Value.FileInfo.AllocationSize;
                    throttle.Report(progress, (double)writtenBytes / totalBytes);
                }

                // The sizes summed above can differ from the total read earlier (the disk stays
                // mounted), so the last throttled fraction may fall short of 1.0.
                progress?.Report(1.0);
            }

            payloadWriter.Flush();
            succeeded = true;
        }
        finally
        {
            if (compress)
            {
                // Disposing a compressing stream would otherwise finish compressing and writing
                // everything queued so far even though this save has already failed.
                if (!succeeded && payloadStream is ParallelZstd.WriteStream zstdStream)
                {
                    zstdStream.Abort();
                }

                payloadStream.Dispose();
            }
        }
    }

    private readonly record struct SegmentIndexEntry(
        int NodeCount,
        long PayloadLength,
        byte[] ContentHash,
        byte[]? Nonce,
        byte[]? Tag);
}
