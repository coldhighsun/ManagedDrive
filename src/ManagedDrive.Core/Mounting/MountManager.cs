namespace ManagedDrive.Core.Mounting;

/// <summary>
/// Manages the collection of active <see cref="RamDisk"/> instances.
/// Thread-safe; raises events when disks are mounted or unmounted.
/// Dispose to unmount all active disks.
/// </summary>
public sealed class MountManager : IDisposable
{
    private static readonly ILogger<MountManager> Logger = AppLog.CreateLogger<MountManager>();

    private readonly Dictionary<string, RamDisk> _disks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Mount points currently being mounted by an in-flight <see cref="Mount"/> call, i.e.
    /// reserved but not yet in <see cref="_disks"/>. Closes the race where two concurrent
    /// <see cref="Mount"/> calls for the same mount point would otherwise both pass a
    /// point-in-time check against <see cref="_disks"/> and both proceed to actually mount a
    /// disk before either is registered.
    /// </summary>
    private readonly HashSet<string> _reservedMountPoints = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _syncRoot = new();

    /// <summary>
    /// One task per <see cref="Unmount"/> call whose disk has already left <see cref="_disks"/> but
    /// is still being disposed (and so possibly still saving). Guarded by <see cref="_syncRoot"/>.
    /// <see cref="Dispose(Action{RamDisk, double}?)"/> waits for these, since it can
    /// no longer see those disks and would otherwise let the process exit mid-save.
    /// </summary>
    private readonly List<Task> _unmountsInFlight = [];

    /// <summary>
    /// Set under <see cref="_syncRoot"/> by <see cref="Dispose(Action{RamDisk, double}?)"/>.
    /// A <see cref="Mount"/> still in flight when it's set disposes its own disk instead of
    /// registering it, since the disposal has already taken the list of disks to unmount.
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// Completes when the first <see cref="Dispose(Action{RamDisk, double}?)"/> call has finished
    /// saving and unmounting; <c>null</c> until one starts. Guarded by <see cref="_syncRoot"/>.
    /// </summary>
    private TaskCompletionSource? _disposal;

    /// <summary>
    /// How often <see cref="_activityPollTimer"/> checks for activity recorded by
    /// <see cref="OnDiskContentAccessed"/> and, if any, raises <see cref="ActivityDetected"/>.
    /// </summary>
    private static readonly TimeSpan ActivityPollInterval = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Set (lock-free) by <see cref="OnDiskContentAccessed"/>, which runs on WinFsp driver
    /// threads; consumed by <see cref="PollActivity"/>. <see cref="ActivityDetected"/> is raised
    /// from the poll timer rather than directly from <see cref="OnDiskContentAccessed"/> so a
    /// slow or throwing subscriber can never stall a WinFsp driver thread.
    /// </summary>
    private int _pendingRead;

    /// <summary>
    /// Set (lock-free) by <see cref="OnDiskContentAccessed"/>; consumed by
    /// <see cref="PollActivity"/>. See <see cref="_pendingRead"/>.
    /// </summary>
    private int _pendingWrite;

    /// <summary>
    /// Periodically drains <see cref="_pendingRead"/>/<see cref="_pendingWrite"/> and raises
    /// <see cref="ActivityDetected"/> from a timer thread.
    /// </summary>
    private readonly Timer _activityPollTimer;

    /// <summary>
    /// Raised at most once per <see cref="ActivityPollInterval"/> when any mounted disk's content
    /// was read or written since the last tick, with whether anything was read and whether anything
    /// was written (both can be <c>true</c>). Raised from a timer thread, never from a WinFsp
    /// driver thread.
    /// </summary>
    public event Action<bool, bool>? ActivityDetected;

    /// <summary>
    /// Raised on the thread that called <see cref="Mount"/> after a disk is successfully mounted.
    /// </summary>
    public event EventHandler<RamDisk>? DiskMounted;

    /// <summary>
    /// Raised on the thread that called <see cref="Unmount"/> after a disk is unmounted.
    /// </summary>
    public event EventHandler<RamDisk>? DiskUnmounted;

    /// <summary>
    /// Creates a <see cref="MountManager"/> and starts its background activity-poll timer.
    /// </summary>
    public MountManager()
    {
        _activityPollTimer = new(_ => PollActivity(), null, ActivityPollInterval, ActivityPollInterval);
    }

    /// <summary>
    /// Unmounts and disposes all active disks.
    /// </summary>
    public void Dispose() => Dispose(null);

    /// <summary>
    /// Unmounts and disposes all active disks, as <see cref="Dispose()"/>, but reports save
    /// progress via <paramref name="onProgress"/>: the disk currently being saved and that disk's
    /// own save fraction in [0, 1]. Disks are saved concurrently (bounded by half the processor
    /// count, since each disk's own save already parallelizes its Zstd compression internally), so
    /// <paramref name="onProgress"/> may be invoked from multiple threads at once, and a value
    /// reported later can be delivered earlier — it must be thread-safe and must not assume order
    /// (keep the highest fraction seen per disk). It should return quickly.
    /// </summary>
    /// <remarks>
    /// A call made while another one is still running waits for that one instead of returning
    /// early, so no caller can let the process exit mid-save.
    /// </remarks>
    /// <param name="onProgress">Optional progress callback.</param>
    public void Dispose(Action<RamDisk, double>? onProgress)
    {
        _activityPollTimer.Dispose();

        List<RamDisk> all;
        Task[] pendingUnmounts;

        Task? earlier;
        TaskCompletionSource? disposal = null;

        lock (_syncRoot)
        {
            earlier = _disposal?.Task;
            if (earlier is null)
            {
                _disposal = disposal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            _disposed = true;
            all = [.. _disks.Values];
            _disks.Clear();
            pendingUnmounts = [.. _unmountsInFlight];
        }

        if (earlier is not null)
        {
            earlier.Wait();
            WaitForPendingUnmounts(pendingUnmounts);
            return;
        }

        try
        {
            DisposeDisks(all, pendingUnmounts, onProgress);
        }
        finally
        {
            disposal!.SetResult();
        }
    }

    /// <summary>
    /// Completes when the teardown work already running has finished: a
    /// <see cref="Dispose(Action{RamDisk, double}?)"/> call and the <see cref="Unmount"/> calls
    /// still saving. Their disks are no longer listed by <see cref="GetAll"/>, so anything that
    /// must not let the process die mid-save (session ending) has to wait for this as well.
    /// </summary>
    /// <returns>A task that never faults; already completed when nothing is running.</returns>
    public Task WaitForTeardownAsync()
    {
        lock (_syncRoot)
        {
            Task[] tasks = _disposal is null ? [.. _unmountsInFlight] : [.. _unmountsInFlight, _disposal.Task];
            return Task.WhenAll(tasks);
        }
    }

    /// <summary>
    /// The body of the first <see cref="Dispose(Action{RamDisk, double}?)"/> call.
    /// </summary>
    /// <param name="all">The disks taken from <see cref="_disks"/>.</param>
    /// <param name="pendingUnmounts">The unmounts that were still running.</param>
    /// <param name="onProgress">Optional progress callback.</param>
    private void DisposeDisks(List<RamDisk> all, Task[] pendingUnmounts, Action<RamDisk, double>? onProgress)
    {
        var count = all.Count;

        if (count == 0)
        {
            WaitForPendingUnmounts(pendingUnmounts);
            return;
        }

        foreach (var disk in all)
        {
            disk.ContentAccessed -= OnDiskContentAccessed;
        }

        void ReportProgress(int diskIndex, double diskProgress) => onProgress?.Invoke(all[diskIndex], diskProgress);

        // Each disk's own save already parallelizes its Zstd compression internally, so disks
        // are only saved a few at a time (not fully unbounded) to avoid oversubscribing the CPU.
        var parallelism = Math.Max(1, Environment.ProcessorCount / 2);

        // A failure on one disk (a throwing progress callback, a failed unmount) must not stop the
        // remaining disks from being saved and unmounted: _disks is already cleared, so nothing
        // could retry them. Failures are collected and rethrown once every disk was processed.
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        Parallel.For(0, count, new() { MaxDegreeOfParallelism = parallelism }, i =>
        {
            try
            {
                ReportProgress(i, 0.0);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Progress callback threw before disposing a disk.");
            }

            try
            {
                // Reported synchronously: Progress<T> would post each report to the thread pool, so a
                // late mid-save report could land after the final 1.0 below and drag progress back.
                var perDiskProgress = onProgress is null ? null : new SynchronousProgress(p => ReportProgress(i, p));
                all[i].Dispose(perDiskProgress);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Failed to dispose a disk during shutdown.");
                errors.Enqueue(ex);
            }

            try
            {
                ReportProgress(i, 1.0);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Progress callback threw after disposing a disk.");
            }
        });

        WaitForPendingUnmounts(pendingUnmounts);

        if (!errors.IsEmpty)
        {
            throw new AggregateException(errors);
        }
    }

    /// <summary>
    /// Blocks until every <see cref="Unmount"/> that was still disposing its disk when
    /// <see cref="Dispose(Action{RamDisk, double}?)"/> started has finished, so the
    /// final saves of those disks are not cut short by process exit. The unmounts report their own
    /// failures to their callers, so only completion is awaited here.
    /// </summary>
    /// <param name="pendingUnmounts">The in-flight unmount tasks captured by Dispose.</param>
    private static void WaitForPendingUnmounts(Task[] pendingUnmounts)
    {
        if (pendingUnmounts.Length == 0)
        {
            return;
        }

        try
        {
            Task.WaitAll(pendingUnmounts);
        }
        catch (AggregateException)
        {
            // Completion is all that matters here; see the summary.
        }
    }

    /// <summary>
    /// Returns a snapshot of all currently mounted disks.
    /// </summary>
    /// <returns>
    /// A read-only list of active <see cref="RamDisk"/> instances.
    /// </returns>
    public IReadOnlyList<RamDisk> GetAll()
    {
        lock (_syncRoot)
        {
            return new List<RamDisk>(_disks.Values).AsReadOnly();
        }
    }

    /// <summary>
    /// Creates and mounts a new RAM disk according to <paramref name="options"/>, then adds it
    /// to the managed collection.
    /// </summary>
    /// <param name="options">Mount configuration for the new disk.</param>
    /// <param name="password">
    /// Password to unlock <see cref="DiskOptions.PersistImagePath"/> if it points to an
    /// encrypted image.
    /// </param>
    /// <returns>
    /// The newly mounted <see cref="RamDisk"/>.
    /// </returns>
    /// <param name="progress">
    /// Optional progress reporter for the archive-extraction path
    /// (<see cref="DiskOptions.SourceArchivePath"/>), updated with a fraction in [0, 1].
    /// </param>
    /// <param name="cancellationToken">
    /// Optional token to cancel a slow archive extraction or image load; see
    /// <see cref="RamDisk.Create"/>. Cancellation can only happen before the disk is actually
    /// mounted, so nothing needs unmounting — the mount-point reservation is still released either
    /// way.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// A disk is already registered at <see cref="DiskOptions.MountPoint"/>.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// The manager was disposed, before or during the mount; a disk created meanwhile is unmounted.
    /// </exception>
    public RamDisk Mount(
        DiskOptions options,
        string? password = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // Reserve the mount point up front, under the lock, for the whole duration of the mount
        // (not just a point-in-time check) so a second concurrent Mount call for the same mount
        // point fails immediately instead of racing RamDisk.Create — which actually mounts a live
        // WinFsp volume — against this call.
        lock (_syncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_disks.ContainsKey(options.MountPoint) || !_reservedMountPoints.Add(options.MountPoint))
            {
                throw new InvalidOperationException($"A disk is already mounted at '{options.MountPoint}'.");
            }
        }

        RamDisk disk;
        try
        {
            disk = RamDisk.Create(options, password, progress, cancellationToken);
        }
        finally
        {
            lock (_syncRoot)
            {
                _reservedMountPoints.Remove(options.MountPoint);
            }
        }

        bool disposed;
        lock (_syncRoot)
        {
            disposed = _disposed;
            if (!disposed)
            {
                disk.ContentAccessed += OnDiskContentAccessed;
                _disks[options.MountPoint] = disk;
            }
        }

        if (disposed)
        {
            // Dispose ran while this disk was being created and has already unmounted the rest;
            // registering it now would leave it mounted with nothing left to unmount it.
            disk.Dispose();
            throw new ObjectDisposedException(nameof(MountManager));
        }

        DiskMounted?.Invoke(this, disk);
        return disk;
    }

    /// <summary>
    /// Unmounts and disposes the disk registered at <paramref name="mountPoint"/>.
    /// </summary>
    /// <param name="mountPoint">The mount point string used when the disk was created.</param>
    /// <param name="discardChanges">Whether to skip the final save and give up unsaved changes.</param>
    /// <returns>
    /// <c>true</c> if a disk was found and unmounted; <c>false</c> if no disk was registered
    /// at that mount point.
    /// </returns>
    public bool Unmount(string mountPoint, bool discardChanges = false)
    {
        RamDisk? disk;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_syncRoot)
        {
            if (!_disks.Remove(mountPoint, out disk))
            {
                return false;
            }

            // Registered in the same critical section as the removal, so a concurrent Dispose
            // either still sees the disk in _disks or sees this task.
            _unmountsInFlight.Add(completion.Task);
        }

        var disposeFailed = false;
        try
        {
            disk.ContentAccessed -= OnDiskContentAccessed;
            if (discardChanges)
            {
                disk.DiscardUnsavedChanges();
            }

            disk.Dispose();
        }
        catch
        {
            disposeFailed = true;
            throw;
        }
        finally
        {
            lock (_syncRoot)
            {
                _unmountsInFlight.Remove(completion.Task);
            }

            completion.SetResult();

            // Raised even if Dispose threw: the disk is no longer registered here, so subscribers
            // (the UI) must stop showing it as mounted. A throwing subscriber must not replace
            // the Dispose failure that is already propagating.
            try
            {
                DiskUnmounted?.Invoke(this, disk);
            }
            catch (Exception ex) when (disposeFailed)
            {
                Logger.LogWarning(ex, "A DiskUnmounted subscriber threw while an unmount failure was propagating.");
            }
        }

        return true;
    }

    /// <summary>
    /// Handler for every mounted disk's <see cref="RamDisk.ContentAccessed"/>. Runs on WinFsp
    /// driver threads, so it only sets a flag — see <see cref="_pendingRead"/>. Checks before
    /// storing so a burst of I/O writes the flag's cache line once per poll tick, not per call.
    /// </summary>
    private void OnDiskContentAccessed(bool isWrite)
    {
        ref var flag = ref isWrite ? ref _pendingWrite : ref _pendingRead;
        if (Volatile.Read(ref flag) == 0)
        {
            Volatile.Write(ref flag, 1);
        }
    }

    /// <summary>
    /// Timer callback for <see cref="_activityPollTimer"/>: drains
    /// <see cref="_pendingRead"/>/<see cref="_pendingWrite"/> and raises
    /// <see cref="ActivityDetected"/> at most once per tick if either was set, reporting both.
    /// A subscriber exception is caught and logged rather than left to propagate out of this
    /// <see cref="Timer"/> callback, where it would otherwise be unhandled and crash the process.
    /// </summary>
    private void PollActivity()
    {
        var hadWrite = Interlocked.Exchange(ref _pendingWrite, 0) != 0;
        var hadRead = Interlocked.Exchange(ref _pendingRead, 0) != 0;

        if (!hadWrite && !hadRead)
        {
            return;
        }

        try
        {
            ActivityDetected?.Invoke(hadRead, hadWrite);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "ActivityDetected subscriber threw during activity poll.");
        }
    }

    /// <summary>
    /// An <see cref="IProgress{T}"/> that invokes its callback on the reporting thread.
    /// </summary>
    /// <param name="onReport">Invoked with each reported value.</param>
    private sealed class SynchronousProgress(Action<double> onReport) : IProgress<double>
    {
        /// <inheritdoc />
        public void Report(double value) => onReport(value);
    }
}
