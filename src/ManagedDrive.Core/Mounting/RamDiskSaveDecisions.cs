namespace ManagedDrive.Core.Mounting;

/// <summary>
/// Pure decision logic for whether <see cref="RamDisk"/> should save or write a snapshot,
/// extracted out of <see cref="RamDisk"/>'s private instance methods so it can be unit tested
/// directly (via explicit parameters) without going through <see cref="RamDisk.Create"/>'s real
/// WinFsp mount.
/// </summary>
internal static class RamDiskSaveDecisions
{
    /// <summary>
    /// Whether a save would actually write anything: the disk has unsaved changes, or the
    /// configured persist path has changed since the last successful save.
    /// </summary>
    internal static bool NeedsSave(bool isDirty, string? configuredPersistImagePath, string? lastSavedImagePath) =>
        isDirty || configuredPersistImagePath != lastSavedImagePath;

    /// <summary>
    /// Whether the periodic auto-save timer must be re-armed after an options change. Re-arming
    /// fires an immediate save, so it is skipped when neither the interval, the image path nor the
    /// snapshot limits changed and no header change is waiting to be saved (a changed label,
    /// compression level or unpatched capacity is written by that immediate save). Changed
    /// snapshot limits restart it so the first snapshot, or the pruning to the new limits, happens
    /// right away instead of an interval later.
    /// </summary>
    /// <param name="oldInterval">The auto-save interval before the change, or <c>null</c> for none.</param>
    /// <param name="oldPersistImagePath">The image path before the change.</param>
    /// <param name="newInterval">The auto-save interval after the change, or <c>null</c> for none.</param>
    /// <param name="newPersistImagePath">The image path after the change.</param>
    /// <param name="headerSaveNeeded">Whether the change left the disk marked dirty for the header.</param>
    /// <param name="snapshotLimitsChanged">Whether the snapshot count or size limit changed.</param>
    /// <returns><c>true</c> when the timer has to be reconfigured.</returns>
    internal static bool AutoSaveTimerNeedsRestart(
        TimeSpan? oldInterval,
        string? oldPersistImagePath,
        TimeSpan? newInterval,
        string? newPersistImagePath,
        bool headerSaveNeeded,
        bool snapshotLimitsChanged) =>
        headerSaveNeeded || snapshotLimitsChanged ||
        oldInterval != newInterval || oldPersistImagePath != newPersistImagePath;

    /// <summary>
    /// The auto-save interval <paramref name="options"/> configure, as a <see cref="TimeSpan"/>
    /// (<see cref="DiskOptions.AutoSaveIntervalMinutes"/> stores whole minutes).
    /// </summary>
    /// <param name="options">The disk's options.</param>
    /// <returns>The interval, or <c>null</c> when auto-save is off.</returns>
    internal static TimeSpan? AutoSaveInterval(DiskOptions options) =>
        options.AutoSaveIntervalMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null;

    /// <summary>
    /// Whether an options change changed the snapshot limits (count or total size).
    /// </summary>
    /// <param name="oldOptions">The options before the change.</param>
    /// <param name="newOptions">The options after the change.</param>
    /// <returns><c>true</c> when either limit differs.</returns>
    internal static bool SnapshotLimitsChanged(DiskOptions oldOptions, DiskOptions newOptions) =>
        oldOptions.MaxSnapshotCount != newOptions.MaxSnapshotCount ||
        oldOptions.MaxSnapshotSizeBytes != newOptions.MaxSnapshotSizeBytes;

    /// <summary>
    /// The volume label an options edit leaves in place: the edit's own label when it changed the
    /// label, otherwise the current one, so a rename made in Explorer while the edit waited for the
    /// save lock is not overwritten with the edit's stale copy.
    /// </summary>
    /// <param name="labelBeforeEdit">The label in effect when the edit started.</param>
    /// <param name="editedLabel">The label the edit asks for.</param>
    /// <param name="currentLabel">The label in effect now.</param>
    /// <returns>The label to store.</returns>
    internal static string MergeVolumeLabel(string labelBeforeEdit, string editedLabel, string currentLabel) =>
        editedLabel != labelBeforeEdit ? editedLabel : currentLabel;

    /// <summary>
    /// Whether an exit/shutdown save should run: gated by <see cref="DiskOptions.SaveImageOnExit"/>
    /// on top of the shared <see cref="NeedsSave"/> condition.
    /// </summary>
    internal static bool NeedsExitSave(bool saveImageOnExit, bool needsSave) => saveImageOnExit && needsSave;

    /// <summary>
    /// Whether disposing the disk may write an image at all: a persist path is configured and the
    /// final save was not switched off.
    /// </summary>
    internal static bool HasFinalSaveTarget(string? persistImagePath, bool skipFinalSave) =>
        persistImagePath != null && !skipFinalSave;

    /// <summary>
    /// Whether disposing the disk now would write its image: <see cref="HasFinalSaveTarget"/> and
    /// <see cref="NeedsExitSave"/> both hold. This is what <c>RamDisk.SaveOnDispose</c> decides.
    /// </summary>
    internal static bool WillSaveOnDispose(string? persistImagePath, bool skipFinalSave, bool saveImageOnExit, bool needsSave) =>
        HasFinalSaveTarget(persistImagePath, skipFinalSave) && NeedsExitSave(saveImageOnExit, needsSave);

    /// <summary>
    /// The image files a format deletes: the configured path and, when it differs from the file the
    /// disk last saved to (the path was changed after the last save), that older file too, because
    /// it still holds the disk's previous contents. The older file is left alone when another
    /// mounted disk uses it. Paths are compared by full path, ignoring case.
    /// </summary>
    /// <param name="configuredPersistImagePath">The disk's configured image path, if any.</param>
    /// <param name="lastSavedImagePath">The file the disk last saved to, if any.</param>
    /// <param name="imagePathsOfOtherDisks">The image paths of the other mounted disks.</param>
    /// <returns>Empty when the disk has no image path; otherwise the configured path first.</returns>
    internal static IReadOnlyList<string> ImagePathsToClean(
        string? configuredPersistImagePath,
        string? lastSavedImagePath,
        IEnumerable<string>? imagePathsOfOtherDisks)
    {
        if (configuredPersistImagePath is null)
        {
            return [];
        }

        if (lastSavedImagePath is null ||
            FilePathComparison.AreSame(lastSavedImagePath, configuredPersistImagePath) ||
            (imagePathsOfOtherDisks?.Any(other => FilePathComparison.AreSame(other, lastSavedImagePath)) ?? false))
        {
            return [configuredPersistImagePath];
        }

        return [configuredPersistImagePath, lastSavedImagePath];
    }

    /// <summary>
    /// The image files a format may actually delete: <see cref="ImagePathsToClean"/> limited to
    /// the ones the caller confirmed. A change since the confirmation (a disk unmounted, the path
    /// edited) can therefore never get a file deleted that the user was not shown.
    /// </summary>
    /// <param name="configuredPersistImagePath">The disk's configured image path, if any.</param>
    /// <param name="lastSavedImagePath">The file the disk last saved to, if any.</param>
    /// <param name="imagePathsOfOtherDisks">The image paths that belong to something else.</param>
    /// <param name="confirmedImagePaths">The files the user was told would be deleted.</param>
    internal static IReadOnlyList<string> ConfirmedImagePathsToClean(
        string? configuredPersistImagePath,
        string? lastSavedImagePath,
        IEnumerable<string>? imagePathsOfOtherDisks,
        IReadOnlyCollection<string> confirmedImagePaths) =>
        [.. ImagePathsToClean(configuredPersistImagePath, lastSavedImagePath, imagePathsOfOtherDisks)
            .Where(path => confirmedImagePaths.Any(confirmed => FilePathComparison.AreSame(confirmed, path)))];

    /// <summary>
    /// Whether a format must stop before touching anything: the disk's configured image path has
    /// a file that the caller did not confirm for deletion (the path was edited after the
    /// confirmation), and writing the formatted disk there would overwrite it.
    /// </summary>
    /// <param name="configuredPersistImagePath">The disk's configured image path, if any.</param>
    /// <param name="configuredFileExists">Whether a file exists at that path.</param>
    /// <param name="confirmedImagePaths">The files the user was told would be deleted.</param>
    internal static bool ConfiguredImageIsUnconfirmed(
        string? configuredPersistImagePath,
        bool configuredFileExists,
        IReadOnlyCollection<string> confirmedImagePaths) =>
        configuredPersistImagePath is not null &&
        configuredFileExists &&
        !confirmedImagePaths.Any(confirmed => FilePathComparison.AreSame(confirmed, configuredPersistImagePath));

    /// <summary>
    /// Whether <see cref="RamDisk.SetPassword"/> should generate a fresh content-encryption key
    /// rather than reuse <paramref name="currentCek"/> to just re-wrap it under a new password.
    /// <see langword="true"/> only when there is no current CEK (the disk is unencrypted, or a
    /// password was removed since the last save) — in that case an existing on-disk image may
    /// still hold segments encrypted under a previous, now-discarded CEK, so the caller must also
    /// force a full rewrite on the next save rather than let segment reuse copy those stale-key
    /// segments verbatim under the new key.
    /// </summary>
    internal static bool ShouldGenerateNewCek(byte[]? currentCek) => currentCek is null;

    /// <summary>
    /// Whether the next save must rewrite the whole image rather than reuse segments of the file
    /// already at <paramref name="configuredPersistImagePath"/>. Each node's saved-segment
    /// bookkeeping describes the image it was last written to (or loaded from); if that isn't the
    /// file about to be written, the segment indices point into some other image's layout, and
    /// reusing them would copy stale or foreign bytes verbatim. Also forced after a CEK rotation,
    /// since reused segments would still be encrypted under the discarded key.
    /// </summary>
    internal static bool ShouldForceFullRewrite(
        bool cekRotatedSinceLastSave, string? configuredPersistImagePath, string? lastSavedImagePath) =>
        cekRotatedSinceLastSave || configuredPersistImagePath != lastSavedImagePath;

    /// <summary>
    /// The capacity an image-backed disk mounts with: what the caller asked for, since that is the
    /// saved profile or the user's latest edit and the image header can be older. The header's value
    /// only applies when the caller asked for none. The result is still raised to fit the content
    /// (see <c>RamDisk.ResolveEffectiveCapacity</c>).
    /// </summary>
    /// <param name="requestedCapacity">The capacity in the mount options.</param>
    /// <param name="savedCapacity">The capacity in the image header.</param>
    /// <returns>The capacity to mount with.</returns>
    internal static ulong ResolveLoadCapacity(ulong requestedCapacity, ulong savedCapacity) =>
        requestedCapacity > 0 ? requestedCapacity : savedCapacity;

    /// <summary>
    /// Whether a just-loaded image must be marked for saving because it mounted with a capacity its
    /// header does not name; otherwise mounting the image by itself would bring the old value back.
    /// </summary>
    /// <param name="mountedCapacity">The capacity the disk mounted with.</param>
    /// <param name="savedCapacity">The capacity in the image header.</param>
    /// <param name="saveImageOnExit">Whether the disk saves its image on exit.</param>
    /// <param name="readOnly">Whether the disk is read-only.</param>
    /// <returns><see langword="true"/> when the header has to be rewritten by a save.</returns>
    internal static bool LoadedCapacityNeedsSave(
        ulong mountedCapacity, ulong savedCapacity, bool saveImageOnExit, bool readOnly) =>
        mountedCapacity != savedCapacity && saveImageOnExit && !readOnly;

    /// <summary>
    /// Whether the drive or share that should hold the image cannot be reached, in which case the
    /// absence of the image says nothing and mounting an empty disk would be wrong.
    /// </summary>
    /// <param name="imagePath">The configured image path.</param>
    /// <param name="directoryExists">Tells whether a directory exists.</param>
    /// <returns><see langword="true"/> when the root of the path is missing.</returns>
    internal static bool IsImageRootUnavailable(string imagePath, Func<string, bool> directoryExists)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(imagePath));
        return !string.IsNullOrEmpty(root) && !directoryExists(root);
    }

    /// <summary>
    /// Whether a save would replace an image the disk has never seen: there was none at this path
    /// when the disk was mounted (so it started empty), and a file is there now, e.g. because a
    /// removable drive or network share became reachable only after the mount.
    /// </summary>
    /// <param name="pathWithoutImageAtMount">
    /// The image path that had no file at mount time and has not been written since, or <c>null</c>.
    /// </param>
    /// <param name="configuredPersistImagePath">The image path about to be written.</param>
    /// <param name="configuredFileExists">Whether a file exists at that path now.</param>
    /// <returns><see langword="true"/> when the save must be refused.</returns>
    internal static bool WouldOverwriteUnseenImage(
        string? pathWithoutImageAtMount,
        string? configuredPersistImagePath,
        bool configuredFileExists) =>
        pathWithoutImageAtMount is not null &&
        configuredPersistImagePath is not null &&
        configuredFileExists &&
        FilePathComparison.AreSame(pathWithoutImageAtMount, configuredPersistImagePath);

    /// <summary>
    /// Whether a changed capacity can be written straight into the header of the disk's existing
    /// image instead of marking the disk dirty (and so copying the whole image on the next save).
    /// The image qualifies only if the options keep the same image path and that file is the one the
    /// disk was last saved to or loaded from. A disk that is read-only or opted out of saving on
    /// exit is not patched: it must not touch its image at edit time, so it keeps the dirty mark
    /// and lets the normal save rules decide whether the image is ever written.
    /// </summary>
    /// <param name="currentPersistImagePath">The image path the disk uses now.</param>
    /// <param name="newPersistImagePath">The image path in the options being applied.</param>
    /// <param name="lastSavedImagePath">The image the disk was last saved to or loaded from.</param>
    /// <param name="saveImageOnExit">Whether the options being applied save the image on exit.</param>
    /// <param name="readOnly">Whether the options being applied make the disk read-only.</param>
    /// <returns><see langword="true"/> when the existing image may be patched.</returns>
    internal static bool CanPatchImageCapacity(
        string? currentPersistImagePath,
        string? newPersistImagePath,
        string? lastSavedImagePath,
        bool saveImageOnExit,
        bool readOnly) =>
        currentPersistImagePath is not null &&
        newPersistImagePath == currentPersistImagePath &&
        lastSavedImagePath == currentPersistImagePath &&
        saveImageOnExit &&
        !readOnly;

    /// <summary>
    /// Compares <paramref name="nodeMap"/> against the most recently written snapshot of
    /// <paramref name="mainImagePath"/>, if one exists. Returns <c>false</c> (i.e. "write a new
    /// snapshot") when there is no prior snapshot, or when reading/comparing it fails for any
    /// reason — a comparison failure should never silently suppress a snapshot.
    /// </summary>
    internal static bool IsUnchangedSinceLatestSnapshot(string mainImagePath, FileNodeMap nodeMap)
    {
        try
        {
            var snapshots = SnapshotManager.ListSnapshots(mainImagePath);
            if (snapshots.Count == 0)
            {
                return false;
            }

            var latest = snapshots[^1];
            return !SnapshotManager.DiffAgainstCurrent(latest.Path, nodeMap).HasChanges;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Whether an auto-save tick has anything to do: the image needs saving, or the snapshot of an
    /// already saved state failed and has to be written again.
    /// </summary>
    /// <param name="needsSave">Whether the image needs saving.</param>
    /// <param name="snapshotFailed">Whether the last attempted snapshot failed.</param>
    /// <returns><see langword="true"/> when the tick must not be skipped.</returns>
    internal static bool HasAutoSaveWork(bool needsSave, bool snapshotFailed) => needsSave || snapshotFailed;
}
