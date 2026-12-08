using Fsp;
using Fsp.Interop;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using ThrottledLogging;

namespace ManagedDrive.Core.Mounting;

/// <summary>
/// Represents a single mounted RAM disk. Wraps a <see cref="MemoryFileSystem"/> and a
/// <see cref="FileSystemHost"/> and manages the mount/unmount lifecycle.
/// Dispose to unmount and free all resources.
/// </summary>
public sealed class RamDisk : IDisposable
{
    private const uint EventDriveAdd = 0x00000100;
    private const uint FlagFlush = 0x1000;
    private const uint FlagPath = 0x0005;
    private static readonly ILogger<RamDisk> Logger = AppLog.CreateLogger<RamDisk>();

    /// <summary>
    /// UTC ticks of <see cref="LastSaveTime"/>, or 0 before the first save. Stored as a single
    /// long so the UI thread can read it while a save thread writes it without a torn
    /// <see cref="DateTimeOffset"/> (a nullable struct wider than one machine word).
    /// </summary>
    private long _lastSaveTicks;

    /// <summary>
    /// Largest auto-save interval the timer can represent. <see cref="Timer"/> rejects periods
    /// above about 4.29 billion milliseconds (roughly 71,582 minutes).
    /// </summary>
    internal static readonly TimeSpan MaxAutoSaveInterval = TimeSpan.FromMinutes(71_000);

    /// <summary>
    /// Source of unique, monotonically increasing <see cref="_instanceId"/> values, used to give
    /// every <see cref="RamDisk"/> a stable lock-acquisition order.
    /// </summary>
    private static long _nextInstanceId;

    private readonly Lock _autoSaveLock = new();

    /// <summary>
    /// Serializes <see cref="TryApplyOptions(Func{DiskOptions, DiskOptions}, out string?)"/> calls
    /// with each other, and lets <see cref="Dispose(IProgress{double}?)"/> wait for one in flight
    /// before its final save. Never held by saves, and always taken before
    /// <see cref="_autoSaveLock"/>, never after it.
    /// </summary>
    private readonly Lock _applyOptionsLock = new();

    /// <summary>
    /// Tracks the capacity's peak while a snapshot or an export is written: the capacity can grow
    /// during the write without waiting for it, so the header records the peak instead of the
    /// capacity read when the write started.
    /// </summary>
    private readonly CapacityPeakTracker _capacityPeak = new();

    /// <summary>
    /// Read side held by exports and node listings while they read <see cref="MemoryFileSystem.NodeMap"/>;
    /// write side taken by <see cref="Dispose(IProgress{double}?)"/> before it disposes the map. Kept
    /// separate from <see cref="_autoSaveLock"/> so a long export doesn't stall saves, password
    /// changes and option edits, yet an unmount still waits for it instead of tearing the map down
    /// underneath it.
    /// </summary>
    private readonly ReaderWriterLockSlim _nodeMapGate = new();

    /// <summary>
    /// Cancelled as soon as <see cref="Dispose(IProgress{double}?)"/> starts, and linked into every
    /// export, so an unmount doesn't wait for a long-running export to finish on its own. Never
    /// disposed: it has no timer or wait handle to release, and exports may still link to it after
    /// disposal began.
    /// </summary>
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly MemoryFileSystem _fs;
    private readonly FileSystemHost _host;

    /// <summary>
    /// Unique id assigned at construction, used only to order <see cref="_autoSaveLock"/>
    /// acquisition across two disks (see <see cref="TryCloneFrom"/>) so that cloning in opposite
    /// directions between the same two disks concurrently can't deadlock.
    /// </summary>
    private readonly long _instanceId = Interlocked.Increment(ref _nextInstanceId);

    private Timer? _autoSaveTimer;
    private byte[]? _cek;
    private int _disposed;

    /// <summary>
    /// Set by <see cref="Create"/> just before it disposes a disk whose setup failed, so the
    /// dispose-time save doesn't write a half-configured disk (e.g. an unencrypted image for a
    /// disk the caller asked to encrypt) to <see cref="DiskOptions.PersistImagePath"/>.
    /// </summary>
    private bool _skipFinalSave;

    /// <summary>
    /// The configured image path that had no file when the disk was mounted and has not been written
    /// since, or <c>null</c>. See <see cref="RamDiskSaveDecisions.WouldOverwriteUnseenImage"/>.
    /// </summary>
    private string? _pathWithoutImageAtMount;

    private string? _lastSavedImagePath;
    private string? _password;

    /// <summary>
    /// Set when <see cref="SetPassword"/> generates a brand-new content-encryption key while an
    /// existing on-disk image may still be encrypted under a previous key (removing and then
    /// re-adding a password before an intervening save). Consumed by the next <see cref="SaveToImage"/>
    /// to force a full rewrite instead of segment reuse — see <see cref="DiskImageSerializer.SaveIncremental"/>.
    /// </summary>
    private bool _cekRotatedSinceLastSave;

    /// <summary>
    /// Set while the last attempted snapshot failed. Guarded by <see cref="_autoSaveLock"/>.
    /// </summary>
    private bool _snapshotFailed;

    private RamDisk(MemoryFileSystem fs, FileSystemHost host, DiskOptions options)
    {
        _fs = fs;
        _host = host;
        Options = options;
        _fs.ContentAccessed += OnContentAccessed;
        _fs.WriteRejected += OnWriteRejected;

        // Keeps Options (read by the UI and saved into the profile) in step with a rename made
        // in Explorer, which only touches the file system's own label.
        _fs.VolumeLabelChanged += OnFileSystemVolumeLabelChanged;
    }

    /// <summary>
    /// Copies a volume label changed from Explorer into <see cref="Options"/>. Runs on a WinFsp
    /// driver thread and must not wait for <see cref="_autoSaveLock"/> (a save can hold it for a
    /// long time), so it retries a compare-and-swap: a concurrent <see cref="TryApplyOptions(Func{DiskOptions, DiskOptions}, out string?)"/>
    /// that replaced <see cref="Options"/> in between is never overwritten with stale values.
    /// </summary>
    /// <param name="label">The new volume label.</param>
    private void OnFileSystemVolumeLabelChanged(string label) =>
        UpdateOptions(current => current with { VolumeLabel = label });

    /// <summary>
    /// Replaces <see cref="Options"/> with <paramref name="update"/> applied to its current value,
    /// retrying a compare-and-swap so a concurrent update (a label renamed in Explorer, a capacity
    /// change) is never overwritten with stale values and no lock is needed.
    /// </summary>
    /// <param name="update">Computes the new options from the current ones; may run more than once.</param>
    private void UpdateOptions(Func<DiskOptions, DiskOptions> update)
    {
        while (true)
        {
            var current = Options;
            if (ReferenceEquals(Interlocked.CompareExchange(ref _options, update(current), current), current))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Raised whenever this disk's content is read or written, with <c>true</c> for writes and
    /// <c>false</c> for reads. Forwarded from the underlying <see cref="MemoryFileSystem"/>;
    /// fires on WinFsp driver threads, not the UI thread.
    /// </summary>
    public event Action<bool>? ContentAccessed;

    /// <summary>
    /// Raised when a write or growing resize on this disk is refused because the volume is full or
    /// the low-memory guard denied it. Forwarded from the underlying <see cref="MemoryFileSystem"/>,
    /// which limits it to one event per second for each reason; fires on WinFsp driver threads,
    /// not the UI thread.
    /// </summary>
    public event Action<WriteRejectionReason>? WriteRejected;

    /// <summary>
    /// Raised whenever an image save or snapshot write fails, whether triggered manually,
    /// by the periodic auto-save timer, or by the final save on unmount/dispose. The
    /// exception is also rethrown to the caller for saves that are awaited synchronously
    /// (e.g. a manual save); this event exists so background failures that would otherwise
    /// be swallowed (auto-save ticks, the final save in <see cref="Dispose()"/>) can still be
    /// surfaced to the UI.
    /// </summary>
    public event EventHandler<Exception>? SaveFailed;

    /// <summary>
    /// Raised after every successful write of the disk image, whoever triggered it: a manual or
    /// CLI save, a snapshot, the periodic auto-save timer, or the final save on unmount. Fires on
    /// whichever thread saved, not the UI thread, while <see cref="_autoSaveLock"/> may be held,
    /// so handlers must be quick and must not call back into this disk. Also raised when a snapshot
    /// that had failed is written on an auto-save retry.
    /// </summary>
    public event EventHandler? ImageSaved;

    /// <summary>
    /// Gets the password currently protecting this disk (if any), so a caller performing an
    /// in-process unmount/remount of the same disk (e.g. applying an edit that requires a full
    /// remount) can carry it forward to unlock the reloaded image without re-prompting the user.
    /// Never persisted; intended only for this kind of same-session hand-off.
    /// </summary>
    public string? CurrentPassword => _password;

    /// <summary>
    /// Gets the number of bytes currently available on this RAM disk.
    /// </summary>
    public ulong FreeBytes => TotalBytes > UsedBytes ? TotalBytes - UsedBytes : 0;

    /// <summary>
    /// Gets whether this disk's backing image is currently password-protected. The password
    /// itself is only held in memory for the lifetime of this instance and is never persisted.
    /// </summary>
    public bool IsPasswordProtected => _password is not null;

    /// <summary>
    /// Gets the path of the file most recently read, or <c>null</c> if the disk has never been
    /// read from since mount. Best-effort, for UI display only.
    /// </summary>
    public string? LastContentReadPath => _fs.LastContentReadPath;

    /// <summary>
    /// Gets the path of the file most recently written, or <c>null</c> if the disk has never had
    /// content written to it since mount. Best-effort, for UI display only.
    /// </summary>
    public string? LastContentWritePath => _fs.LastContentWritePath;

    /// <summary>
    /// Gets the UTC timestamp of the most recent content mutation (create, data write, resize,
    /// rename, delete, format, or replacing the whole contents), or <c>null</c> if the disk has
    /// never been modified since mount. Changes that need saving but do not alter what the disk
    /// holds do not count: attributes, timestamps, security, reparse data, the volume label, the
    /// disk's options and password, and the preset folders created while mounting (see
    /// <see cref="BeginAppFolderCreation"/>).
    /// </summary>
    public DateTimeOffset? LastContentWriteTime => _fs.LastContentWriteTimeUtc;

    /// <summary>
    /// Makes the directories at <paramref name="subPaths"/>, when created while the returned scope
    /// is open, count as changes to save but not as content writes. Wrap the app's own creation
    /// of a freshly mounted disk's preset folders in it, so the disk card does not report a write
    /// the user never made. Only these exact new directories are exempt; every other change made
    /// meanwhile still counts as a write.
    /// </summary>
    /// <param name="subPaths">Folders relative to the disk's root, separated by <c>\</c> or <c>/</c>.</param>
    /// <returns>A scope that ends the exemption when disposed.</returns>
    public IDisposable BeginAppFolderCreation(IEnumerable<string> subPaths) => _fs.BeginAppFolders(subPaths);

    /// <summary>
    /// Gets the UTC timestamp of the most recent successful image save (auto-save, final
    /// save on unmount, or manual save via <see cref="SaveToImage"/>). <c>null</c> if no
    /// save has occurred yet.
    /// </summary>
    public DateTimeOffset? LastSaveTime
    {
        get => Interlocked.Read(ref _lastSaveTicks) is var ticks and not 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
        private set => Interlocked.Exchange(ref _lastSaveTicks, value?.UtcTicks ?? 0);
    }

    /// <summary>
    /// Gets the mount point string as reported by WinFsp after a successful mount.
    /// </summary>
    public string MountPoint => _host.MountPoint() ?? Options.MountPoint;

    /// <summary>
    /// Gets the configuration used to create this disk.
    /// </summary>
    public DiskOptions Options
    {
        get => Volatile.Read(ref _options);
        private set => Volatile.Write(ref _options, value);
    }

    /// <summary>
    /// Backing field of <see cref="Options"/>, kept as a field so a rename made in Explorer can
    /// update the label with a compare-and-swap instead of taking <see cref="_autoSaveLock"/>.
    /// </summary>
    private DiskOptions _options = null!;

    /// <summary>
    /// Gets the configured capacity (in bytes) that was in effect before <see cref="Create"/>
    /// auto-raised it to fit a loaded image whose actual content exceeded that capacity, or
    /// <c>null</c> if no such adjustment occurred at mount time. This is a one-time diagnostic
    /// snapshot taken during <see cref="Create"/> and does not change afterward; it is not
    /// persisted back to <see cref="Options"/> or any saved profile.
    /// </summary>
    public ulong? OriginalCapacityBytesOnLoad
    {
        get;
        private set;
    }

    /// <summary>
    /// Gets what the import of the source archive noticed (entries merged because their names
    /// differ only by case), or <c>null</c> when the disk was not made from an archive. A one-time
    /// snapshot taken during <see cref="Create"/>.
    /// </summary>
    public ArchiveImportReport? ArchiveCaseMerges
    {
        get;
        private set;
    }

    /// <summary>
    /// Gets the total configured capacity of this RAM disk in bytes.
    /// </summary>
    public ulong TotalBytes => Options.CapacityBytes;

    /// <summary>
    /// Gets the cumulative number of bytes read from file content since mount. Never resets;
    /// consumers derive a rate by sampling the delta over time (see <see cref="ThroughputTracker"/>).
    /// </summary>
    public long TotalBytesRead => _fs.TotalBytesRead;

    /// <summary>
    /// Gets the cumulative number of bytes written to file content since mount. Never resets;
    /// consumers derive a rate by sampling the delta over time (see <see cref="ThroughputTracker"/>).
    /// </summary>
    public long TotalBytesWritten => _fs.TotalBytesWritten;

    /// <summary>
    /// Gets the number of bytes currently allocated by files on this RAM disk.
    /// </summary>
    public ulong UsedBytes => _fs.NodeMap.GetTotalAllocated();

    /// <summary>
    /// Gets the number of items (files, folders and streams, not the root) on this RAM disk.
    /// </summary>
    public int ItemCount
    {
        get
        {
            try
            {
                return ReadNodeMap(nodeMap => nodeMap.ItemCount);
            }
            catch (ObjectDisposedException)
            {
                // Read by the UI while the disk is being unmounted.
                return 0;
            }
        }
    }

    /// <summary>
    /// Finds pairs of names on this disk that differ only by case, which turning case sensitivity
    /// off would merge. Empty when the disk is not case-sensitive or holds no such pair.
    /// </summary>
    /// <param name="maxExamples">The most pairs to return; the scan stops once it has that many.</param>
    /// <returns>The colliding (first, second) path pairs.</returns>
    /// <exception cref="ObjectDisposedException">Thrown when the disk has been disposed.</exception>
    public IReadOnlyList<(string First, string Second)> FindCaseCollisions(int maxExamples) =>
        ReadNodeMap(nodeMap => nodeMap.FindCaseCollisions(maxExamples));

    /// <summary>
    /// Creates and mounts a new RAM disk according to the supplied options.
    /// If <see cref="DiskOptions.SourceArchivePath"/> points to an existing archive file, it is
    /// extracted into the new disk (read-only). Otherwise, if
    /// <see cref="DiskOptions.PersistImagePath"/> points to an existing file, its contents are
    /// restored into the new disk. If the loaded content's actual size exceeds the capacity that
    /// would otherwise apply, the effective capacity is silently raised to fit the existing data
    /// (see <see cref="OriginalCapacityBytesOnLoad"/>) rather than failing the mount or leaving
    /// the disk permanently over capacity.
    /// </summary>
    /// <param name="options">Mount configuration.</param>
    /// <param name="password">
    /// Password to unlock <see cref="DiskOptions.PersistImagePath"/> if it points to an
    /// encrypted image. Ignored when the image is not encrypted or does not exist.
    /// </param>
    /// <returns>
    /// A fully mounted <see cref="RamDisk"/> instance.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when WinFsp returns a non-zero NTSTATUS from <c>Mount</c>.
    /// </exception>
    /// <exception cref="ImagePasswordRequiredException">
    /// Thrown when the image at <see cref="DiskOptions.PersistImagePath"/> is encrypted and
    /// <paramref name="password"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ImagePasswordIncorrectException">
    /// Thrown when <paramref name="password"/> does not match the one the image was encrypted with.
    /// </exception>
    /// <exception cref="DirectoryNotFoundException">
    /// Thrown when the image does not exist and the drive or share that should hold it is unavailable.
    /// </exception>
    /// <param name="progress">
    /// Optional progress reporter, updated with a fraction in [0, 1]. For the archive-extraction
    /// path (<see cref="DiskOptions.SourceArchivePath"/>) this is a byte-weighted fraction of
    /// archive content extracted; for the image-load path (<see cref="DiskOptions.PersistImagePath"/>)
    /// it is the fraction of the image file's raw bytes read so far (see
    /// <see cref="DiskImageSerializer.Load"/>). Ignored when neither path applies (a brand-new disk).
    /// </param>
    /// <param name="cancellationToken">
    /// Optional token to cancel a slow archive extraction or image load. Checked each time
    /// <paramref name="progress"/> would be reported, so an unmodified disk or one whose loaded
    /// content is one huge node/file only notices cancellation at the next report, not
    /// mid-node/file. Ignored once mounting has actually started (WinFsp's own <c>Mount</c> call
    /// and the wait for the drive letter to appear are not cancellable).
    /// </param>
    public static RamDisk Create(
        DiskOptions options,
        string? password = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        MemoryFileSystem fs;
        ulong? originalCapacity = null;
        ArchiveImportReport? archiveCaseMerges = null;
        byte[]? cek = null;
        var loadedFromPersistImagePath = false;
        string? pathWithoutImageAtMount = null;
        var cancellableProgress = CancellableProgress.Wrap(progress, cancellationToken);

        // A save killed mid-write (e.g. at shutdown) leaves its .tmp behind, whether or not the
        // image exists yet; the image itself is intact, and the file can be gigabytes.
        if (options.PersistImagePath != null)
        {
            DiskImageSerializer.DeleteStaleTempFile(options.PersistImagePath);
        }

        if (options.SourceArchivePath != null &&
            !File.Exists(options.SourceArchivePath))
        {
            throw new FileNotFoundException(
                "The source archive no longer exists.",
                options.SourceArchivePath);
        }

        if (options.SourceArchivePath != null)
        {
            ArchiveNodeMapBuilder.PeekArchive(options.SourceArchivePath, out var totalBytes, out _);
            var importReport = new ArchiveImportReport();
            var nodeMap = ArchiveNodeMapBuilder.BuildNodeMap(
                options.SourceArchivePath,
                (long)totalBytes,
                cancellableProgress,
                options.CaseSensitive,
                importReport);
            archiveCaseMerges = importReport;

            if (importReport.FirstCaseMerge is var (firstMerged, secondMerged))
            {
                Logger.LogWarning(
                    "{Count} archive entries of {ArchivePath} were merged because their names differ only by case, e.g. '{First}' and '{Second}'; mount with case-sensitive names to keep them apart.",
                    importReport.CaseMergedCount, options.SourceArchivePath, firstMerged, secondMerged);
            }

            // The two paths are documented as mutually exclusive. Left set, the auto-save and
            // exit save would treat this read-only archive copy as unsaved and overwrite the
            // existing image at PersistImagePath with it, so refuse instead of guessing.
            if (options.PersistImagePath != null)
            {
                throw new ArgumentException(
                    $"{nameof(DiskOptions.SourceArchivePath)} and {nameof(DiskOptions.PersistImagePath)} are mutually exclusive.",
                    nameof(options));
            }

            var capacity = ResolveAndApplyCapacity(nodeMap, options.CapacityBytes, ref options, out originalCapacity);

            // Archive-sourced disks are always read-only: none of the supported archive
            // formats support writing changes back, regardless of what options.ReadOnly says.
            fs = new(capacity, options.VolumeLabel, nodeMap, readOnly: true);
        }
        else if (options.PersistImagePath != null &&
            File.Exists(options.PersistImagePath))
        {
            loadedFromPersistImagePath = true;
            FileNodeMap nodeMap;
            ulong savedCapacity;
            string savedLabel;
            try
            {
                nodeMap = DiskImageSerializer.Load(
                    options.PersistImagePath,
                    out savedCapacity,
                    out savedLabel,
                    password,
                    out cek,
                    cancellableProgress,
                    options.CaseSensitive);
            }
            catch (InvalidDataException ex) when (!options.CaseSensitive && CaseCollision.IsCaseCollision(ex))
            {
                throw CaseCollision.CreateException(
                    $"{ex.Message} The image was probably saved from a case-sensitive disk: turn on case-sensitive names for this disk and mount it again.", ex);
            }

            var configuredCapacity = RamDiskSaveDecisions.ResolveLoadCapacity(options.CapacityBytes, savedCapacity);
            var label = string.IsNullOrEmpty(savedLabel) ? options.VolumeLabel : savedLabel;

            var capacity = ResolveAndApplyCapacity(nodeMap, configuredCapacity, ref options, out originalCapacity);

            // The options must name the ceiling the file system enforces, whichever value it came from.
            options = options with { CapacityBytes = capacity };

            fs = new(capacity, label, nodeMap, options.ReadOnly);
            if (RamDiskSaveDecisions.LoadedCapacityNeedsSave(capacity, savedCapacity, options.SaveImageOnExit, options.ReadOnly))
            {
                fs.MarkMetadataDirty();
            }
        }
        else
        {
            if (options.PersistImagePath is { } missingImagePath)
            {
                if (RamDiskSaveDecisions.IsImageRootUnavailable(missingImagePath, Directory.Exists))
                {
                    throw new DirectoryNotFoundException(
                        $"The drive or share holding the disk image is not available: '{missingImagePath}'.");
                }

                pathWithoutImageAtMount = missingImagePath;
            }

            fs = new(options.CapacityBytes, options.VolumeLabel, options.ReadOnly, caseSensitive: options.CaseSensitive);
        }

        var host = new FileSystemHost(fs);
        ConfigureHost(host, options.CaseSensitive);

        var status = host.Mount(options.MountPoint);
        if (status != FileSystemBase.STATUS_SUCCESS)
        {
            DisposeFailedMount(host, fs, cek);
            throw new InvalidOperationException(
                $"WinFsp Mount failed for '{options.MountPoint}'. NTSTATUS: 0x{(uint)status:X8}");
        }

        // host.Mount with Synchronized=false starts the WinFsp dispatcher in a background
        // thread and returns immediately.  The drive letter is only visible in the OS once
        // that thread has completed the FspVolumeMount IOCTL.  Poll until it appears.
        if (IsDriveLetter(options.MountPoint) && !WaitForDriveVisible(options.MountPoint))
        {
            DisposeFailedMount(host, fs, cek);
            throw new InvalidOperationException(
                $"WinFsp did not expose drive '{options.MountPoint}' within 2.5 s. " +
                "Verify that the WinFsp kernel driver is loaded and that the drive letter is not already in use.");
        }

        // Notify Windows Shell (Explorer) so the drive appears immediately.
        if (IsDriveLetter(options.MountPoint))
        {
            NotifyShellDriveAdded(options.MountPoint);
        }

        var disk = new RamDisk(fs, host, options)
        {
            OriginalCapacityBytesOnLoad = originalCapacity,
            ArchiveCaseMerges = archiveCaseMerges,
        };
        disk._pathWithoutImageAtMount = pathWithoutImageAtMount;

        if (loadedFromPersistImagePath)
        {
            // Loaded content matches what's already on disk at this path, so an unmodified
            // disk shouldn't be considered "unsaved" just because this instance hasn't itself
            // called SaveToImage yet. Archive-sourced disks don't qualify even if
            // PersistImagePath happens to already exist, since their content came from the
            // archive, not from that file.
            disk._lastSavedImagePath = options.PersistImagePath;
        }

        if (cek is not null)
        {
            // An existing encrypted image was loaded above: reuse its CEK as-is.
            disk._password = password;
            disk._cek = cek;
        }
        else if (password is not null)
        {
            // A brand-new disk (or one loaded from an unencrypted image) whose caller wants it
            // encrypted going forward: generate the CEK now, before the auto-save timer below can
            // possibly fire an unencrypted first save.
            try
            {
                disk.SetPassword(password);
            }
            catch
            {
                // The WinFsp volume is already mounted and disk owns host/fs at this point, so a
                // failure here (e.g. the RNG call inside CEK generation) must tear both down the
                // same way DisposeFailedMount does for the earlier failure branches above —
                // otherwise the drive letter stays mounted forever with no RamDisk ever registered
                // in MountManager._disks to unmount it through.
                disk._skipFinalSave = true;
                disk.Dispose();
                throw;
            }
        }

        try
        {
            disk.ConfigureAutoSaveTimer();
        }
        catch
        {
            // Same teardown as the SetPassword failure above: the volume is already mounted, so
            // an unowned RamDisk would leave the drive letter mounted forever.
            disk._skipFinalSave = true;
            disk.Dispose();
            throw;
        }

        return disk;
    }

    /// <summary>
    /// Releases the host, node map, and content-encryption key created so far by
    /// <see cref="Create"/> when mounting fails after <paramref name="host"/> was constructed,
    /// before a <see cref="RamDisk"/> instance exists to own them.
    /// </summary>
    /// <param name="host">The WinFsp host to dispose.</param>
    /// <param name="fs">The file system whose node map should be disposed.</param>
    /// <param name="cek">The loaded content-encryption key to zero, if any.</param>
    private static void DisposeFailedMount(FileSystemHost host, MemoryFileSystem fs, byte[]? cek)
    {
        host.Dispose();
        fs.NodeMap.Dispose();
        if (cek is not null)
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(cek);
        }
    }

    /// <summary>
    /// Compares the snapshot at <paramref name="snapshotPath"/> against this disk's current live
    /// contents, without restoring anything or reading any blob content beyond the snapshot's
    /// stored per-file SHA-256 hashes.
    /// </summary>
    public SnapshotManager.SnapshotDiffResult DiffAgainstSnapshot(string snapshotPath)
    {
        lock (_autoSaveLock)
        {
            return SnapshotManager.DiffAgainstCurrent(snapshotPath, _fs.NodeMap);
        }
    }

    /// <summary>
    /// Copies a file or directory out of the snapshot at <paramref name="snapshotPath"/> to the
    /// host, leaving this disk's live contents alone. The snapshot is loaded into memory under
    /// <see cref="_autoSaveLock"/> (so it cannot be deleted from under the load) and written out
    /// after the lock is released, so a slow host disk does not hold up saving.
    /// </summary>
    /// <param name="snapshotPath">Path to the snapshot index file.</param>
    /// <param name="sourcePath">The file or directory inside the snapshot, e.g. <c>\Folder\a.txt</c>.</param>
    /// <param name="outputPath">Absolute host path to write to; see <see cref="SnapshotExtractor.Extract"/>.</param>
    /// <param name="overwrite">Whether existing host files may be replaced.</param>
    /// <returns>What was written.</returns>
    public SnapshotExtractResult ExtractFromSnapshot(string snapshotPath, string sourcePath, string outputPath, bool overwrite)
    {
        FileNodeMap nodeMap;
        lock (_autoSaveLock)
        {
            ThrowIfDisposed();
            nodeMap = SnapshotManager.LoadSnapshot(snapshotPath, out _, out _, _cek, Options.CaseSensitive);
        }

        using (nodeMap)
        {
            return SnapshotExtractor.Extract(nodeMap, sourcePath, outputPath, overwrite);
        }
    }

    /// <summary>
    /// Deletes the snapshot at <paramref name="snapshotPath"/> and garbage-collects any blobs it
    /// left as the only referent, under <see cref="_autoSaveLock"/> so this can't race a concurrent
    /// <see cref="TryWriteSnapshot"/> (periodic auto-save or a manual <see cref="SaveToImageWithSnapshot"/>)
    /// on this same disk — without that, the blob GC could delete a blob a write in flight had
    /// already committed to the shared blob directory but whose owning snapshot index file hadn't
    /// yet been renamed into place, leaving that snapshot referencing a blob that no longer exists.
    /// </summary>
    public void DeleteSnapshot(string snapshotPath)
    {
        lock (_autoSaveLock)
        {
            SnapshotManager.DeleteSnapshot(Options.PersistImagePath!, snapshotPath);
        }
    }

    /// <summary>
    /// Unmounts the disk and releases all resources. After disposal the disk is no longer
    /// accessible from the Windows shell. If an image path is configured, a final save is
    /// performed once unmounted (so no late write is missed), unless nothing has changed since the last save.
    /// </summary>
    public void Dispose() => Dispose(null);

    /// <summary>
    /// Unmounts the disk and releases all resources, as <see cref="Dispose()"/>, but reports
    /// progress of the final save (if one is performed) via <paramref name="progress"/>.
    /// </summary>
    /// <param name="progress">Optional progress reporter, updated with a fraction in [0, 1].</param>
    public void Dispose(IProgress<double>? progress)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            // Already disposed (or a concurrent Dispose is in flight) — nothing more to do.
            return;
        }

        // Before anything that can block: running exports notice this at their next node and
        // release the node map's read side, which the teardown below waits for.
        _disposeCts.Cancel();

        try
        {
            _fs.ContentAccessed -= OnContentAccessed;
            _fs.WriteRejected -= OnWriteRejected;
            _autoSaveTimer?.Dispose();
            _autoSaveTimer = null;

            try
            {
                // Unmount before the final save, not after: while the volume is still mounted,
                // WinFsp callbacks can keep writing after the save has captured the tree, and
                // those writes would be silently lost once the node map is disposed below.
                //
                // Deliberately not under _autoSaveLock: unmounting can block for as long as WinFsp
                // takes to drain outstanding I/O (or an external process to release a handle on the
                // volume), and holding the lock across that would stall every other _autoSaveLock-
                // guarded operation on this disk (SetPassword, TryApplyOptions, a manual save, ...)
                // for the same duration. Nothing here touches _fs.NodeMap or _cek/_password, so a
                // SaveToImage() call that's still running (or starts) while this is in flight is
                // safe — the save and cleanup below, which do touch them, wait for the same lock.
                var unmounted = false;
                try
                {
                    _host.Unmount();
                    unmounted = true;
                }
                finally
                {
                    // Disposed even if unmounting threw: disposing the host stops its dispatcher,
                    // so no callback can still be running when the node map is torn down below.
                    // A failure here is only logged when unmounting already failed, so the
                    // unmount error stays the one that propagates.
                    try
                    {
                        _host.Dispose();
                    }
                    catch (Exception ex) when (!unmounted)
                    {
                        Logger.LogWarning(ex, "Disposing the WinFsp host failed after the unmount failed.");
                    }
                }
            }
            finally
            {
                // An apply admitted before _disposed was set publishes its capacity before it
                // waits for _autoSaveLock, so it must finish entirely before the final save (and
                // the node map teardown after it); otherwise the save could miss half of it.
                // Applies arriving now see _disposed and change nothing.
                WaitForPendingApplyOptions();

                // Runs even if unmounting threw, so a failed unmount doesn't also cost the user
                // their unsaved changes.
                SaveOnDispose(progress);
            }
        }
        finally
        {
            // Locked so a SaveToImage() call that acquired _autoSaveLock before this point (and
            // is still running) fully finishes — using the still-valid NodeMap/CEK — before this
            // disposes/zeroes them; and so a SaveToImage() call that hasn't acquired the lock yet
            // is guaranteed to see _disposed already set (it was set at the very top of this
            // method, before any of this) once it does, and rejects itself instead of proceeding.
            lock (_autoSaveLock)
            {
                // Again under the lock: a TryApplyOptions call that passed its disposed check
                // just before _disposed was set may have re-armed the timer after it was disposed
                // at the top of this method.
                _autoSaveTimer?.Dispose();
                _autoSaveTimer = null;

                // The host is unmounted, so no WinFsp callbacks can still touch the map. Runs even
                // if the final save or the unmount above threw, so the node map's lock and the CEK
                // are always released rather than leaked.
                try
                {
                    // Waits for exports and node listings still reading the map (they hold the read
                    // side, see ReadNodeMap); any that start afterwards see _disposed and bail out.
                    _nodeMapGate.EnterWriteLock();
                    try
                    {
                        _fs.NodeMap.Dispose();
                    }
                    finally
                    {
                        _nodeMapGate.ExitWriteLock();
                    }
                }
                finally
                {
                    if (_cek is not null)
                    {
                        System.Security.Cryptography.CryptographicOperations.ZeroMemory(_cek);
                        _cek = null;
                    }

                    _password = null;
                }
            }
        }
    }

    /// <summary>
    /// Performs <see cref="Dispose(IProgress{double}?)"/>'s final save, if an image path is
    /// configured and <see cref="NeedsExitSave"/> says one is needed. Waits for any in-flight
    /// periodic save (or a <see cref="SaveToImage"/> call that read <see cref="_disposed"/> as 0
    /// just before Dispose set it) to finish first, so two saves never write to the image file at
    /// the same time. Best-effort: a failure is logged, never thrown out of Dispose.
    /// </summary>
    /// <param name="progress">Optional progress reporter, updated with a fraction in [0, 1].</param>
    private void SaveOnDispose(IProgress<double>? progress)
    {
        if (!RamDiskSaveDecisions.HasFinalSaveTarget(Options.PersistImagePath, _skipFinalSave))
        {
            return;
        }

        lock (_autoSaveLock)
        {
            try
            {
                if (NeedsExitSave())
                {
                    SaveToImageCore(progress, CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                // SaveToImageCore already raised SaveFailed before rethrowing, so UI subscribers
                // are notified.
                Logger.LogWarning(ex, "Final save to '{ImagePath}' failed during Dispose", Options.PersistImagePath);
            }
        }
    }

    /// <summary>
    /// Writes this disk's current contents to a new zip or 7z archive file at
    /// <paramref name="archivePath"/>. Unlike <see cref="ExportToImage"/> the result is a plain
    /// archive readable by any zip/7z tool, not a <c>.mdr</c> image — it cannot be re-mounted
    /// directly, only re-imported via <see cref="ArchiveNodeMapBuilder"/>.
    /// </summary>
    /// <param name="archivePath">Destination archive file path.</param>
    /// <param name="format">The archive container format to write.</param>
    /// <param name="level">Compression level applied to the archive.</param>
    /// <param name="progress">Optional progress reporter, updated with a fraction in [0, 1].</param>
    /// <param name="cancellationToken">
    /// Optional token to cancel the export. Checked each time <paramref name="progress"/> would be
    /// reported (per node written), so a disk with one huge file as a single node only notices
    /// cancellation once that file finishes writing, not mid-file. <paramref name="archivePath"/>
    /// itself is never left partially written — <see cref="ArchiveNodeMapWriter.WriteArchive"/>
    /// writes to a temp file and only renames it to <paramref name="archivePath"/> on success,
    /// deleting the temp file on any failure including cancellation.
    /// </param>
    /// <exception cref="ObjectDisposedException">Thrown when the disk has been disposed.</exception>
    public void ExportToArchive(
        string archivePath,
        ArchiveExportFormat format,
        int level,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ReadNodeMap(nodeMap =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
            ArchiveNodeMapWriter.WriteArchive(nodeMap, archivePath, format, level, CancellableProgress.Wrap(progress, linked.Token));
        });
    }

    /// <summary>
    /// Runs <paramref name="read"/> against the node map while holding the read side of
    /// <see cref="_nodeMapGate"/>, so a concurrent <see cref="Dispose(IProgress{double}?)"/> waits
    /// for it before disposing the map. Rejects the call once disposal has started.
    /// </summary>
    /// <typeparam name="T">The type <paramref name="read"/> returns.</typeparam>
    /// <param name="read">The operation to run against the node map.</param>
    /// <returns>Whatever <paramref name="read"/> returns.</returns>
    /// <exception cref="ObjectDisposedException">Thrown when the disk has been disposed.</exception>
    private T ReadNodeMap<T>(Func<FileNodeMap, T> read)
    {
        // Checked before and after taking the gate: before, so a disposed disk never blocks here;
        // after, because Dispose may have started between the check and the lock.
        ThrowIfDisposed();
        _nodeMapGate.EnterReadLock();
        try
        {
            ThrowIfDisposed();
            return read(_fs.NodeMap);
        }
        finally
        {
            _nodeMapGate.ExitReadLock();
        }
    }

    /// <summary>
    /// <see cref="ReadNodeMap{T}(Func{FileNodeMap, T})"/> for operations without a result.
    /// </summary>
    /// <param name="read">The operation to run against the node map.</param>
    private void ReadNodeMap(Action<FileNodeMap> read) =>
        ReadNodeMap(nodeMap =>
        {
            read(nodeMap);
            return 0;
        });

    /// <summary>
    /// Writes this disk's current contents to a new image file at <paramref name="imagePath"/>.
    /// Unlike <see cref="SaveToImage"/>, this is independent of
    /// <see cref="DiskOptions.PersistImagePath"/> and does not affect this disk's dirty or
    /// last-saved-path tracking.
    /// </summary>
    /// <param name="imagePath">Destination file path.</param>
    /// <param name="level">Compression level applied to the exported image.</param>
    /// <param name="password">
    /// Password to protect the exported image with, or <see langword="null"/> to export
    /// unencrypted. Always uses a freshly generated content-encryption key independent of this
    /// disk's own <see cref="IsPasswordProtected"/> state, since the export is a standalone copy.
    /// </param>
    /// <param name="progress">Optional progress reporter, updated with a fraction in [0, 1].</param>
    /// <param name="cancellationToken">
    /// Optional token to cancel the export. Checked each time <paramref name="progress"/> would be
    /// reported (per node written). <paramref name="imagePath"/> itself is never left partially
    /// written — <see cref="DiskImageSerializer.Save"/> writes to a temp file and only renames it
    /// to <paramref name="imagePath"/> on success, deleting the temp file on any failure including
    /// cancellation.
    /// </param>
    /// <exception cref="ObjectDisposedException">Thrown when the disk has been disposed.</exception>
    public void ExportToImage(
        string imagePath,
        int level,
        string? password = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ReadNodeMap(nodeMap =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);

            // The header gets the capacity's peak during the export, read once every node is
            // written: the export holds no lock that a capacity change waits for, and a node a
            // grown capacity let in would exceed the capacity read at the start and fail to load.
            using var capacityWatch = _capacityPeak.Start(() => Options.CapacityBytes);
            using var interactive = SaveParallelism.BeginInteractive();
            DiskImageSerializer.Save(
                nodeMap,
                capacityWatch.Peak,
                _fs.VolumeLabel,
                imagePath,
                level,
                password is not null ? new ImageEncryptionInfo(password, DiskImageSerializer.GenerateCek()) : null,
                CancellableProgress.Wrap(progress, linked.Token),
                finalCapacityBytes: () => capacityWatch.Peak);
        });
    }

    /// <summary>
    /// Removes all files and directories from the disk, leaving it empty. If the disk has an
    /// image file (<see cref="DiskOptions.PersistImagePath"/>, see <see cref="GetImagePathsToClean"/>
    /// for the files involved), the image and all of the disk's snapshots are deleted too, so
    /// nothing of the old contents can be restored or reloaded, and a fresh image of the empty disk
    /// is written straight away (a failure to write it is logged and reported through
    /// <see cref="SaveFailed"/>, not thrown; a later save retries).
    /// Does nothing and returns <c>false</c> when the disk is read-only.
    /// </summary>
    /// <param name="imagePathsOfOtherDisks">
    /// The image paths that belong to something else (other mounted disks, saved profiles; see
    /// <see cref="GetImagePathsToClean"/>), so a file one of them uses is never deleted.
    /// </param>
    /// <param name="confirmedImagePaths">
    /// The image files the caller told the user would be deleted. Only files that are in this list
    /// <em>and</em> still qualify are deleted, so a change since the confirmation (a disk
    /// unmounted, the path edited) can never delete a file the user was not shown.
    /// </param>
    /// <returns>
    /// A result whose <see cref="FormatResult.Formatted"/> is <c>false</c> if the disk is
    /// read-only, and otherwise lists the image files that were actually cleaned up.
    /// </returns>
    /// <exception cref="ImagePathChangedException">
    /// Thrown, before anything is deleted or cleared, when the configured image path has a file
    /// that is not in <paramref name="confirmedImagePaths"/> (the path was edited after the
    /// confirmation) and would be overwritten by the empty image.
    /// </exception>
    /// <exception cref="DiskImageCleanupException">
    /// Thrown when a snapshot or the image file could not be deleted (e.g. it is locked). The
    /// disk's contents are left untouched in that case. Snapshots are deleted before the image, so
    /// a snapshot that cannot be deleted leaves the image in place; some snapshots may already be
    /// gone. The disk is marked so the next save rewrites the image in full.
    /// </exception>
    public FormatResult Format(
        IReadOnlyCollection<string> imagePathsOfOtherDisks,
        IReadOnlyCollection<string> confirmedImagePaths)
    {
        if (Options.ReadOnly)
        {
            return new(false, []);
        }

        IReadOnlyList<string> cleanedImagePaths;
        lock (_autoSaveLock)
        {
            ThrowIfDisposed();

            // Before the memory is cleared, so a file that cannot be deleted aborts the format
            // instead of leaving an empty disk whose old image and snapshots still exist.
            var configuredPath = Options.PersistImagePath;
            if (RamDiskSaveDecisions.ConfiguredImageIsUnconfirmed(
                    configuredPath, configuredPath is not null && File.Exists(configuredPath), confirmedImagePaths))
            {
                // Checked before anything is deleted: the empty disk is written to this path
                // below, which would silently replace a file the user never agreed to lose.
                throw new ImagePathChangedException(
                    configuredPath!,
                    $"The image path now points at an existing file that was not part of the confirmation: '{configuredPath}'.");
            }

            var imagePaths = RamDiskSaveDecisions.ConfirmedImagePathsToClean(
                configuredPath, _lastSavedImagePath, imagePathsOfOtherDisks, confirmedImagePaths);
            cleanedImagePaths = imagePaths;
            if (imagePaths.Count > 0)
            {
                try
                {
                    DiskImageCleanup.DeleteImagesAndSnapshots(imagePaths);
                }
                finally
                {
                    // Snapshots (and possibly an image) may be gone while the memory still has
                    // the data: make the next save write it in full rather than count it as
                    // already saved.
                    _lastSavedImagePath = null;
                }
            }

            _fs.NodeMap.ClearAll();
            _fs.MarkContentChanged();

            // A snapshot that failed before the format must not be retried for the empty disk.
            _snapshotFailed = false;

            // Write the empty disk out right away so the image file exists again, instead of
            // waiting for the next auto-save or the exit save. The format itself has succeeded by
            // now, so a failed write is not an error of it: SaveToImageCore already raised
            // SaveFailed for the UI, and the disk stays dirty so a later save retries.
            if (Options.PersistImagePath is not null)
            {
                try
                {
                    SaveToImageCore(null, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "Could not write the image of the formatted disk {MountPoint}.", MountPoint);
                }
            }
        }

        NotifyVolumeContentsChanged();
        return new(true, cleanedImagePaths);
    }

    /// <summary>
    /// Returns the image files <see cref="Format"/> deletes: the configured
    /// <see cref="DiskOptions.PersistImagePath"/> and, when that path was changed after the last
    /// save, the file the disk last saved to as well — it still holds the disk's previous
    /// contents — unless another mounted disk uses that file. Empty when the disk has no image
    /// path. A snapshot of the state to show in a confirmation; it can change if the options are
    /// edited meanwhile.
    /// </summary>
    /// <param name="imagePathsOfOtherDisks">The image paths of the other mounted disks.</param>
    public IReadOnlyList<string> GetImagePathsToClean(IEnumerable<string>? imagePathsOfOtherDisks = null) =>
        RamDiskSaveDecisions.ImagePathsToClean(Options.PersistImagePath, _lastSavedImagePath, imagePathsOfOtherDisks);

    /// <summary>
    /// Tells WinFsp the whole tree under the volume root may have changed, so any Explorer window
    /// (or other listener) watching a directory on this disk re-enumerates instead of showing stale
    /// cached entries. Used after bulk content replacement (<see cref="Format"/>,
    /// <see cref="TryCloneFrom"/>, <see cref="TryRestoreFromSnapshot"/>) that mutates
    /// <see cref="MemoryFileSystem.NodeMap"/> directly rather than through individual WinFsp
    /// callbacks, which is what normally drives per-file notifications. Best-effort: a failure here
    /// (e.g. the host isn't running) is not surfaced to the caller.
    /// </summary>
    private void NotifyVolumeContentsChanged()
    {
        try
        {
            _host.Notify([
                new()
                {
                    FileName = "\\",
                    Action = NotifyAction.Modified,
                    Filter = NotifyFilter.ChangeFileName | NotifyFilter.ChangeDirName |
                             NotifyFilter.ChangeSize | NotifyFilter.ChangeLastWrite,
                },
            ]);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to notify WinFsp of a bulk content change on {MountPoint}.", MountPoint);
        }
    }

    /// <summary>
    /// Returns a snapshot of every file and directory node currently on this disk, keyed by full
    /// path. Read-only: intended for UI views (e.g. a disk content browser) that display the
    /// disk's contents without mutating it.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown when the disk has been disposed.</exception>
    public IReadOnlyList<KeyValuePair<string, FileNode>> GetAllNodes() =>
        // Not under _autoSaveLock: a UI view calling this would otherwise freeze for as long as a
        // save holds that lock.
        ReadNodeMap(nodeMap => nodeMap.GetAllNodes());

    /// <summary>
    /// Serializes the current disk contents to <see cref="DiskOptions.PersistImagePath"/>.
    /// Does nothing if <see cref="DiskOptions.PersistImagePath"/> is <c>null</c>.
    /// </summary>
    /// <param name="progress">Optional progress reporter, updated with a fraction in [0, 1].</param>
    /// <param name="cancellationToken">
    /// Optional token to cancel the save. Checked each time <paramref name="progress"/> would be
    /// reported (per node/segment written). A cancellation leaves the disk exactly as dirty as it
    /// was before the save started — see <see cref="MemoryFileSystem.ClearDirtySince"/> — so a
    /// later save (manual or the next auto-save tick) picks up all of the disk's contents rather
    /// than just what changed after the cancellation. Unlike a genuine save failure, a cancellation
    /// does not raise <see cref="SaveFailed"/> or log an error.
    /// </param>
    public void SaveToImage(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(RamDisk));
        }

        // Serializes with the periodic auto-save tick and with Dispose's own final save and
        // NodeMap/CEK cleanup (all of which take this lock too — System.Threading.Lock supports
        // recursive re-entry by the owning thread, so Dispose's direct call to SaveToImageCore is
        // unaffected) so two saves never write to the image file at the same time.
        lock (_autoSaveLock)
        {
            // Re-checked now that the lock is held: the check above can race a concurrent
            // Dispose() that hadn't set _disposed yet when it ran. Dispose sets _disposed before
            // doing anything else, then takes this same lock for its final save and again for its
            // NodeMap/CEK cleanup (though not for the unmount in between, which doesn't touch
            // either) — so by the time this thread gets the lock, either Dispose hasn't started
            // (safe to proceed) or _disposed is already set (must bail out here instead of
            // touching state Dispose is about to, or already did, tear down).
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(RamDisk));
            }

            SaveToImageCore(progress, cancellationToken);
        }
    }

    /// <summary>
    /// Writes the image while the disk is still mounted, if disposing it now would write it (see
    /// <see cref="WillSaveOnDispose"/>). A user-initiated unmount or remount calls this first: the
    /// save inside Dispose is best-effort and runs after the volume is gone, so a failure there
    /// loses the content, whereas a failure here leaves the disk mounted.
    /// </summary>
    /// <param name="progress">Optional progress reporter, updated with a fraction in [0, 1].</param>
    /// <exception cref="ObjectDisposedException">Thrown when the disk has been disposed.</exception>
    public void SaveBeforeUnmount(IProgress<double>? progress = null)
    {
        lock (_autoSaveLock)
        {
            ThrowIfDisposed();

            // An untouched disk has nothing to lose, so it can always be unmounted.
            if (!_fs.IsDirty && IsImageUnseen())
            {
                _skipFinalSave = true;
            }

            if (!WillSaveOnDispose)
            {
                return;
            }

            // Runs while the user may be working in the app, so it leaves cores free for the UI.
            using var interactive = SaveParallelism.BeginInteractive();
            SaveToImageCore(progress, CancellationToken.None);
        }
    }

    /// <summary>
    /// Makes disposing this disk skip its final save, for a user who chose to give up the unsaved
    /// changes: the retry could otherwise succeed and overwrite the image they meant to keep.
    /// </summary>
    internal void DiscardUnsavedChanges()
    {
        lock (_autoSaveLock)
        {
            _autoSaveTimer?.Dispose();
            _autoSaveTimer = null;
            _skipFinalSave = true;
        }
    }

    /// <summary>
    /// The actual save logic behind <see cref="SaveToImage"/>, factored out so <see cref="Dispose(IProgress{double}?)"/>
    /// can perform its own final save without going through <see cref="SaveToImage"/>'s disposed
    /// check — by the time Dispose reaches its final save, <see cref="_disposed"/> has already
    /// been set. Callers must already hold <see cref="_autoSaveLock"/>.
    /// </summary>
    private void SaveToImageCore(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (Options.PersistImagePath == null)
        {
            return;
        }

        // Saved again right away rather than on the next save when the capacity grew during the
        // pass and its header could not be patched: the image just written may hold a node larger
        // than the capacity in its header, which fails to load, and with auto-save or the exit
        // save turned off nothing else would rewrite it. Each pass writes the capacity current
        // when it starts, so it only repeats if the capacity grows yet again while it runs.
        // Every pass reports to the same progress, and ImageSaved is raised once, at the end.
        SaveCapacityFix.SaveUntilHeaderMatches(
            () => SaveToImagePass(progress, cancellationToken),
            () => Logger.LogInformation(
                "Capacity of {ImagePath} changed during the save and could not be patched in place; saving again.",
                Options.PersistImagePath));

        ImageSaved?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Whether the file now at the image path is one this disk never saw (see
    /// <see cref="RamDiskSaveDecisions.WouldOverwriteUnseenImage"/>). Callers must hold
    /// <see cref="_autoSaveLock"/>.
    /// </summary>
    private bool IsImageUnseen() =>
        RamDiskSaveDecisions.WouldOverwriteUnseenImage(
            _pathWithoutImageAtMount, Options.PersistImagePath, File.Exists(Options.PersistImagePath));

    /// <summary>
    /// Refuses to touch an image this disk never saw, or its snapshots. Callers must hold
    /// <see cref="_autoSaveLock"/>.
    /// </summary>
    /// <exception cref="IOException">Thrown when <see cref="IsImageUnseen"/> holds.</exception>
    private void ThrowIfImageIsUnseen()
    {
        if (IsImageUnseen())
        {
            throw new IOException(
                $"'{Options.PersistImagePath}' appeared after this disk was mounted empty, so it was not overwritten. Unmount the disk from the app, discarding its changes, and mount it again to load that image.");
        }
    }

    /// <summary>
    /// Writes the image once for <see cref="SaveToImageCore"/>. Callers must hold
    /// <see cref="_autoSaveLock"/>.
    /// </summary>
    /// <param name="progress">Optional progress reporter, updated with a fraction in [0, 1].</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>
    /// <c>true</c> when the image is complete; <c>false</c> when the capacity grew during the
    /// write, the header could not be patched and the image has to be written again.
    /// </returns>
    private bool SaveToImagePass(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var versionAtSaveStart = _fs.CaptureMutationVersion();
        var forceFullRewrite = RamDiskSaveDecisions.ShouldForceFullRewrite(
            _cekRotatedSinceLastSave, Options.PersistImagePath, _lastSavedImagePath);

        // Read once: TryApplyOptions changes the capacity without waiting for _autoSaveLock, so it
        // can differ by the time the save ends (see FixCapacityChangedDuringSave).
        var savedCapacity = Options.CapacityBytes;

        try
        {
            ThrowIfImageIsUnseen();

            DiskImageSerializer.SaveIncremental(
                _fs.NodeMap,
                savedCapacity,
                _fs.VolumeLabel,
                // Checked non-null by SaveToImageCore; only changed under _autoSaveLock, which the caller holds.
                Options.PersistImagePath!,
                Options.CompressionLevel,
                _password is not null && _cek is not null ? new ImageEncryptionInfo(_password, _cek) : null,
                CancellableProgress.Wrap(progress, cancellationToken),
                forceFullRewrite);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogErrorThrottled(
                $"save-failed:{Options.PersistImagePath}", TimeSpan.FromMinutes(10),
                "Failed to save disk image to {ImagePath}: {Error}", Options.PersistImagePath, ex.Message);
            SaveFailed?.Invoke(this, ex);
            throw;
        }

        if (FilePathComparison.AreSame(_pathWithoutImageAtMount, Options.PersistImagePath))
        {
            _pathWithoutImageAtMount = null;
        }

        _cekRotatedSinceLastSave = false;
        LastSaveTime = DateTimeOffset.UtcNow;
        _fs.ClearDirtySince(versionAtSaveStart);
        var headerMatchesCapacity = FixCapacityChangedDuringSave(savedCapacity);
        _lastSavedImagePath = Options.PersistImagePath;
        Logger.LogInformation("Saved disk image to {ImagePath}.", Options.PersistImagePath);
        return headerMatchesCapacity;
    }

    /// <summary>
    /// Brings the header of the image just written up to a capacity that was raised while the save
    /// ran. Writes allowed by the raised capacity may already be in that image, under a header that
    /// still names the old one, and the pending apply that patches it waits for
    /// <see cref="_autoSaveLock"/>, which the snapshot written right after this save keeps holding.
    /// A lowered capacity leaves a larger header, which loads fine, so that is left to the apply.
    /// Callers must hold <see cref="_autoSaveLock"/>.
    /// </summary>
    /// <param name="savedCapacity">The capacity written into the image header.</param>
    /// <returns>
    /// <c>true</c> when the image's header is fine as it is or was patched; <c>false</c> when it
    /// could not be patched (the file could not be opened or written), in
    /// which case the disk is marked dirty and the caller must save again.
    /// </returns>
    private bool FixCapacityChangedDuringSave(ulong savedCapacity) =>
        SaveCapacityFix.TryFixHeader(
            savedCapacity,
            Options.CapacityBytes,
            capacity => DiskImageSerializer.TrySetCapacityInPlace(Options.PersistImagePath!, capacity),
            _fs.MarkMetadataDirty);

    /// <summary>
    /// Saves the disk image while holding <see cref="_autoSaveLock"/>, without unmounting.
    /// Intended for external shutdown-notification callers (e.g. Windows session-ending) that
    /// need a quick, safe save that can't race the periodic auto-save tick. Does nothing when
    /// <see cref="NeedsExitSave"/> is <c>false</c> — i.e. save-on-exit is disabled for this disk
    /// (<see cref="DiskOptions.SaveImageOnExit"/>), or the disk's content hasn't changed since the
    /// last successful save and the configured image path hasn't changed either. This keeps
    /// opted-out or unmodified disks out of the OS shutdown time budget.
    /// </summary>
    public void SaveToImageSafe()
    {
        lock (_autoSaveLock)
        {
            if (!NeedsExitSave())
            {
                return;
            }

            try
            {
                SaveToImage();
            }
            catch
            {
                // Best-effort: SaveToImage already logs the failure and raises SaveFailed.
            }
        }
    }

    /// <summary>
    /// Saves the disk image and, if snapshot retention is configured, writes a snapshot
    /// afterward. Coordinates with the periodic auto-save timer via <see cref="_autoSaveLock"/>
    /// so a manual save and a periodic auto-save never write/prune snapshots concurrently.
    /// </summary>
    /// <param name="progress">
    /// Optional progress reporter, updated with a fraction in [0, 1]. When snapshot retention is
    /// configured (see <see cref="DiskOptions.MaxSnapshotCount"/>/<see cref="DiskOptions.MaxSnapshotSizeBytes"/>)
    /// and a snapshot write may actually happen, this range is split across both the image save
    /// (the first half) and the snapshot write (the second half); otherwise the full range is
    /// given to the image save alone, so the bar doesn't stall at 50% when no snapshot work
    /// follows it.
    /// </param>
    /// <param name="cancellationToken">
    /// Optional token to cancel either the image save or the snapshot write. See
    /// <see cref="SaveToImage"/> for how cancellation interacts with the dirty flag; a snapshot
    /// write canceled mid-way leaves no partial snapshot registered (nothing is added to the
    /// snapshot index until the write completes).
    /// </param>
    public void SaveToImageWithSnapshot(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        // A save the user asked for while the app is up: leaves cores free for the UI.
        using var interactive = SaveParallelism.BeginInteractive();
        lock (_autoSaveLock)
        {
            // MappedProgress forwards straight into the caller's IProgress<double> instead of
            // wrapping it in a new Progress<double> constructed on this background thread — that
            // would capture a non-UI SynchronizationContext and route every tick through an extra,
            // unordered ThreadPool hop before it ever reached the UI-bound progress object.
            var mayWriteSnapshot = Options.PersistImagePath is not null
                && (Options.MaxSnapshotCount is not null || Options.MaxSnapshotSizeBytes is not null);

            if (mayWriteSnapshot)
            {
                SaveToImage(progress is null ? null : new MappedProgress(progress, 0.5, 0.0), cancellationToken);
                TryWriteSnapshot(progress is null ? null : new MappedProgress(progress, 0.5, 0.5), cancellationToken);
            }
            else
            {
                SaveToImage(progress, cancellationToken);
                TryWriteSnapshot(cancellationToken: cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(1.0);
        }
    }

    /// <summary>
    /// Sets, changes, or removes this disk's password. Passing a non-null value when the disk is
    /// not yet encrypted generates a fresh content-encryption key (CEK) and deletes all of this
    /// disk's existing snapshots, which were written in plaintext and would otherwise stay readable
    /// on disk after the user asked for encryption; passing a non-null value
    /// when it is already encrypted only changes the password used to wrap the existing CEK, so
    /// previously written node data and snapshot blobs remain valid without re-encryption.
    /// Passing <see langword="null"/> removes password protection and discards the CEK — because
    /// historical snapshot blobs are encrypted with that CEK and cannot be recovered once it is
    /// discarded, this also deletes all of this disk's snapshots via
    /// <see cref="SnapshotManager.DeleteAllSnapshots"/>. Marks the disk dirty so the change takes
    /// effect on the next save.
    /// </summary>
    /// <param name="newPassword">The new password, or <see langword="null"/> to remove protection.</param>
    /// <exception cref="IOException">
    /// Thrown when the snapshots that must be deleted with the change cannot all be deleted: the
    /// plaintext ones when encrypting a previously unencrypted disk (it is left unencrypted), or
    /// the encrypted ones when removing an encrypted disk's password (it stays encrypted).
    /// </exception>
    public void SetPassword(string? newPassword)
    {
        lock (_autoSaveLock)
        {
            // Without this, a call that lost the race with Dispose would generate a CEK nothing
            // ever zeroes, or delete every snapshot of a disk that is no longer mounted.
            ThrowIfDisposed();

            if (newPassword is not null)
            {
                if (RamDiskSaveDecisions.ShouldGenerateNewCek(_cek))
                {
                    // The snapshots deleted below would belong to that other image.
                    ThrowIfImageIsUnseen();

                    // Nothing is committed until the plaintext snapshots are gone: if deleting
                    // them fails, a CEK assigned first would leave the disk holding a key but no
                    // password, so later saves stay plaintext while new snapshots are encrypted
                    // under a key nothing wraps, and a retry would skip the deletion entirely.
                    // DeleteAllSnapshots only logs individual failures, so a leftover (e.g. a
                    // locked index file) must be turned into an error here; otherwise the disk
                    // would report itself encrypted while plaintext snapshot data stays on disk.
                    var newCek = DiskImageSerializer.GenerateCek();
                    try
                    {
                        if (Options.PersistImagePath is { } plaintextPath &&
                            !SnapshotManager.DeleteAllSnapshots(plaintextPath))
                        {
                            throw new IOException(
                                $"Could not delete the existing unencrypted snapshots of '{plaintextPath}'; the password was not set.");
                        }
                    }
                    catch
                    {
                        System.Security.Cryptography.CryptographicOperations.ZeroMemory(newCek);
                        throw;
                    }

                    _cek = newCek;
                    _cekRotatedSinceLastSave = true;
                }

                _password = newPassword;
            }
            else
            {
                // Only an encrypted disk has snapshots that become unrecoverable with the CEK;
                // a disk that was never encrypted keeps its still-valid plaintext snapshots.
                // Deleted before the CEK is discarded, and a leftover (e.g. a locked file) is an
                // error just like on the encrypting path: blobs left behind under the old key
                // would otherwise be reused by later snapshots after a new key is generated, and
                // then fail to decrypt on restore.
                if (_cek is not null && Options.PersistImagePath is { } path &&
                    !SnapshotManager.DeleteAllSnapshots(path))
                {
                    throw new IOException(
                        $"Could not delete the existing encrypted snapshots of '{path}'; the password was not removed.");
                }

                if (_cek is not null)
                {
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(_cek);
                }

                _password = null;
                _cek = null;
            }

            _fs.MarkMetadataDirty();
        }
    }

    /// <summary>
    /// Applies the options <paramref name="edit"/> computes from the current ones to the live disk
    /// without unmounting. <paramref name="edit"/> runs once, after any other apply in flight has
    /// finished, so the fields it does not change keep whatever that apply set; a volume label
    /// renamed in Explorer meanwhile is kept too unless the edit changed the label itself.
    /// Only <see cref="DiskOptions.VolumeLabel"/>, <see cref="DiskOptions.CapacityBytes"/>,
    /// <see cref="DiskOptions.AutoMount"/>, <see cref="DiskOptions.PersistImagePath"/>,
    /// <see cref="DiskOptions.AutoSaveIntervalMinutes"/>, <see cref="DiskOptions.CompressionLevel"/>,
    /// <see cref="DiskOptions.MaxSnapshotCount"/>, and <see cref="DiskOptions.MaxSnapshotSizeBytes"/>
    /// may be changed this way.
    /// <see cref="DiskOptions.MountPoint"/> and <see cref="DiskOptions.ReadOnly"/> require a
    /// full unmount/remount.
    /// </summary>
    /// <param name="edit">
    /// Computes the options to apply from the current ones. Returning the instance it was given
    /// (or equal options) changes nothing and does not wait for a save in progress. Runs at most
    /// once, and always when the method returns <c>true</c>.
    /// </param>
    /// <param name="change">
    /// Set when the method returns <c>true</c>: the options <paramref name="edit"/> ran on and the
    /// ones it computed, so callers need not capture them from inside the edit.
    /// </param>
    /// <param name="error">
    /// Set to a human-readable message when the method returns <c>false</c>.
    /// </param>
    /// <returns>
    /// <c>true</c> on success; <c>false</c>, with nothing changed, when the disk is already being
    /// disposed, the options are invalid, or the capacity reduction is rejected because current
    /// usage exceeds the requested capacity.
    /// </returns>
    /// <remarks>
    /// An exception thrown before the new options are published propagates; the capacity and
    /// volume label already changed in memory are taken back first, so the disk keeps its
    /// previous options.
    /// </remarks>
    public bool TryApplyOptions(
        Func<DiskOptions, DiskOptions> edit,
        [NotNullWhen(true)] out OptionsChange? change,
        [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(edit);
        change = null;

        // Serializes concurrent applies (saves never take it), so the capacity published in phase 1
        // and the full options published in phase 2 can't interleave between two callers. Dispose
        // waits for it before its final save, so an apply admitted below always completes on a
        // disk whose node map is still alive, and the final save sees all of it.
        lock (_applyOptionsLock)
        {
            // Without this, a call that lost the race with Dispose would re-arm the auto-save
            // timer on a disk that is already gone. Past this point disposal no longer stops the
            // apply: Dispose waits for it, and failing halfway would leave phase 1 applied.
            if (IsDisposed)
            {
                error = DisposedError;
                return false;
            }

            var oldOptions = Options;
            var newOptions = edit(oldOptions);

            // Nothing to apply (an edit that found nothing left to change): returned before phase
            // 2, which would otherwise wait for a save that may take a long time, for no change.
            if (newOptions == oldOptions)
            {
                change = new(oldOptions, newOptions);
                error = null;
                return true;
            }

            // An archive-sourced disk is read-only and never saved; giving it an image path too
            // would make the saved profile unmountable (Create rejects the combination).
            if (newOptions.SourceArchivePath != null && newOptions.PersistImagePath != null)
            {
                error = "A disk mounted from an archive cannot also have an image path.";
                return false;
            }

            // The name comparison is built into the node map and the mounted volume, so it cannot
            // follow an option change; the caller remounts instead.
            if (newOptions.CaseSensitive != oldOptions.CaseSensitive)
            {
                error = "Changing case sensitivity requires remounting the disk.";
                return false;
            }

            var capacityChanged = newOptions.CapacityBytes != oldOptions.CapacityBytes;

            // Phase 1: the in-memory capacity change, deliberately outside _autoSaveLock. A save
            // can hold that lock for a very long time on a big disk, and the new capacity must
            // not wait for it: the UI reads it from Options, which is published here.
            if (capacityChanged && !TryApplyCapacity(newOptions.CapacityBytes, out error))
            {
                return false;
            }

            // Phase 2: everything that touches the image file or the timer, under the save lock.
            // Not stopped by a Dispose that started meanwhile: its final save waits for this
            // apply, and a timer re-armed here is disposed again by its teardown.
            lock (_autoSaveLock)
            {
                var labelUpdated = false;
                var published = false;
                bool needsHeaderSave;
                try
                {
                    var persistedHeaderChanged = false;

                    if (newOptions.VolumeLabel != oldOptions.VolumeLabel)
                    {
                        _fs.UpdateVolumeLabel(newOptions.VolumeLabel);
                        labelUpdated = true;
                        persistedHeaderChanged = true;
                    }

                    if (newOptions.CompressionLevel != oldOptions.CompressionLevel)
                    {
                        persistedHeaderChanged = true;
                    }

                    // A capacity change alone is patched into the existing image's header right
                    // away, so the exit save does not have to copy the whole image for it. Anything
                    // else that lives in the header, or a patch that is not possible (the
                    // serializer turns I/O failures into a refusal), falls back to the dirty mark.
                    needsHeaderSave = persistedHeaderChanged || (capacityChanged && !TryPatchImageCapacity(oldOptions, newOptions));

                    if (needsHeaderSave)
                    {
                        // Capacity and label live in the image header; without a dirty mark the
                        // next save is skipped and a remount reads the stale header value.
                        _fs.MarkMetadataDirty();
                    }

                    // Merged into whatever Options is now instead of replacing it with a snapshot
                    // taken before the wait for _autoSaveLock: a label renamed in Explorer
                    // meanwhile survives unless this edit changed the label itself.
                    UpdateOptions(current => newOptions with
                    {
                        VolumeLabel = RamDiskSaveDecisions.MergeVolumeLabel(oldOptions.VolumeLabel, newOptions.VolumeLabel, current.VolumeLabel),
                    });
                    published = true;
                }
                catch (Exception) when (!published)
                {
                    // Not handled here, only undone: the options were not published, so the
                    // capacity and label changed above are taken back before the exception goes on.
                    UndoUnpublishedApply(oldOptions, newOptions, capacityChanged, labelUpdated);
                    throw;
                }

                // Re-armed only when the schedule or the snapshot limits changed or a header save
                // is pending: a restart fires an immediate save, which would otherwise hold the
                // lock again right after every unrelated edit.
                if (RamDiskSaveDecisions.AutoSaveTimerNeedsRestart(
                    RamDiskSaveDecisions.AutoSaveInterval(oldOptions),
                    oldOptions.PersistImagePath,
                    RamDiskSaveDecisions.AutoSaveInterval(newOptions),
                    newOptions.PersistImagePath,
                    needsHeaderSave,
                    RamDiskSaveDecisions.SnapshotLimitsChanged(oldOptions, newOptions)))
                {
                    ConfigureAutoSaveTimer();
                }

                change = new(oldOptions, newOptions);
                error = null;
                return true;
            }
        }
    }

    /// <summary>
    /// Takes back what phase 2 of <see cref="TryApplyOptions"/> changed before it failed: the
    /// file system's volume label and the in-memory capacity from phase 1. The disk is marked dirty
    /// as well, because the image header may already have been patched to the abandoned capacity.
    /// Callers must hold <see cref="_applyOptionsLock"/> and <see cref="_autoSaveLock"/>.
    /// </summary>
    /// <param name="oldOptions">The options before the apply.</param>
    /// <param name="newOptions">The options the apply was making.</param>
    /// <param name="capacityChanged">Whether phase 1 changed the capacity.</param>
    /// <param name="labelUpdated">Whether the file system's volume label was already changed.</param>
    private void UndoUnpublishedApply(DiskOptions oldOptions, DiskOptions newOptions, bool capacityChanged, bool labelUpdated) =>
        UnpublishedApplyRollback.Undo(
            labelUpdated,
            capacityChanged,
            () => _fs.UpdateVolumeLabel(oldOptions.VolumeLabel),
            () => TryApplyCapacity(oldOptions.CapacityBytes, out var revertError) ? null : revertError,
            // Only a shrink back can be refused (usage grew past the old capacity meanwhile); the
            // larger capacity then stays, published, which still agrees with the file system.
            revertError => Logger.LogWarning(
                "Could not take back the capacity of {MountPoint} from {NewCapacity} to {OldCapacity} bytes: {Error}",
                oldOptions.MountPoint, newOptions.CapacityBytes, oldOptions.CapacityBytes, revertError),
            _fs.MarkMetadataDirty);

    /// <summary>
    /// Changes the in-memory capacity and publishes it in <see cref="Options"/> without waiting for
    /// <see cref="_autoSaveLock"/>, in the order <see cref="CapacityChangeSequence"/> sets. Callers
    /// must hold <see cref="_applyOptionsLock"/>, which keeps
    /// <see cref="Dispose(IProgress{double}?)"/> from tearing down the node map underneath it.
    /// </summary>
    /// <param name="capacityBytes">The new capacity in bytes.</param>
    /// <param name="error">Set to a human-readable message when the method returns <c>false</c>.</param>
    /// <returns>
    /// <c>true</c> when the capacity is applied; <c>false</c>, with nothing changed, when current
    /// usage exceeds it.
    /// </returns>
    private bool TryApplyCapacity(ulong capacityBytes, [NotNullWhen(false)] out string? error)
    {
        var oldCapacity = Options.CapacityBytes;
        if (CapacityChangeSequence.TryApply(
            oldCapacity,
            capacityBytes,
            publish: capacity =>
            {
                UpdateOptions(current => current with { CapacityBytes = capacity });

                // After publishing and, for growth, before the ceiling is raised (see
                // CapacityChangeSequence), so a snapshot being written sees every capacity that
                // could have let data into it.
                _capacityPeak.Raise(capacity);
            },
            setCeiling: _fs.TryUpdateCapacity))
        {
            error = null;
            return true;
        }

        error = capacityBytes < oldCapacity
            ? $"Cannot reduce capacity: current usage ({UsedBytes:N0} bytes) exceeds the requested capacity ({capacityBytes:N0} bytes)."
            : $"Cannot change capacity to {capacityBytes:N0} bytes.";
        return false;
    }

    /// <summary>
    /// Blocks until an options apply in flight has finished. Called by
    /// <see cref="Dispose(IProgress{double}?)"/> after it set <see cref="_disposed"/>, so no new
    /// apply can start afterwards. Must not be called while holding <see cref="_autoSaveLock"/>,
    /// which such an apply may be waiting for.
    /// </summary>
    private void WaitForPendingApplyOptions()
    {
        lock (_applyOptionsLock)
        {
            // Nothing to do: acquiring the lock is the wait.
        }
    }

    /// <summary>
    /// Records a changed capacity in the header of the image this disk was last saved to or loaded
    /// from, without rewriting the image, as far as
    /// <see cref="RamDiskSaveDecisions.CanPatchImageCapacity"/> and the serializer's own checks
    /// allow. Callers must hold <see cref="_autoSaveLock"/> so no save is writing the file.
    /// </summary>
    /// <param name="oldOptions">The options in effect before the change being applied.</param>
    /// <param name="newOptions">The options being applied.</param>
    /// <returns>
    /// <see langword="true"/> when the image now records the new capacity; <see langword="false"/>
    /// when the caller must mark the disk dirty so the next save writes it.
    /// </returns>
    private bool TryPatchImageCapacity(DiskOptions oldOptions, DiskOptions newOptions)
    {
        if (!RamDiskSaveDecisions.CanPatchImageCapacity(
            oldOptions.PersistImagePath,
            newOptions.PersistImagePath,
            _lastSavedImagePath,
            newOptions.SaveImageOnExit,
            newOptions.ReadOnly))
        {
            return false;
        }

        return DiskImageSerializer.TrySetCapacityInPlace(
            oldOptions.PersistImagePath!,
            newOptions.CapacityBytes,
            // A decrease is only safe when the image is exactly the disk: not dirty, and holding as
            // many nodes as memory does (it holds more if the load dropped damaged nodes).
            nodeCountForDecrease: _fs.IsDirty ? null : _fs.NodeMap.Count);
    }

    /// <summary>
    /// Replaces this disk's entire contents with a copy of <paramref name="source"/>'s current
    /// contents. Existing files on this disk are discarded.
    /// </summary>
    /// <param name="source">The disk to copy content from.</param>
    /// <param name="error">Set to a human-readable message when the method returns <c>false</c>.</param>
    /// <returns>
    /// <c>true</c> on success; <c>false</c> when this disk is read-only or its capacity is
    /// smaller than the source disk's used bytes.
    /// </returns>
    public bool TryCloneFrom(RamDisk source, out string? error)
    {
        // Locks both disks' _autoSaveLock, in a stable order by _instanceId, so source can't be
        // concurrently mutated by its own auto-save/format/etc. while its node map is copied, and
        // so a clone running the other way between the same two disks at the same time can't
        // deadlock on the two locks.
        var (first, second) = _instanceId < source._instanceId ? (this, source) : (source, this);

        lock (first._autoSaveLock)
        {
            lock (second._autoSaveLock)
            {
                if (IsDisposed || source.IsDisposed)
                {
                    error = DisposedError;
                    return false;
                }

                if (!_fs.TryReplaceContents(source._fs.NodeMap, out error))
                {
                    return false;
                }
            }
        }

        NotifyVolumeContentsChanged();
        return true;
    }

    /// <summary>
    /// Resolves the underlying NT device path (e.g. <c>\Device\Volume{GUID}</c>) that this disk's
    /// drive-letter mount point currently maps to, via <c>QueryDosDevice</c>. Read-only and
    /// non-privileged, but it must be called from the user's own session — the drive-letter
    /// symlink WinFsp created lives in that session's DOS-device namespace, so a SYSTEM process
    /// could not resolve it. The result is handed to the helper service to publish a global
    /// symlink.
    /// </summary>
    /// <param name="devicePath">
    /// On success, the resolved NT device path; otherwise <c>null</c>.
    /// </param>
    /// <returns>
    /// <c>true</c> if the mount point is a drive letter that resolved to a device path;
    /// <c>false</c> otherwise.
    /// </returns>
    public bool TryGetVolumeDevicePath(out string? devicePath)
    {
        devicePath = null;

        var mountPoint = MountPoint;
        if (!IsDriveLetter(mountPoint))
        {
            return false;
        }

        var buffer = new char[1024];
        var length = QueryDosDevice(mountPoint, buffer, (uint)buffer.Length);
        if (length == 0)
        {
            return false;
        }

        // QueryDosDevice returns a double-null-terminated list; the first entry is the target.
        devicePath = new string(buffer, 0, (int)length).Split('\0', 2)[0];
        return devicePath.Length > 0;
    }

    /// <summary>
    /// Replaces this disk's live contents with those stored in the snapshot at
    /// <paramref name="snapshotPath"/>. The replacement is marked dirty and will be persisted
    /// on the next save/auto-save tick; it is not written to
    /// <see cref="DiskOptions.PersistImagePath"/> immediately.
    /// </summary>
    /// <param name="snapshotPath">Path to the snapshot index file to restore from.</param>
    /// <param name="error">Set to a human-readable message when the method returns <c>false</c>.</param>
    /// <returns>
    /// <c>true</c> on success; <c>false</c> when the disk is read-only, the snapshot exceeds
    /// this disk's capacity, or the snapshot file could not be read.
    /// </returns>
    public bool TryRestoreFromSnapshot(string snapshotPath, out string? error)
    {
        lock (_autoSaveLock)
        {
            if (IsDisposed)
            {
                error = DisposedError;
                return false;
            }

            try
            {
                // The loaded map is ours alone, so its nodes are adopted rather than copied again.
                var nodeMap = SnapshotManager.LoadSnapshot(snapshotPath, out _, out _, _cek, Options.CaseSensitive);
                if (!_fs.TryReplaceContents(nodeMap, out error, adoptNodes: true))
                {
                    return false;
                }

                NotifyVolumeContentsChanged();
                return true;
            }
            catch (InvalidDataException ex) when (!Options.CaseSensitive && CaseCollision.IsCaseCollision(ex))
            {
                error = $"{ex.Message} Turn on case-sensitive names for this disk and try again.";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }

    /// <summary>
    /// Determines the capacity a disk should mount with given its configured capacity and the
    /// actual bytes allocated by a loaded image, raising the configured value when the image's
    /// content would otherwise exceed it.
    /// </summary>
    internal static ulong ResolveEffectiveCapacity(ulong configuredCapacity, ulong actualUsed) =>
        Math.Max(configuredCapacity, actualUsed);

    /// <summary>
    /// Throws <see cref="ObjectDisposedException"/> once <see cref="Dispose(IProgress{double}?)"/>
    /// has started. Callers check this while holding <see cref="_autoSaveLock"/>, so an operation
    /// either runs entirely before Dispose's final save and cleanup or is rejected here.
    /// </summary>
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(IsDisposed, this);

    /// <summary>
    /// Whether <see cref="Dispose(IProgress{double}?)"/> has started. The <c>Try*</c> operations
    /// check this under <see cref="_autoSaveLock"/> and report <see cref="DisposedError"/> instead
    /// of throwing, keeping their "return false with an error" contract.
    /// </summary>
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Error reported by the <c>Try*</c> operations when the disk was disposed before they ran.
    /// </summary>
    private const string DisposedError = "The disk is no longer mounted.";

    /// <summary>
    /// Sets the WinFsp volume parameters shared by every disk.
    /// </summary>
    /// <param name="host">The host to configure before it is mounted.</param>
    /// <param name="caseSensitive">
    /// Whether the volume treats names that differ only by case as different files; must match the
    /// file system's node map.
    /// </param>
    private static void ConfigureHost(FileSystemHost host, bool caseSensitive)
    {
        host.SectorSize = (ushort)FileNode.AllocationUnit;
        host.SectorsPerAllocationUnit = 1;
        host.MaxComponentLength = 255;
        host.FileSystemName = "NTFS";
        host.CasePreservedNames = true;
        host.CaseSensitiveSearch = caseSensitive;
        host.UnicodeOnDisk = true;
        host.PersistentAcls = true;
        // Symbolic links and junctions: WinFsp resolves them against MemoryFileSystem's reparse
        // callbacks. The access check is off, as in the official memfs sample, so an unprivileged
        // process can traverse a link without being checked against the link's own descriptor.
        host.ReparsePoints = true;
        host.ReparsePointsAccessCheck = false;
        // Alternate data streams (file:Zone.Identifier, ...), each stored as its own node.
        host.NamedStreams = true;
        host.FileInfoTimeout = 1000;
        // Only invoke the Cleanup callback when a file was actually modified. Read-only opens (the
        // common read-after-write and random-read path) then skip the user-mode Cleanup round-trip
        // entirely, shrinking WinFsp's per-handle overhead. Matches the official WinFsp memfs sample.
        host.PostCleanupWhenModifiedOnly = true;
        host.VolumeCreationTime = (ulong)DateTimeOffset.UtcNow.ToFileTime();
        host.VolumeSerialNumber = (uint)Random.Shared.Next(int.MaxValue / 2);
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="mountPoint"/> is a Windows drive-letter path
    /// of the form <c>X:</c> (single letter followed by a colon).
    /// </summary>
    private static bool IsDriveLetter(string mountPoint) => MountPointValidator.IsDriveLetter(mountPoint);

    /// <summary>
    /// Broadcasts a <c>EventDriveAdd</c> Shell change notification so that Windows Explorer
    /// immediately refreshes and shows the newly mounted drive letter.
    /// </summary>
    /// <param name="mountPoint">Drive-letter mount point in the form <c>X:</c>.</param>
    private static void NotifyShellDriveAdded(string mountPoint)
    {
        // Shell expects the path to end with a backslash.
        var path = mountPoint.TrimEnd('\\') + '\\';
        SHChangeNotify(EventDriveAdd, FlagPath | FlagFlush, path, null);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern uint QueryDosDevice(string deviceName, char[] targetPath, uint max);

    /// <summary>
    /// Resolves the effective capacity for a just-loaded <paramref name="nodeMap"/> against
    /// <paramref name="configuredCapacity"/> via <see cref="ResolveEffectiveCapacity"/>, and — if
    /// that raised the capacity — updates <paramref name="options"/> in place to the new value and
    /// reports the original in <paramref name="originalCapacity"/>. Shared by <see cref="Create"/>'s
    /// archive-import and image-load branches.
    /// </summary>
    private static ulong ResolveAndApplyCapacity(
        FileNodeMap nodeMap, ulong configuredCapacity, ref DiskOptions options, out ulong? originalCapacity)
    {
        var actualUsed = nodeMap.GetTotalAllocated();
        var capacity = ResolveEffectiveCapacity(configuredCapacity, actualUsed);
        originalCapacity = capacity != configuredCapacity ? configuredCapacity : null;

        if (originalCapacity.HasValue)
        {
            options = options with
            {
                CapacityBytes = capacity
            };
        }

        return capacity;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Auto)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, string? dwItem1, string? dwItem2);

    /// <summary>
    /// Polls <see cref="System.IO.DriveInfo.GetDrives"/> until the drive letter described by
    /// <paramref name="mountPoint"/> is reported by the OS, or a 2.5-second timeout elapses.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the drive became visible; <c>false</c> when the timeout expired.
    /// </returns>
    private static bool WaitForDriveVisible(string mountPoint)
    {
        for (var attempt = 0; attempt < 25; attempt++)
        {
            Thread.Sleep(100);

            foreach (var drive in DriveInfo.GetDrives())
            {
                if (string.Equals(
                    drive.Name.TrimEnd('\\'),
                    mountPoint,
                    StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// (Re)starts the periodic auto-save timer based on the current <see cref="Options"/>,
    /// or stops it when auto-save is disabled or no image path is configured. The first save
    /// fires immediately (on a background thread) so that enabling auto-save via create/edit
    /// captures the current contents right away instead of waiting a full interval.
    /// </summary>
    private void ConfigureAutoSaveTimer()
    {
        _autoSaveTimer?.Dispose();
        _autoSaveTimer = null;

        if (Options.AutoSaveIntervalMinutes is { } minutes and > 0 &&
            Options.PersistImagePath != null)
        {
            var interval = TimeSpan.FromMinutes(minutes);
            if (interval > MaxAutoSaveInterval)
            {
                interval = MaxAutoSaveInterval;
            }

            _autoSaveTimer = new(_ => TryAutoSave(), null, TimeSpan.Zero, interval);
        }
    }

    /// <summary>
    /// Compares the disk's current contents against the most recently written snapshot of
    /// <paramref name="mainImagePath"/>, if one exists. See
    /// <see cref="RamDiskSaveDecisions.IsUnchangedSinceLatestSnapshot"/> for the decision logic.
    /// </summary>
    private bool IsUnchangedSinceLatestSnapshot(string mainImagePath) =>
        RamDiskSaveDecisions.IsUnchangedSinceLatestSnapshot(mainImagePath, _fs.NodeMap);

    /// <summary>
    /// Whether an exit/shutdown save should run. Used by <see cref="Dispose()"/> and
    /// <see cref="SaveToImageSafe"/> so a disk with save-on-exit disabled is left untouched when
    /// the app exits or Windows shuts down, while periodic auto-save is unaffected. See
    /// <see cref="RamDiskSaveDecisions.NeedsExitSave"/> for the decision logic.
    /// </summary>
    private bool NeedsExitSave() => RamDiskSaveDecisions.NeedsExitSave(Options.SaveImageOnExit, NeedsSave());

    /// <summary>
    /// Gets whether disposing this disk right now would write its image (see
    /// <see cref="RamDiskSaveDecisions.WillSaveOnDispose"/>). A snapshot for progress display; the
    /// answer can change if the disk is modified later.
    /// </summary>
    public bool WillSaveOnDispose =>
        RamDiskSaveDecisions.WillSaveOnDispose(Options.PersistImagePath, _skipFinalSave, Options.SaveImageOnExit, NeedsSave());

    /// <summary>
    /// Whether a save would actually write anything. Shared by <see cref="SaveToImageSafe"/> and
    /// <see cref="TryAutoSave"/> so both skip saving under the same condition. See
    /// <see cref="RamDiskSaveDecisions.NeedsSave"/> for the decision logic.
    /// </summary>
    private bool NeedsSave() => RamDiskSaveDecisions.NeedsSave(_fs.IsDirty, Options.PersistImagePath, _lastSavedImagePath);

    private void OnContentAccessed(bool isWrite) => ContentAccessed?.Invoke(isWrite);

    /// <summary>
    /// Forwards <see cref="MemoryFileSystem.WriteRejected"/> as <see cref="WriteRejected"/>.
    /// </summary>
    /// <param name="reason">Why the write was refused.</param>
    /// <param name="reportFailure">Whether a failure raises <see cref="SaveFailed"/>.</param>
    private void OnWriteRejected(WriteRejectionReason reason) => WriteRejected?.Invoke(reason);

    /// <summary>
    /// Saves the disk image on the periodic timer tick, swallowing any exception so a failed
    /// save does not affect the mounted disk or crash the timer thread. If the previous tick's
    /// saving is still running, this tick is skipped instead of running concurrently with it.
    /// Skips the save entirely (no disk I/O) when the disk's content has not changed since the
    /// last successful save and the configured image path hasn't changed either.
    /// </summary>
    private void TryAutoSave()
    {
        if (!_autoSaveLock.TryEnter())
        {
            return;
        }

        try
        {
            // A tick already running when the timer was disposed must not write for a disk that
            // is going away; only SaveToImage checks that itself.
            if (IsDisposed)
            {
                return;
            }

            var needsSave = NeedsSave();
            if (RamDiskSaveDecisions.HasAutoSaveWork(needsSave, _snapshotFailed))
            {
                // Runs while the user may be working in the app, so it leaves cores free for the UI.
                using var interactive = SaveParallelism.BeginInteractive();
                if (needsSave)
                {
                    SaveToImage();
                    TryWriteSnapshot();
                }
                else
                {
                    // The failure was reported when it happened; repeating it on every tick
                    // would notify the user for as long as the cause lasts.
                    TryWriteSnapshot(reportFailure: false);

                    // The retry succeeded, which ends the failure reported for it.
                    ImageSaved?.Invoke(this, EventArgs.Empty);
                }
            }
        }
        catch
        {
            // Best-effort periodic save.
        }
        finally
        {
            _autoSaveLock.Exit();
        }
    }

    /// <summary>
    /// Writes a timestamped snapshot copy of the just-saved image and prunes older snapshots
    /// per <see cref="DiskOptions.MaxSnapshotCount"/>/<see cref="DiskOptions.MaxSnapshotSizeBytes"/>.
    /// Does nothing if no image path is configured, neither snapshot limit is set, or the disk's
    /// contents are identical to the most recent existing snapshot (checked cheaply via stored
    /// SHA-256 hashes, without reading any blob) — this keeps a disk that gets saved repeatedly
    /// without real content changes (e.g. every mount's immediate first auto-save tick) from
    /// accumulating redundant, identical snapshots. Must be called while
    /// <see cref="_autoSaveLock"/> is held.
    /// </summary>
    private void TryWriteSnapshot(IProgress<double>? progress = null, CancellationToken cancellationToken = default, bool reportFailure = true)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (Options.PersistImagePath is not { } path ||
            (Options.MaxSnapshotCount is null && Options.MaxSnapshotSizeBytes is null) ||
            IsUnchangedSinceLatestSnapshot(path))
        {
            _snapshotFailed = false;
            progress?.Report(1.0);
            return;
        }

        try
        {
            // The header gets the capacity's peak during the write, read once every node is
            // written: TryApplyOptions can grow the capacity meanwhile without waiting for
            // _autoSaveLock, and a node the larger capacity let in would exceed the capacity read
            // at the start and fail to load.
            using var capacityWatch = _capacityPeak.Start(() => Options.CapacityBytes);
            SnapshotManager.WriteSnapshot(
                _fs.NodeMap,
                capacityWatch.Peak,
                _fs.VolumeLabel,
                path,
                DateTimeOffset.UtcNow,
                Options.CompressionLevel,
                _cek,
                CancellableProgress.Wrap(progress, cancellationToken),
                finalCapacityBytes: () => capacityWatch.Peak);

            SnapshotManager.Prune(path, Options.MaxSnapshotCount, Options.MaxSnapshotSizeBytes);
            _snapshotFailed = false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _snapshotFailed = true;
            if (reportFailure)
            {
                SaveFailed?.Invoke(this, ex);
            }

            throw;
        }
    }

    private sealed class MappedProgress(IProgress<double> inner, double scale, double offset) : IProgress<double>
    {
        public void Report(double value) => inner.Report(offset + (value * scale));
    }
}
