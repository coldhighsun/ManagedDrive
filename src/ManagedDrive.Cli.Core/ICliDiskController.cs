namespace ManagedDrive.Cli.Core;

/// <summary>
/// Everything <see cref="CliCommandProcessor"/> needs from the host application to execute CLI
/// subcommands, without depending on the WPF app layer directly (which would create a circular
/// project reference, since the app layer is what hosts the CLI pipe server).
/// </summary>
public interface ICliDiskController
{
    /// <summary>
    /// Formats the disk currently mounted at <paramref name="mountPoint"/>, permanently deleting
    /// all files and folders on it.
    /// </summary>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> with a human-readable reason
    /// otherwise. <paramref name="mountPoint"/> not being mounted is reported as
    /// <c>(false, string.Empty)</c> so the CLI layer can render its own not-mounted message.
    /// </returns>
    Task<(bool Success, string Message)> FormatAsync(string mountPoint);

    /// <summary>
    /// Exports the disk currently mounted at <paramref name="mountPoint"/> to a standalone file —
    /// either a plain <c>.mdr</c> image (<paramref name="archiveFormat"/> is <c>null</c>) or an
    /// archive (<paramref name="archiveFormat"/> is set) — without touching the disk's own
    /// persistence configuration.
    /// </summary>
    /// <param name="mountPoint">The mount point to export, e.g. <c>"R:"</c>.</param>
    /// <param name="outputPath">Destination file path to write the export to.</param>
    /// <param name="archiveFormat"><c>null</c> to export a <c>.mdr</c> image; otherwise the archive container format.</param>
    /// <param name="compressionLevel">Compression level applied to the export (0-22 for .mdr, 0-9 for archives).</param>
    /// <param name="password">
    /// Password to encrypt the exported <c>.mdr</c> image with, or <c>null</c> for no encryption.
    /// Ignored when <paramref name="archiveFormat"/> is set, since archive formats don't support it.
    /// </param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> with a human-readable reason
    /// otherwise. <paramref name="mountPoint"/> not being mounted is reported as
    /// <c>(false, string.Empty)</c> so the CLI layer can render its own not-mounted message.
    /// </returns>
    Task<(bool Success, string Message)> ExportAsync(
        string mountPoint, string outputPath, ArchiveExportFormat? archiveFormat, int compressionLevel, string? password);

    /// <summary>
    /// Returns a snapshot of all currently mounted disks.
    /// </summary>
    IReadOnlyList<CliDiskInfo> ListDisks();

    /// <summary>
    /// Mounts the contents of an archive file (zip, 7z, rar, tar, or any other format
    /// <c>SharpCompress</c> can read) at <paramref name="mountPoint"/> as a new read-only disk.
    /// </summary>
    /// <param name="archivePath">Path to an existing archive file.</param>
    /// <param name="mountPoint">
    /// The drive letter to mount at, the path of an existing empty directory, or <c>null</c> to
    /// automatically pick the first free letter from <c>Z:</c> down to <c>D:</c>.
    /// </param>
    /// <param name="overrides">
    /// Per-field values the user explicitly passed via CLI flags; only <see cref="CliMountOverrides.AutoMount"/>
    /// applies to an archive-sourced disk. Any other field is ignored, since an archive-sourced
    /// disk is always read-only and has no backing image to configure persistence for.
    /// </param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> with a human-readable reason
    /// otherwise — including when <paramref name="mountPoint"/> is <c>null</c> and no drive letter
    /// is free.
    /// </returns>
    Task<(bool Success, string Message)> MountArchiveAsync(string archivePath, string? mountPoint, CliMountOverrides overrides);

    /// <summary>
    /// Mounts an existing disk image at <paramref name="mountPoint"/>.
    /// </summary>
    /// <param name="imagePath">Path to an existing <c>.mdr</c> disk image.</param>
    /// <param name="mountPoint">The drive letter to mount at, or the path of an existing empty directory.</param>
    /// <param name="overrides">
    /// Per-field values the user explicitly passed via CLI flags; any <c>null</c> field defers to
    /// a saved profile for <paramref name="imagePath"/> if one exists, or the built-in default.
    /// </param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> with a human-readable reason
    /// otherwise — including a mount point directory that doesn't exist or isn't empty.
    /// </returns>
    Task<(bool Success, string Message)> MountImageAsync(string imagePath, string mountPoint, CliMountOverrides overrides);

    /// <summary>
    /// Creates a brand-new, empty RAM disk at <paramref name="mountPoint"/>.
    /// </summary>
    /// <param name="mountPoint">The drive letter to mount at, e.g. <c>"R:"</c>.</param>
    /// <param name="capacityBytes">The disk's capacity in bytes.</param>
    /// <param name="volumeLabel">The volume label, or <c>null</c> to use the built-in default.</param>
    /// <param name="imagePath">
    /// Optional path to persist the disk to (created on first save); <c>null</c> for a
    /// memory-only disk that is discarded on unmount.
    /// </param>
    /// <param name="password">Optional password to encrypt <paramref name="imagePath"/> with.</param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> with a human-readable reason
    /// otherwise — including a mount point already in use, an invalid capacity, or an image path
    /// collision.
    /// </returns>
    Task<(bool Success, string Message)> CreateAsync(string mountPoint, ulong capacityBytes, string? volumeLabel, string? imagePath, string? password);

    /// <summary>
    /// Creates a brand-new disk from one or more presets, which fill in the capacity, label,
    /// folders and environment variables; an explicit capacity or label overrides the presets.
    /// The default implementation supports no presets and requires a capacity, so controllers
    /// that predate presets keep working.
    /// </summary>
    /// <param name="mountPoint">The mount point of the new disk.</param>
    /// <param name="capacityBytes">The capacity in bytes, or <c>null</c> to take it from the presets.</param>
    /// <param name="volumeLabel">The volume label, or <c>null</c> to take it from the presets.</param>
    /// <param name="imagePath">Optional path to persist the disk to.</param>
    /// <param name="password">Optional password to encrypt <paramref name="imagePath"/> with.</param>
    /// <param name="presets">Ids of the presets to combine.</param>
    /// <returns><c>(true, message)</c> on success; <c>(false, message)</c> with the reason otherwise.</returns>
    Task<(bool Success, string Message)> CreateWithPresetsAsync(
        string mountPoint, ulong? capacityBytes, string? volumeLabel, string? imagePath, string? password, IReadOnlyList<string> presets) =>
        presets.Count == 0 && capacityBytes is { } capacity
            ? CreateAsync(mountPoint, capacity, volumeLabel, imagePath, password)
            : Task.FromResult((false, "Presets are not supported."));

    /// <summary>
    /// Creates a brand-new disk whose file names are case-sensitive (names that differ only by case
    /// are different files), optionally from presets as <see cref="CreateWithPresetsAsync"/> does.
    /// The default implementation refuses, so controllers that predate the option keep working.
    /// </summary>
    /// <param name="mountPoint">The mount point of the new disk.</param>
    /// <param name="capacityBytes">The capacity in bytes, or <c>null</c> to take it from the presets.</param>
    /// <param name="volumeLabel">The volume label, or <c>null</c> to take it from the presets.</param>
    /// <param name="imagePath">Optional path to persist the disk to.</param>
    /// <param name="password">Optional password to encrypt <paramref name="imagePath"/> with.</param>
    /// <param name="presets">Ids of the presets to combine; may be empty.</param>
    /// <returns><c>(true, message)</c> on success; <c>(false, message)</c> with the reason otherwise.</returns>
    Task<(bool Success, string Message)> CreateCaseSensitiveAsync(
        string mountPoint, ulong? capacityBytes, string? volumeLabel, string? imagePath, string? password, IReadOnlyList<string> presets) =>
        Task.FromResult((false, "Case-sensitive disks are not supported."));

    /// <summary>
    /// Lists the presets a new disk can be created from: the built-in ones and the user's own.
    /// </summary>
    /// <returns>The presets, built-in first. Empty when the controller has none.</returns>
    Task<IReadOnlyList<CliPreset>> GetPresetsAsync() => Task.FromResult<IReadOnlyList<CliPreset>>([]);

    /// <summary>
    /// Lists the immediate children of <paramref name="path"/> on the disk currently mounted at
    /// <paramref name="mountPoint"/>.
    /// </summary>
    /// <param name="mountPoint">The mount point to list, e.g. <c>"R:"</c>.</param>
    /// <param name="path">
    /// The directory to list, e.g. <c>"\Folder"</c>; <c>null</c> or empty lists the root.
    /// </param>
    /// <returns>
    /// <c>(true, message, entries)</c> on success (an empty list when the directory has no
    /// children); <c>(false, message, null)</c> with a human-readable reason otherwise —
    /// including a <paramref name="path"/> that doesn't exist or names a file.
    /// <paramref name="mountPoint"/> not being mounted is reported as <c>(false, string.Empty, null)</c>
    /// so the CLI layer can render its own not-mounted message.
    /// </returns>
    Task<(bool Success, string Message, IReadOnlyList<CliFileEntry>? Entries)> ListFilesAsync(string mountPoint, string? path);

    /// <summary>
    /// Reads the configuration and current state of the disk mounted at
    /// <paramref name="mountPoint"/>.
    /// </summary>
    /// <param name="mountPoint">The mount point to describe, e.g. <c>"R:"</c>.</param>
    /// <returns>
    /// <c>(true, message, details)</c> on success; <c>(false, message, null)</c> with a
    /// human-readable reason otherwise. <paramref name="mountPoint"/> not being mounted is reported
    /// as <c>(false, string.Empty, null)</c> so the CLI layer can render its own not-mounted
    /// message.
    /// </returns>
    Task<(bool Success, string Message, CliDiskDetails? Details)> GetDiskInfoAsync(string mountPoint);

    /// <summary>
    /// Works out where the memory of the disk mounted at <paramref name="mountPoint"/> goes: the
    /// biggest directories, files and extensions.
    /// </summary>
    /// <param name="mountPoint">The mount point to analyse, e.g. <c>"R:"</c>.</param>
    /// <param name="top">How many entries each top list holds, 1 to 1000.</param>
    /// <returns>
    /// <c>(true, message, usage)</c> on success; <c>(false, message, null)</c> with a
    /// human-readable reason otherwise. <paramref name="mountPoint"/> not being mounted is reported
    /// as <c>(false, string.Empty, null)</c> so the CLI layer can render its own not-mounted
    /// message.
    /// </returns>
    Task<(bool Success, string Message, CliSpaceUsage? Usage)> GetSpaceUsageAsync(string mountPoint, int top);

    /// <summary>
    /// Replaces the contents of the disk mounted at <paramref name="targetMountPoint"/> with a
    /// copy of the disk mounted at <paramref name="sourceMountPoint"/>'s current contents.
    /// </summary>
    /// <param name="sourceMountPoint">The mount point to copy content from, e.g. <c>"R:"</c>.</param>
    /// <param name="targetMountPoint">The mount point to overwrite, e.g. <c>"S:"</c>.</param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> with a human-readable reason
    /// otherwise — including either mount point not being mounted, the target being read-only, or
    /// the target's capacity being smaller than the source's used bytes.
    /// </returns>
    Task<(bool Success, string Message)> CloneAsync(string sourceMountPoint, string targetMountPoint);

    /// <summary>
    /// Writes a timestamped snapshot for the disk currently mounted at <paramref name="mountPoint"/>
    /// right now, independent of any regular image save.
    /// </summary>
    /// <param name="mountPoint">The mount point to snapshot, e.g. <c>"R:"</c>.</param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> with a human-readable reason
    /// otherwise — including no image path being configured, or snapshot retention not being
    /// configured. <paramref name="mountPoint"/> not being mounted is reported as
    /// <c>(false, string.Empty)</c> so the CLI layer can render its own not-mounted message.
    /// </returns>
    Task<(bool Success, string Message)> CreateSnapshotAsync(string mountPoint);

    /// <summary>
    /// Deletes a single snapshot of the disk currently mounted at <paramref name="mountPoint"/>.
    /// </summary>
    /// <param name="mountPoint">The mount point whose snapshot should be deleted, e.g. <c>"R:"</c>.</param>
    /// <param name="index">
    /// 1-based snapshot index as returned by <see cref="ListSnapshotsAsync"/> (1 = newest).
    /// </param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> with a human-readable reason
    /// otherwise — including an out-of-range <paramref name="index"/>.
    /// <paramref name="mountPoint"/> not being mounted is reported as <c>(false, string.Empty)</c>
    /// so the CLI layer can render its own not-mounted message.
    /// </returns>
    Task<(bool Success, string Message)> DeleteSnapshotAsync(string mountPoint, int index);

    /// <summary>
    /// Lists the available snapshots of the disk currently mounted at <paramref name="mountPoint"/>,
    /// newest first (<see cref="CliSnapshotInfo.Index"/> 1 = newest).
    /// </summary>
    /// <returns>
    /// <c>(true, message, snapshots)</c> on success (an empty list when none exist yet);
    /// <c>(false, message, null)</c> with a human-readable reason otherwise.
    /// <paramref name="mountPoint"/> not being mounted is reported as <c>(false, string.Empty, null)</c>
    /// so the CLI layer can render its own not-mounted message.
    /// </returns>
    Task<(bool Success, string Message, IReadOnlyList<CliSnapshotInfo>? Snapshots)> ListSnapshotsAsync(string mountPoint);

    /// <summary>
    /// Restores the disk currently mounted at <paramref name="mountPoint"/> from a previously
    /// saved snapshot, replacing its current contents.
    /// </summary>
    /// <param name="mountPoint">The mount point to restore, e.g. <c>"R:"</c>.</param>
    /// <param name="index">
    /// 1-based snapshot index as returned by <see cref="ListSnapshotsAsync"/> (1 = newest).
    /// </param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> with a human-readable reason
    /// otherwise — including a read-only disk, a capacity mismatch, or an out-of-range
    /// <paramref name="index"/>. <paramref name="mountPoint"/> not being mounted is reported as
    /// <c>(false, string.Empty)</c> so the CLI layer can render its own not-mounted message.
    /// </returns>
    Task<(bool Success, string Message)> RestoreSnapshotAsync(string mountPoint, int index);

    /// <summary>
    /// Compares a previously saved snapshot of the disk currently mounted at
    /// <paramref name="mountPoint"/> against its current live contents.
    /// </summary>
    /// <param name="mountPoint">The mount point to diff, e.g. <c>"R:"</c>.</param>
    /// <param name="index">
    /// 1-based snapshot index as returned by <see cref="ListSnapshotsAsync"/> (1 = newest).
    /// </param>
    /// <returns>
    /// <c>(true, message, diff)</c> on success; <c>(false, message, null)</c> with a human-readable
    /// reason otherwise — including an out-of-range <paramref name="index"/>.
    /// <paramref name="mountPoint"/> not being mounted is reported as <c>(false, string.Empty, null)</c>
    /// so the CLI layer can render its own not-mounted message.
    /// </returns>
    Task<(bool Success, string Message, CliSnapshotDiff? Diff)> DiffSnapshotAsync(string mountPoint, int index);

    /// <summary>
    /// Copies a file or directory out of a previously saved snapshot of the disk currently mounted
    /// at <paramref name="mountPoint"/> to the host, without touching the disk's live contents.
    /// </summary>
    /// <param name="mountPoint">The mount point whose snapshot to read, e.g. <c>"R:"</c>.</param>
    /// <param name="index">
    /// 1-based snapshot index as returned by <see cref="ListSnapshotsAsync"/> (1 = newest).
    /// </param>
    /// <param name="snapshotPath">The file or directory inside the snapshot, e.g. <c>"\Folder\a.txt"</c>.</param>
    /// <param name="outputPath">Absolute host path to write to.</param>
    /// <param name="overwrite">Whether existing host files may be replaced.</param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> with a human-readable reason
    /// otherwise — including an out-of-range <paramref name="index"/>, a <paramref name="snapshotPath"/>
    /// that is not in the snapshot, or an output that already exists.
    /// <paramref name="mountPoint"/> not being mounted is reported as <c>(false, string.Empty)</c>
    /// so the CLI layer can render its own not-mounted message.
    /// </returns>
    Task<(bool Success, string Message)> ExtractSnapshotAsync(
        string mountPoint, int index, string snapshotPath, string outputPath, bool overwrite);

    /// <summary>
    /// Applies non-destructive option changes (capacity, volume label, auto-save interval) to the
    /// disk currently mounted at <paramref name="mountPoint"/>. Drive-letter and read-only changes,
    /// which require a full remount, are not supported by this method.
    /// </summary>
    /// <param name="mountPoint">The mount point to edit, e.g. <c>"R:"</c>.</param>
    /// <param name="capacityBytes">The new capacity in bytes, or <c>null</c> to keep the current value.</param>
    /// <param name="volumeLabel">The new volume label, or <c>null</c> to keep the current value.</param>
    /// <param name="autoSaveIntervalMinutes">
    /// The new auto-save interval in minutes, or <c>null</c> to keep the current value. Ignored
    /// when <paramref name="disableAutoSave"/> is <c>true</c>.
    /// </param>
    /// <param name="disableAutoSave"><c>true</c> to disable auto-save entirely.</param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> with a human-readable reason
    /// otherwise — including an invalid capacity or a capacity reduction below current usage.
    /// <paramref name="mountPoint"/> not being mounted is reported as <c>(false, string.Empty)</c>
    /// so the CLI layer can render its own not-mounted message.
    /// </returns>
    Task<(bool Success, string Message)> EditAsync(string mountPoint, ulong? capacityBytes, string? volumeLabel, uint? autoSaveIntervalMinutes, bool disableAutoSave);

    /// <summary>
    /// Requests that the running ManagedDrive application exit. Must not block until the process
    /// has actually shut down — the actual exit should happen after this call returns (e.g. on a
    /// short delay), so the CLI response reporting success can still be written back over the
    /// pipe before the host process starts tearing down its own <c>CliPipeServer</c>.
    /// </summary>
    Task RequestExitAsync();

    /// <summary>
    /// Saves the disk currently mounted at <paramref name="mountPoint"/> to its backing image
    /// file immediately.
    /// </summary>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> with a human-readable reason
    /// otherwise. <paramref name="mountPoint"/> not being mounted is reported as
    /// <c>(false, string.Empty)</c> so the CLI layer can render its own not-mounted message.
    /// </returns>
    Task<(bool Success, string Message)> SaveAsync(string mountPoint);

    /// <summary>
    /// Sets or removes the encryption password of the disk currently mounted at
    /// <paramref name="mountPoint"/>. Takes effect on the next save.
    /// </summary>
    /// <param name="mountPoint">The mount point to change, e.g. <c>"R:"</c>.</param>
    /// <param name="newPassword">The new password, or <see langword="null"/> to remove protection.</param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, string.Empty)</c> if no disk is currently
    /// mounted at <paramref name="mountPoint"/>.
    /// </returns>
    Task<(bool Success, string Message)> SetPasswordAsync(string mountPoint, string? newPassword);

    /// <summary>
    /// Unmounts the disk currently mounted at <paramref name="mountPoint"/>.
    /// </summary>
    /// <param name="mountPoint">The mount point to unmount (e.g. <c>"R:"</c>).</param>
    /// <param name="deleteImage">
    /// If <c>true</c>, also deletes the disk's backing image file (and any snapshots) or source
    /// archive file after unmounting.
    /// </param>
    /// <returns>
    /// <c>Unmounted</c> is <c>true</c> if a mounted disk was found and unmounted; <c>false</c> if
    /// no disk is currently mounted at <paramref name="mountPoint"/>, or if saving its image before
    /// the unmount failed, which leaves it mounted. <c>SaveError</c> is the message of a failed
    /// image save, or <c>null</c> if it succeeded or none was needed.
    /// </returns>
    Task<(bool Unmounted, string? SaveError)> UnmountAsync(string mountPoint, bool deleteImage);
}

/// <summary>
/// Read-only snapshot of a mounted disk, as needed to render the CLI <c>list</c> table.
/// </summary>
public sealed record CliDiskInfo(string MountPoint, string VolumeLabel, ulong UsedBytes, ulong TotalBytes);

/// <summary>
/// Configuration and state of one mounted disk, as needed to render the CLI <c>info</c> output.
/// </summary>
/// <param name="MountPoint">The drive letter or directory the disk is mounted at.</param>
/// <param name="VolumeLabel">The volume label.</param>
/// <param name="UsedBytes">Bytes currently allocated on the disk.</param>
/// <param name="TotalBytes">The disk's capacity, in bytes.</param>
/// <param name="ReadOnly">Whether the disk is mounted read-only.</param>
/// <param name="ImagePath">The backing <c>.mdr</c> image, or <c>null</c> for a memory-only disk.</param>
/// <param name="SourceArchivePath">The archive the disk was mounted from, or <c>null</c>.</param>
/// <param name="PasswordProtected">Whether the image is encrypted.</param>
/// <param name="AutoSaveIntervalMinutes">The auto-save interval, or <c>null</c> when auto-save is off.</param>
/// <param name="CompressionLevel">The image compression level as a Zstd level (0 = none).</param>
/// <param name="MaxSnapshotCount">The snapshot count limit, or <c>null</c> for none.</param>
/// <param name="MaxSnapshotSizeBytes">The snapshot total-size limit in bytes, or <c>null</c> for none.</param>
/// <param name="SnapshotCount">How many snapshots exist, or <c>null</c> when the disk has no image to hold them.</param>
/// <param name="LastSaveTime">When the image was last written, or <c>null</c> if it has not been this session.</param>
/// <param name="CaseSensitive">Whether names that differ only by case are different files.</param>
public sealed record CliDiskDetails(
    string MountPoint,
    string VolumeLabel,
    ulong UsedBytes,
    ulong TotalBytes,
    bool ReadOnly,
    string? ImagePath,
    string? SourceArchivePath,
    bool PasswordProtected,
    uint? AutoSaveIntervalMinutes,
    string CompressionLevel,
    uint? MaxSnapshotCount,
    ulong? MaxSnapshotSizeBytes,
    int? SnapshotCount,
    DateTimeOffset? LastSaveTime,
    bool CaseSensitive = false);

/// <summary>
/// A disk preset as listed by <c>preset list</c>.
/// </summary>
/// <param name="Id">The id to pass to <c>create --preset</c>.</param>
/// <param name="Name">The display name.</param>
/// <param name="CapacityBytes">The suggested capacity in bytes.</param>
/// <param name="Folders">The folders created on every mount.</param>
/// <param name="Variables">The environment variables pointed into the disk, as <c>NAME=folder</c>.</param>
public sealed record CliPreset(
    string Id, string Name, ulong CapacityBytes, IReadOnlyList<string> Folders, IReadOnlyList<string> Variables);

/// <summary>
/// A directory or file in a top list of the CLI <c>usage</c> output.
/// </summary>
/// <param name="Path">Full path on the disk.</param>
/// <param name="AllocatedBytes">Memory occupied, in bytes (streams included; a directory counts everything below it).</param>
/// <param name="LogicalBytes">Logical size, in bytes.</param>
/// <param name="FileCount">Number of files (1 for a file).</param>
public sealed record CliSpaceEntry(string Path, ulong AllocatedBytes, ulong LogicalBytes, int FileCount);

/// <summary>
/// Space taken by the files of one extension, in the CLI <c>usage</c> output.
/// </summary>
/// <param name="Extension">Lower-case extension with the dot, or <c>(none)</c>.</param>
/// <param name="FileCount">Number of files.</param>
/// <param name="AllocatedBytes">Memory occupied, in bytes.</param>
/// <param name="LogicalBytes">Logical size, in bytes.</param>
public sealed record CliSpaceExtension(string Extension, int FileCount, ulong AllocatedBytes, ulong LogicalBytes);

/// <summary>
/// Where a mounted disk's memory goes, as needed to render the CLI <c>usage</c> output.
/// </summary>
/// <param name="MountPoint">The drive letter or directory the disk is mounted at.</param>
/// <param name="CapacityBytes">The disk's capacity, in bytes.</param>
/// <param name="UsedBytes">Memory the disk's contents occupy, in bytes.</param>
/// <param name="LogicalBytes">The summed logical file sizes, in bytes.</param>
/// <param name="FileCount">Number of regular files.</param>
/// <param name="DirectoryCount">Number of directories, the root not counted.</param>
/// <param name="LinkCount">Number of symbolic links and junctions.</param>
/// <param name="StreamCount">Number of alternate data streams.</param>
/// <param name="TopDirectories">The directories using the most, largest first.</param>
/// <param name="TopFiles">The files using the most, largest first.</param>
/// <param name="TopExtensions">The extensions using the most, largest first.</param>
public sealed record CliSpaceUsage(
    string MountPoint,
    ulong CapacityBytes,
    ulong UsedBytes,
    ulong LogicalBytes,
    int FileCount,
    int DirectoryCount,
    int LinkCount,
    int StreamCount,
    IReadOnlyList<CliSpaceEntry> TopDirectories,
    IReadOnlyList<CliSpaceEntry> TopFiles,
    IReadOnlyList<CliSpaceExtension> TopExtensions);

/// <summary>
/// One entry of a disk's snapshot history, as needed to render the CLI <c>snapshot list</c>
/// table and to address a specific snapshot in <c>snapshot restore</c>/<c>snapshot delete</c>.
/// </summary>
/// <param name="Index">1-based index, newest first (1 = newest).</param>
/// <param name="TimestampUtc">When the snapshot was taken.</param>
/// <param name="SizeBytes">Size of the snapshot, in bytes.</param>
public sealed record CliSnapshotInfo(int Index, DateTimeOffset TimestampUtc, ulong SizeBytes);

/// <summary>
/// One entry of a directory listing, as needed to render the CLI <c>ls</c> table.
/// </summary>
public sealed record CliFileEntry(string Name, bool IsDirectory, ulong SizeBytes);

/// <summary>
/// Result of comparing a snapshot against a disk's live contents, as needed to render the CLI
/// <c>snapshot diff</c> output.
/// </summary>
public sealed record CliSnapshotDiff(
    IReadOnlyList<string> AddedFiles,
    IReadOnlyList<string> RemovedFiles,
    IReadOnlyList<string> ModifiedFiles,
    IReadOnlyList<string> AddedDirectories,
    IReadOnlyList<string> RemovedDirectories,
    int UnchangedFileCount);
