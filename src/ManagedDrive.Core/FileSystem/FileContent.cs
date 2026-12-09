using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace ManagedDrive.Core.FileSystem;

/// <summary>
/// Growable in-memory backing store for a single file's content, implemented as a list of
/// fixed-size chunks rather than one contiguous <c>byte[]</c>.
/// <para>
/// This layout has two purposes. First, growing a file appends chunks instead of reallocating
/// and copying the whole buffer, so a streaming write no longer degrades to O(n²) copying.
/// Second, every chunk is <see cref="ChunkSize"/> bytes — deliberately below the 85 000-byte
/// large-object-heap threshold — so even a multi-gigabyte file never places a single large
/// object on the LOH, avoiding LOH fragmentation and the associated GC pressure.
/// </para>
/// <para>
/// Chunks are plain <c>new byte[]</c> allocations (not pooled). Pooling via
/// <c>ArrayPool&lt;byte&gt;</c> would trade GC work for buffer-lifetime hazards (double-return,
/// use-after-return) and would require explicitly zeroing rented memory to avoid leaking a
/// previous tenant's bytes to callers. Plain allocations sidestep all of that while still
/// meeting both goals above, since <see cref="ChunkSize"/>-sized arrays stay in gen0.
/// </para>
/// <para>
/// Reads of one file can arrive on several driver threads at once, and the periodic image save
/// (<c>DiskImageSerializer</c>) and archive export read a node's content from a background thread
/// while that same file may still be open for writes. Everything that changes the chunk list or a
/// chunk's bytes therefore runs under <see cref="EnterExclusive"/>, so no reader observes a chunk
/// list mid-resize or a half-applied write.
/// </para>
/// <para>
/// <see cref="ReadTo"/> does not copy under <see cref="_lock"/>: it only registers itself under
/// the lock (<see cref="EnterRead"/>) and copies outside it, so reads of one file run in parallel.
/// <see cref="EnterExclusive"/> waits for those registered reads to finish. Members that only
/// inspect the content just take <see cref="_lock"/>, which keeps mutations out but not
/// <see cref="ReadTo"/>.
/// </para>
/// </summary>
public sealed class FileContent
{
    /// <summary>
    /// Size of each backing chunk, in bytes. Kept just under the 85 000-byte large-object-heap
    /// threshold so no chunk is ever allocated on the LOH.
    /// </summary>
    public const int ChunkSize = 64 * 1024;

    /// <summary>
    /// Shared, never-mutated all-zero buffer used to satisfy reads of a sparse (<c>null</c>)
    /// chunk without allocating. Safe to share across every <see cref="FileContent"/> instance
    /// since read paths only ever copy out of it.
    /// </summary>
    private static readonly byte[] ZeroChunk = new byte[ChunkSize];

    // Invariant: every chunk except the last is exactly ChunkSize bytes once materialized. The
    // last chunk is right-sized (a power of two, capped at ChunkSize) to just cover the file's
    // remaining bytes, so a small file doesn't pay a full 64 KiB chunk. Only its capacity may
    // exceed its used portion; a shrink leaves the last chunk's capacity in place rather than
    // reallocating it. Growing an already-materialized terminal chunk doubles its capacity only
    // while it's chunk 0; past that the file is evidently being appended to, so it jumps straight
    // to ChunkSize — otherwise every chunk of a streaming append would be reallocated and copied
    // through each power of two on its way to 64 KiB, allocating roughly twice the file's size.
    //
    // A chunk entry is null until the first write lands inside it — growth (CreateZeroed/Resize)
    // never allocates a backing array up front, since the whole point of growing is to expose
    // more zero bytes, and a null entry already reads as zero via ZeroChunk. This is what lets a
    // freshly created or freshly extended file cost near-zero real memory until something is
    // actually written into it.
    private readonly List<byte[]?> _chunks = [];

    /// <summary>
    /// Guards <see cref="_chunks"/> and <see cref="_length"/>. A mutation must enter it through
    /// <see cref="EnterExclusive"/>, never directly. Holding it does not exclude
    /// <see cref="ReadTo"/>, which reads both outside the lock as a registered read.
    /// </summary>
    private readonly Lock _lock = new();

    /// <summary>
    /// Number of reads currently copying outside <see cref="_lock"/>. Raised only while holding
    /// the lock and lowered without it.
    /// </summary>
    private int _activeReaders;

    /// <summary>
    /// Test hook: called by <see cref="ReadTo"/> once its read is registered and before it copies,
    /// so a test can hold a real read in progress. Static so it adds nothing to each file's size;
    /// <c>null</c> outside tests.
    /// </summary>
    internal static Action<FileContent>? ReadRegistered;

    private long _length;

    private FileContent()
    {
    }

    /// <summary>
    /// Gets the logical length of the content in bytes. This mirrors the node's aligned
    /// <see cref="Fsp.Interop.FileInfo.AllocationSize"/>; the valid data range is a prefix of it.
    /// </summary>
    public long Length => _length;

    /// <summary>
    /// Gets the total number of bytes actually allocated across all materialized (non-sparse)
    /// chunks. Test/diagnostic hook used to guard against over-allocation of small files and to
    /// confirm sparse chunks aren't materialized unnecessarily.
    /// </summary>
    internal long BackingByteCount
    {
        get
        {
            lock (_lock)
            {
                long total = 0;
                foreach (var chunk in _chunks)
                {
                    total += chunk?.Length ?? 0;
                }

                return total;
            }
        }
    }

    /// <summary>
    /// Creates a zero-filled content buffer of the given (already allocation-aligned) length.
    /// </summary>
    /// <param name="alignedLength">The logical length in bytes.</param>
    /// <returns>
    /// A new <see cref="FileContent"/> whose entire range reads as zero.
    /// </returns>
    public static FileContent CreateZeroed(ulong alignedLength)
    {
        var content = new FileContent();
        content.Resize(alignedLength);
        return content;
    }

    /// <summary>
    /// Creates a content buffer of <paramref name="alignedLength"/> bytes whose leading
    /// <paramref name="data"/>.Length bytes are copied from <paramref name="data"/> and whose
    /// remaining bytes are zero.
    /// </summary>
    /// <param name="data">The leading bytes to copy in. Must not exceed <paramref name="alignedLength"/>.</param>
    /// <param name="alignedLength">The logical length in bytes.</param>
    /// <returns>
    /// A new <see cref="FileContent"/> pre-filled with <paramref name="data"/>.
    /// </returns>
    public static FileContent FromSpan(ReadOnlySpan<byte> data, ulong alignedLength)
    {
        var content = CreateZeroed(alignedLength);
        content.WriteManaged(0, data);
        return content;
    }

    /// <summary>
    /// Resizes the content to <paramref name="alignedLength"/> bytes. Growing exposes zero-filled
    /// bytes in the range <c>[oldLength, newLength)</c> (regardless of any data left behind by an
    /// earlier shrink); shrinking discards trailing chunks.
    /// </summary>
    /// <param name="alignedLength">The new logical length in bytes.</param>
    public void Resize(ulong alignedLength)
    {
        using (EnterExclusive())
        {
            ResizeCore(alignedLength);
        }
    }

    /// <summary>
    /// <see cref="Resize"/>, but first charges the backing memory the resize would really
    /// allocate (<see cref="ResizeCost"/>) against <paramref name="budget"/>, under the same lock
    /// acquisition. Leaves the content untouched when the budget refuses.
    /// </summary>
    /// <returns><c>false</c> if <paramref name="budget"/> refused the allocation.</returns>
    internal bool TryResize(ulong alignedLength, MemoryHeadroomBudget budget)
    {
        using (EnterExclusive())
        {
            if (budget.WouldExceed((ulong)ResizeCostCore(alignedLength)))
            {
                return false;
            }

            ResizeCore(alignedLength);
            return true;
        }
    }

    /// <summary>
    /// Makes the range <c>[<paramref name="start"/>, <paramref name="start"/> + <paramref name="count"/>)</c>
    /// read as zero without changing <see cref="Length"/>, so bytes cut off by a file-size
    /// truncation can't resurface when the file is later extended within its existing allocation.
    /// Chunks the range fully covers are returned to sparse (releasing their memory); only
    /// partially covered chunks are cleared in place. The range is clamped to <see cref="Length"/>.
    /// </summary>
    /// <param name="start">Zero-based byte offset of the first byte to discard.</param>
    /// <param name="count">Number of bytes to discard.</param>
    internal void DiscardRange(ulong start, ulong count)
    {
        using (EnterExclusive())
        {
            if (start >= (ulong)_length || count == 0)
            {
                return;
            }

            var pos = (long)start;
            var end = (long)(start + Math.Min(count, (ulong)_length - start));

            while (pos < end)
            {
                var chunkIndex = (int)(pos / ChunkSize);
                var chunkOffset = (int)(pos % ChunkSize);
                var n = (int)Math.Min(end - pos, ChunkSize - chunkOffset);
                var chunk = _chunks[chunkIndex];

                if (chunk != null)
                {
                    var chunkEnd = (long)chunkIndex * ChunkSize + chunk.Length;
                    if (chunkOffset == 0 && pos + n >= Math.Min(chunkEnd, _length))
                    {
                        _chunks[chunkIndex] = null;
                    }
                    else
                    {
                        Array.Clear(chunk, chunkOffset, Math.Min(n, chunk.Length - chunkOffset));
                    }
                }

                pos += n;
            }
        }
    }

    /// <summary>
    /// <see cref="WriteFrom"/>, but first charges the backing memory the write would really
    /// allocate (<see cref="WriteCost"/>) against <paramref name="budget"/>, under the same lock
    /// acquisition. Leaves the content untouched when the budget refuses.
    /// </summary>
    /// <returns><c>false</c> if <paramref name="budget"/> refused the allocation.</returns>
    internal bool TryWriteFrom(IntPtr source, ulong offset, uint length, MemoryHeadroomBudget budget)
    {
        using (EnterExclusive())
        {
            if (budget.WouldExceed((ulong)WriteCostCore(offset, length)))
            {
                return false;
            }

            WriteFromCore(source, offset, length);
            return true;
        }
    }

    /// <summary>
    /// Returns how many bytes of new backing arrays <see cref="Clone"/> would allocate: the clone
    /// materializes exactly the chunks this instance has, each sized for its role, so sparse
    /// chunks cost nothing.
    /// </summary>
    internal long CloneCost()
    {
        lock (_lock)
        {
            var cost = 0L;
            for (var i = 0; i < _chunks.Count; i++)
            {
                if (_chunks[i] != null)
                {
                    cost += ChunkAllocationSize(i);
                }
            }

            return cost;
        }
    }

    /// <summary>
    /// Returns how many bytes of new backing arrays <see cref="Resize"/> to
    /// <paramref name="alignedLength"/> would allocate.
    /// </summary>
    internal long ResizeCost(ulong alignedLength)
    {
        lock (_lock)
        {
            return ResizeCostCore(alignedLength);
        }
    }

    /// <summary>
    /// Returns how many bytes of new backing arrays <see cref="WriteFrom"/> over
    /// <paramref name="length"/> bytes at <paramref name="offset"/> would allocate.
    /// </summary>
    internal long WriteCost(ulong offset, uint length)
    {
        lock (_lock)
        {
            return WriteCostCore(offset, length);
        }
    }

    /// <summary>
    /// Growth past a sparse terminal chunk only appends sparse placeholders and costs nothing;
    /// only a materialized terminal chunk is ever reallocated (promoted to a full chunk, or grown
    /// in place). Mirrors <see cref="ResizeCore"/>. Caller must hold <see cref="_lock"/>.
    /// </summary>
    private long ResizeCostCore(ulong alignedLength)
    {
        var newLength = (long)alignedLength;
        if (newLength <= _length || _chunks.Count == 0 || _chunks[^1] is not { } terminal)
        {
            return 0;
        }

        var neededChunks = ChunkCountFor(newLength);
        if (neededChunks > _chunks.Count)
        {
            return terminal.Length < ChunkSize ? ChunkSize : 0;
        }

        var wantCapacity = neededChunks == 1 ? TerminalCapacity(newLength) : ChunkSize;
        return terminal.Length < wantCapacity ? wantCapacity : 0;
    }

    /// <summary>
    /// The size of every still-sparse chunk the range touches. The range must lie within
    /// <see cref="Length"/>. Caller must hold <see cref="_lock"/>.
    /// </summary>
    private long WriteCostCore(ulong offset, uint length) => SparseCost((long)offset, length);

    /// <summary>
    /// The allocation size of every still-sparse chunk overlapping
    /// <c>[<paramref name="start"/>, <paramref name="start"/> + <paramref name="count"/>)</c>,
    /// which must lie within <see cref="Length"/>.
    /// </summary>
    private long SparseCost(long start, long count)
    {
        if (count <= 0)
        {
            return 0;
        }

        var first = (int)(start / ChunkSize);
        var last = (int)((start + count - 1) / ChunkSize);
        var cost = 0L;

        for (var i = first; i <= last; i++)
        {
            if (_chunks[i] == null)
            {
                cost += ChunkAllocationSize(i);
            }
        }

        return cost;
    }

    private void ResizeCore(ulong alignedLength)
    {
        var newLength = (long)alignedLength;
        if (newLength == _length)
        {
            return;
        }

        if (newLength == 0)
        {
            _chunks.Clear();
            _length = 0;
            return;
        }

        var oldLength = _length;
        var oldChunkCount = _chunks.Count;
        var oldTerminal = oldChunkCount > 0 ? _chunks[oldChunkCount - 1] : null;
        var oldTerminalCapacity = oldTerminal?.Length ?? 0;
        var neededChunks = ChunkCountFor(newLength);

        if (newLength > oldLength)
        {
            // If the old last chunk was right-sized (partial), materialized, and will no longer
            // be the terminal chunk, promote it to a full ChunkSize chunk first. A sparse (null)
            // old terminal needs no promotion — it already reads as zero at any size.
            if (oldChunkCount > 0 && neededChunks > oldChunkCount && oldTerminal != null && oldTerminal.Length < ChunkSize)
            {
                var promoted = new byte[ChunkSize];
                Buffer.BlockCopy(oldTerminal, 0, promoted, 0, oldTerminal.Length);
                _chunks[oldChunkCount - 1] = promoted;
            }

            // Append sparse placeholders for every position except the terminal one. Each reads
            // as zero until something is actually written into it.
            while (_chunks.Count < neededChunks - 1)
            {
                _chunks.Add(null);
            }

            // Grow the terminal chunk's capacity to cover its portion of the new length, but only
            // if it's already materialized — a sparse terminal stays sparse regardless of how
            // much logical length it now needs to cover.
            if (_chunks.Count == neededChunks)
            {
                var terminal = _chunks[neededChunks - 1];
                if (terminal != null)
                {
                    var terminalUsed = newLength - (long)(neededChunks - 1) * ChunkSize;
                    var wantCapacity = neededChunks == 1 ? TerminalCapacity(terminalUsed) : ChunkSize;
                    if (terminal.Length < wantCapacity)
                    {
                        var bigger = new byte[wantCapacity];
                        Buffer.BlockCopy(terminal, 0, bigger, 0, terminal.Length);
                        _chunks[neededChunks - 1] = bigger;
                    }
                }
            }
            else
            {
                _chunks.Add(null);
            }

            // Only bytes that fall inside capacity that existed before this grow can hold stale
            // data (from an earlier shrink, or a promoted chunk's former slack); everything past
            // that boundary is either a freshly allocated (already-zero) array or still sparse
            // (also zero). Zero just that slice.
            var preExistingCapacity = oldChunkCount > 0
                ? (long)(oldChunkCount - 1) * ChunkSize + oldTerminalCapacity
                : 0;
            var staleEnd = Math.Min(newLength, preExistingCapacity);
            if (staleEnd > oldLength)
            {
                ZeroRange(oldLength, staleEnd - oldLength);
            }
        }
        else
        {
            // Shrink: drop trailing chunks. The new terminal chunk keeps whatever capacity it
            // already has (>= its used portion); we never grow on a shrink.
            while (_chunks.Count > neededChunks)
            {
                _chunks.RemoveAt(_chunks.Count - 1);
            }
        }

        _length = newLength;
    }

    /// <summary>
    /// Copies <paramref name="length"/> bytes starting at <paramref name="offset"/> into the
    /// native buffer <paramref name="destination"/>. Bytes past <see cref="Length"/> (the content
    /// shrank after the caller computed the range) are written as zero.
    /// </summary>
    /// <param name="offset">Zero-based byte offset into the content.</param>
    /// <param name="destination">Destination native buffer.</param>
    /// <param name="length">Number of bytes to copy.</param>
    public void ReadTo(ulong offset, IntPtr destination, uint length)
    {
        using (EnterRead())
        {
            ReadRegistered?.Invoke(this);

            var pos = (long)offset;
            var destOffset = 0;
            var remaining = (long)length;

            while (remaining > 0)
            {
                var chunkIndex = (int)(pos / ChunkSize);
                var chunkOffset = (int)(pos % ChunkSize);
                var n = (int)Math.Min(remaining, ChunkSize - chunkOffset);
                var chunk = ZeroChunk;

                // The caller clipped the range to the file size before this read was registered,
                // so a truncation may have landed in between.
                if (pos < _length)
                {
                    n = (int)Math.Min(n, _length - pos);
                    chunk = _chunks[chunkIndex] ?? ZeroChunk;
                }

                Marshal.Copy(chunk, chunkOffset, IntPtr.Add(destination, destOffset), n);

                pos += n;
                destOffset += n;
                remaining -= n;
            }
        }
    }

    /// <summary>
    /// Registers a read that runs outside <see cref="_lock"/>. Until the returned lease is
    /// disposed, no mutation can start, while other reads can. The holder must only read
    /// <see cref="_chunks"/> and must not call a mutating member, which would wait for itself.
    /// </summary>
    /// <returns>The lease that ends the read when disposed.</returns>
    private ReadLease EnterRead()
    {
        // Registering under the lock keeps new reads out while a mutation holds it, so a steady
        // stream of reads cannot starve a writer.
        lock (_lock)
        {
            Interlocked.Increment(ref _activeReaders);
        }

        return new ReadLease(this);
    }

    /// <summary>
    /// Enters <see cref="_lock"/> for a mutation: once it returns, no other thread holds the lock
    /// and no registered read is still copying.
    /// </summary>
    /// <returns>The scope that releases the lock when disposed.</returns>
    private Lock.Scope EnterExclusive()
    {
        var scope = _lock.EnterScope();

        // Readers leave without taking the lock, so waiting for them while holding it cannot
        // deadlock. Only reads already copying are waited for, normally microseconds, so this
        // spins and yields but never sleeps: Sleep(1) can cost a whole timer tick. The price is
        // a busy core if a reader is stalled (paged-out content, an overloaded machine); an event
        // to block on would add per-file state and a signal to every read.
        var spinner = new SpinWait();
        while (Volatile.Read(ref _activeReaders) != 0)
        {
            spinner.SpinOnce(sleep1Threshold: -1);
        }

        return scope;
    }

    /// <summary>
    /// Copies <paramref name="length"/> bytes from the native buffer <paramref name="source"/>
    /// into the content starting at <paramref name="offset"/>. The target range must already be
    /// within <see cref="Length"/>.
    /// </summary>
    /// <param name="source">Source native buffer.</param>
    /// <param name="offset">Zero-based byte offset into the content.</param>
    /// <param name="length">Number of bytes to copy.</param>
    public void WriteFrom(IntPtr source, ulong offset, uint length)
    {
        using (EnterExclusive())
        {
            WriteFromCore(source, offset, length);
        }
    }

    private void WriteFromCore(IntPtr source, ulong offset, uint length)
    {
        var pos = (long)offset;
        var srcOffset = 0;
        var remaining = (long)length;

        while (remaining > 0)
        {
            var chunkIndex = (int)(pos / ChunkSize);
            var chunkOffset = (int)(pos % ChunkSize);
            var n = (int)Math.Min(remaining, ChunkSize - chunkOffset);
            var chunk = _chunks[chunkIndex] ??= AllocateChunk(chunkIndex);

            Marshal.Copy(IntPtr.Add(source, srcOffset), chunk, chunkOffset, n);

            pos += n;
            srcOffset += n;
            remaining -= n;
        }
    }

    /// <summary>
    /// Writes the first <paramref name="count"/> bytes of the content to <paramref name="destination"/>.
    /// Always writes exactly <paramref name="count"/> bytes: any past <see cref="Length"/> (the
    /// content shrank after the caller computed the count) are written as zero.
    /// </summary>
    /// <param name="destination">The stream to write to.</param>
    /// <param name="count">Number of leading bytes to write.</param>
    public void CopyTo(Stream destination, long count)
    {
        for (var pos = 0L; pos < count;)
        {
            // The lock covers only locating one run, not writing it out: the destination may be
            // slow (a compress/encrypt/file pipeline), and holding the lock across a whole file
            // would stall every read, write and resize of it for that long. Chunk arrays are never
            // pooled or reused, so the span stays valid memory after the lock is released; a
            // write landing meanwhile only means this copy is not a point-in-time snapshot, which
            // every caller already tolerates (they re-check content versions or re-hash what was
            // actually written).
            ReadOnlySpan<byte> run;
            lock (_lock)
            {
                run = ReadableRun(pos, count - pos);
            }

            destination.Write(run);
            pos += run.Length;
        }
    }

    /// <summary>
    /// Reads up to <paramref name="count"/> bytes from <paramref name="source"/> into the content
    /// starting at offset 0. The content must already be at least <paramref name="count"/> bytes.
    /// If the stream ends early, the remaining bytes keep their current (zero) value — mirroring a
    /// bounded copy rather than throwing. Returns the number of bytes actually read, so callers
    /// that need to detect a truncated/corrupt source can compare it against <paramref name="count"/>
    /// themselves.
    /// </summary>
    /// <param name="source">The stream to read from.</param>
    /// <param name="count">Maximum number of bytes to read.</param>
    /// <returns>The number of bytes actually filled, which is less than <paramref name="count"/> if <paramref name="source"/> ended early.</returns>
    /// <exception cref="InsufficientMemoryException">
    /// The chunks the fill would materialize don't fit the low-memory guard's budget; thrown
    /// before anything is allocated or read.
    /// </exception>
    public long FillFromStream(Stream source, long count) => FillFromStream(source, count, MemoryHeadroomBudget.Shared);

    /// <summary>
    /// <see cref="FillFromStream(Stream, long)"/> charged against <paramref name="budget"/>
    /// instead of the process-wide one. Loading (an image, snapshot or archive) is where a disk's
    /// content is materialized all at once, so it goes through the same low-memory guard as
    /// writes rather than being able to push the machine out of memory while mounting.
    /// </summary>
    internal long FillFromStream(Stream source, long count, MemoryHeadroomBudget budget)
    {
        using (EnterExclusive())
        {
            var cost = SparseCost(0, Math.Min(count, _length));
            if (budget.WouldExceed((ulong)cost))
            {
                throw new InsufficientMemoryException(
                    $"Not enough free memory to load {cost:N0} more bytes of file content.");
            }

            var remaining = count;
            var chunkIndex = 0;
            var totalFilled = 0L;

            while (remaining > 0)
            {
                var segment = (int)Math.Min(remaining, ChunkSize);
                var chunk = _chunks[chunkIndex] ??= AllocateChunk(chunkIndex);
                var filled = 0;

                while (filled < segment)
                {
                    var read = source.Read(chunk, filled, segment - filled);
                    if (read == 0)
                    {
                        return totalFilled + filled;
                    }

                    filled += read;
                }

                totalFilled += filled;
                remaining -= segment;
                chunkIndex++;
            }

            return totalFilled;
        }
    }

    /// <summary>
    /// Feeds the first <paramref name="count"/> bytes of the content into an incremental hash,
    /// without materializing a contiguous copy. Bytes past <see cref="Length"/> hash as zero,
    /// matching <see cref="CopyTo"/>.
    /// </summary>
    /// <param name="hash">The incremental hash to append to.</param>
    /// <param name="count">Number of leading bytes to hash.</param>
    public void HashInto(IncrementalHash hash, long count)
    {
        for (var pos = 0L; pos < count;)
        {
            // Locked per run rather than per file; see CopyTo for why that is safe.
            ReadOnlySpan<byte> run;
            lock (_lock)
            {
                run = ReadableRun(pos, count - pos);
            }

            hash.AppendData(run);
            pos += run.Length;
        }
    }

    /// <summary>
    /// Returns a read-only, seekable stream over the first <paramref name="count"/> bytes of the
    /// content. The stream reads directly from the chunks without copying them.
    /// </summary>
    /// <param name="count">Number of leading bytes the stream should expose.</param>
    /// <returns>
    /// A read-only <see cref="Stream"/> positioned at 0.
    /// </returns>
    public Stream AsReadOnlyStream(long count) => new ChunkReadStream(this, count);

    /// <summary>
    /// Materializes the first <paramref name="count"/> bytes into a contiguous array. Prefer the
    /// streaming members where possible; this allocates a single (potentially large) array.
    /// Bytes past <see cref="Length"/> come back as zero, matching <see cref="CopyTo"/>.
    /// </summary>
    /// <param name="count">Number of leading bytes to copy out.</param>
    /// <returns>
    /// A new array holding the requested bytes.
    /// </returns>
    public byte[] ToArray(long count)
    {
        var result = new byte[count];

        lock (_lock)
        {
            // The array starts zeroed, so only the part still inside Length needs copying.
            var end = Math.Min(count, _length);
            for (var pos = 0L; pos < end;)
            {
                var run = ReadableRun(pos, end - pos);
                run.CopyTo(result.AsSpan((int)pos));
                pos += run.Length;
            }
        }

        return result;
    }

    /// <summary>
    /// Returns a deep, independent copy of this content. A chunk this instance has never written
    /// to stays sparse in the clone too, instead of eagerly materializing it.
    /// </summary>
    /// <returns>
    /// A new <see cref="FileContent"/> whose materialized chunks are copies of this instance's.
    /// </returns>
    public FileContent Clone()
    {
        lock (_lock)
        {
            var clone = CreateZeroed((ulong)_length);

            var remaining = _length;
            var chunkIndex = 0;
            while (remaining > 0)
            {
                // Copy only the used portion of each chunk; capacities may differ between the two
                // instances (a shrink can leave a larger terminal capacity behind), but the logical
                // bytes match.
                var n = (int)Math.Min(remaining, ChunkSize);
                var chunk = _chunks[chunkIndex];
                if (chunk != null)
                {
                    var cloneChunk = clone._chunks[chunkIndex] ??= clone.AllocateChunk(chunkIndex);
                    Buffer.BlockCopy(chunk, 0, cloneChunk, 0, n);
                }

                remaining -= n;
                chunkIndex++;
            }

            return clone;
        }
    }

    private static int ChunkCountFor(long length) => (int)((length + ChunkSize - 1) / ChunkSize);

    /// <summary>
    /// Returns the logical bytes starting at <paramref name="position"/>, up to
    /// <paramref name="maxCount"/> of them, as one span that never crosses a chunk boundary or
    /// the <see cref="_length"/> boundary. Positions at or past <see cref="_length"/> read as zero
    /// — the export paths take their byte count from the node's <c>FileSize</c> before they take
    /// <see cref="_lock"/>, so a truncation racing them can leave that count past the current
    /// length, and bytes a shrink left behind in a kept chunk's slack must not leak out as data.
    /// Caller must hold <see cref="_lock"/>.
    /// </summary>
    private ReadOnlySpan<byte> ReadableRun(long position, long maxCount)
    {
        var chunkOffset = (int)(position % ChunkSize);
        var n = (int)Math.Min(maxCount, ChunkSize - chunkOffset);

        if (position >= _length)
        {
            return ZeroChunk.AsSpan(chunkOffset, n);
        }

        n = (int)Math.Min(n, _length - position);
        var chunk = _chunks[(int)(position / ChunkSize)] ?? ZeroChunk;
        return chunk.AsSpan(chunkOffset, n);
    }

    /// <summary>
    /// Computes the backing-array capacity for a terminal chunk holding <paramref name="usedBytes"/>
    /// logical bytes: the smallest power of two that covers it, clamped to
    /// [512, <see cref="ChunkSize"/>]. Power-of-two growth keeps repeated small extensions of the
    /// last chunk amortized-linear rather than quadratic.
    /// </summary>
    private static int TerminalCapacity(long usedBytes)
    {
        if (usedBytes >= ChunkSize)
        {
            return ChunkSize;
        }

        var capacity = 512L;
        while (capacity < usedBytes)
        {
            capacity <<= 1;
        }

        return (int)capacity;
    }

    /// <summary>
    /// Copies <paramref name="data"/> into the content at <paramref name="offset"/> without any
    /// locking. Only for an instance no other thread can see yet.
    /// </summary>
    /// <param name="offset">Zero-based byte offset into the content.</param>
    /// <param name="data">The bytes to copy in; the range must lie within <see cref="Length"/>.</param>
    private void WriteManaged(long offset, ReadOnlySpan<byte> data)
    {
        var pos = offset;
        var srcOffset = 0;
        var remaining = data.Length;

        while (remaining > 0)
        {
            var chunkIndex = (int)(pos / ChunkSize);
            var chunkOffset = (int)(pos % ChunkSize);
            var n = Math.Min(remaining, ChunkSize - chunkOffset);
            var chunk = _chunks[chunkIndex] ??= AllocateChunk(chunkIndex);

            data.Slice(srcOffset, n).CopyTo(chunk.AsSpan(chunkOffset, n));

            pos += n;
            srcOffset += n;
            remaining -= n;
        }
    }

    private void ZeroRange(long start, long count)
    {
        var pos = start;
        var remaining = count;

        while (remaining > 0)
        {
            var chunkIndex = (int)(pos / ChunkSize);
            var chunkOffset = (int)(pos % ChunkSize);
            var n = (int)Math.Min(remaining, ChunkSize - chunkOffset);
            var chunk = _chunks[chunkIndex];

            // A sparse chunk already reads as zero; only a materialized chunk needs clearing.
            if (chunk != null)
            {
                Array.Clear(chunk, chunkOffset, n);
            }

            pos += n;
            remaining -= n;
        }
    }

    /// <summary>
    /// Allocates a zero-initialized backing array for the chunk at <paramref name="chunkIndex"/>,
    /// sized to that chunk's role: <see cref="ChunkSize"/> for every chunk except the terminal
    /// one, which is right-sized to <see cref="TerminalCapacity"/> for its portion of
    /// <see cref="_length"/>. Called only when a sparse chunk is about to receive real data.
    /// </summary>
    /// <param name="chunkIndex">Index of the chunk to materialize, within the current <see cref="_chunks"/> bounds.</param>
    /// <returns>A newly allocated, zero-filled backing array for that chunk.</returns>
    private byte[] AllocateChunk(int chunkIndex) => new byte[ChunkAllocationSize(chunkIndex)];

    /// <summary>
    /// The size <see cref="AllocateChunk"/> gives the chunk at <paramref name="chunkIndex"/>;
    /// shared with <see cref="WriteCostCore"/> so the cost estimate can't drift from the allocation.
    /// </summary>
    private int ChunkAllocationSize(int chunkIndex) =>
        chunkIndex == _chunks.Count - 1
            ? TerminalCapacity(_length - (long)chunkIndex * ChunkSize)
            : ChunkSize;

    /// <summary>
    /// One registered read, as returned by <see cref="EnterRead"/>.
    /// </summary>
    /// <param name="content">The content being read.</param>
    private readonly ref struct ReadLease(FileContent content)
    {
        /// <summary>
        /// Ends the read. Call exactly once.
        /// </summary>
        public void Dispose() => Interlocked.Decrement(ref content._activeReaders);
    }

    /// <summary>
    /// Read-only, seekable view over a <see cref="FileContent"/>'s leading bytes that reads
    /// straight from the chunk list, avoiding a contiguous copy.
    /// </summary>
    private sealed class ChunkReadStream(FileContent content, long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => length;

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            lock (content._lock)
            {
                var available = length - _position;
                if (available <= 0)
                {
                    return 0;
                }

                var toRead = (int)Math.Min(count, available);
                var read = 0;

                while (read < toRead)
                {
                    var run = content.ReadableRun(_position, toRead - read);
                    run.CopyTo(buffer.AsSpan(offset + read));

                    _position += run.Length;
                    read += run.Length;
                }

                return read;
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            _position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => length + offset,
                _ => _position,
            };

            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
