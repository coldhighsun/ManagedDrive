using ManagedDrive.Cli.Core;
using static ManagedDrive.App.ViewModels.MainViewModelHelpers;

namespace ManagedDrive.App.ViewModels;

/// <summary>
/// Disk operations exposed to the <c>mdrive</c> CLI (<see cref="ICliDiskController"/>).
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>
    /// Formats the disk currently mounted at <paramref name="mountPoint"/> without any
    /// interactive confirmation, for use by the CLI command channel.
    /// </summary>
    /// <param name="mountPoint">The mount point to format (e.g. <c>"R:"</c>).</param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> if the disk is read-only; or
    /// <c>(false, string.Empty)</c> if no disk is currently mounted at <paramref name="mountPoint"/>.
    /// </returns>
    public async Task<(bool Success, string Message)> FormatByMountPointAsync(string mountPoint)
    {
        _logger.LogInformation("CLI format requested for {MountPoint}.", mountPoint);

        var vm = FindDisk(mountPoint);
        if (vm == null)
        {
            return (false, string.Empty);
        }

        // The files the format may delete; the reply names the ones it actually did.
        var (result, error) = await FormatDiskAsync(vm, GetImagePathsToClean(vm));
        if (error is not null)
        {
            return (false, error);
        }

        if (!IsStillMounted(vm))
        {
            return (false, Loc.Format("Status.DiskNoLongerMounted", mountPoint));
        }

        if (!result.Formatted)
        {
            _logger.LogWarning("CLI format failed for {MountPoint}: disk is read-only.", mountPoint);
            return (false, Loc.Get("Msg.FormatDiskReadOnly"));
        }

        vm.Refresh();
        StatusText = Loc.Format("Status.FormatDisk", mountPoint);
        _logger.LogInformation("CLI format completed for {MountPoint}.", mountPoint);
        return (true, DescribeFormatImageCleanup(StatusText, vm.Disk.Options.PersistImagePath, result));
    }

    /// <summary>
    /// The reply of a CLI format: <paramref name="status"/> plus what happened to the image files.
    /// The disk's configured image is deleted and written again, empty, so it is reported as
    /// reset; only the previously used file (if any) is reported as deleted.
    /// </summary>
    internal static string DescribeFormatImageCleanup(string status, string? configuredImagePath, FormatResult result)
    {
        var (reset, deleted) = SplitCleanedImagePaths(configuredImagePath, result);

        var message = status;
        if (reset.Count > 0)
        {
            message += " " + Loc.Format("Status.FormatDiskImageReset", string.Join(", ", reset));
        }

        if (deleted.Count > 0)
        {
            message += " " + Loc.Format("Status.FormatDiskDeletedImages", string.Join(", ", deleted));
        }

        return message;
    }

    /// <summary>
    /// Splits the files a format cleaned up into the disk's configured image (which is written
    /// again, empty, so it was reset) and any other file (the previously used image, which was
    /// deleted).
    /// </summary>
    internal static (IReadOnlyList<string> Reset, IReadOnlyList<string> Deleted) SplitCleanedImagePaths(
        string? configuredImagePath, FormatResult result) =>
        ([.. result.CleanedImagePaths.Where(path => FilePathComparison.AreSame(path, configuredImagePath))],
         [.. result.CleanedImagePaths.Where(path => !FilePathComparison.AreSame(path, configuredImagePath))]);

    /// <summary>
    /// Mounts the contents of an archive file as a new read-only disk, for use by the CLI
    /// command channel (<c>mdrive mount-archive</c>). Mirrors <see cref="MountImageAsync"/> but
    /// sources content from <see cref="ArchiveNodeMapBuilder.PeekArchive"/> instead of
    /// <see cref="DiskImageSerializer.PeekHeader"/>, and forces the disk read-only since none of
    /// the supported archive formats support writing changes back.
    /// </summary>
    /// <param name="archivePath">Path to an existing archive file.</param>
    /// <param name="mountPoint">
    /// The drive letter to mount at (e.g. <c>"R:"</c>), or <c>null</c> to automatically pick the
    /// first free letter searching from <c>Z:</c> down to <c>D:</c> (used when the caller — e.g.
    /// the Explorer right-click context menu — has no way to prompt for one).
    /// </param>
    /// <param name="overrides">
    /// Per-field values the user explicitly passed via CLI flags; only
    /// <see cref="CliMountOverrides.AutoMount"/> applies here — every other field is meaningless
    /// for an archive-sourced disk and is ignored even if set.
    /// </param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> with a human-readable reason
    /// otherwise (mount point already in use, no free drive letter, archive already mounted by
    /// another disk, invalid archive file, or a mount failure).
    /// </returns>
    public async Task<(bool Success, string Message)> MountArchiveAsync(string archivePath, string? mountPoint, CliMountOverrides overrides)
    {
        _logger.LogInformation("CLI mount-archive requested: {ArchivePath} -> {MountPoint}.", archivePath, mountPoint ?? "(auto)");

        if (mountPoint == null)
        {
            mountPoint = FindFreeDriveLetter();
            if (mountPoint == null)
            {
                return (false, Loc.Get("Val.NoFreeDriveLetter"));
            }
        }
        else if (Disks.Any(d => string.Equals(d.MountPoint, mountPoint, StringComparison.OrdinalIgnoreCase)))
        {
            return (false, Loc.Format("Val.MountPointAlreadyMounted", mountPoint));
        }

        var otherDisks = GetOtherDiskOptions(excluding: null);
        if (!MountPointValidator.TryValidateDirectoryMountPoint(mountPoint, otherDisks.Select(d => d.MountPoint), out var mountPointError))
        {
            return (false, mountPointError!);
        }

        if (IsPathInUse(otherDisks, archivePath, d => d.SourceArchivePath))
        {
            return (false, Loc.Get("Val.ArchivePathInUse"));
        }

        ulong capacityBytes;
        string volumeLabel;
        try
        {
            (capacityBytes, volumeLabel) = await PeekArchiveAsync(archivePath);
        }
        catch (InvalidDataException)
        {
            return (false, Loc.Get("Val.ImportInvalidArchive"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, Loc.Format("Msg.MountFailed", ex.Message));
        }

        var savedProfile = _settingsStore.Load().Disks
            .FirstOrDefault(p => p.SourceArchivePath != null &&
                string.Equals(p.SourceArchivePath, archivePath, StringComparison.OrdinalIgnoreCase));

        var options = MountOptionsFactory.BuildArchiveOptions(
            savedProfile != null ? ProfileToOptions(savedProfile) : null,
            mountPoint, archivePath, capacityBytes, volumeLabel, overrides.AutoMount, overrides.CaseSensitive);

        try
        {
            var disk = await Task.Run(() => _mountManager.Mount(options));
            AddDiskSorted(new(disk));
            SaveSettings();
            StatusText = Loc.Format("Status.MountedWithCapacity", disk.MountPoint, options.VolumeLabel, options.CapacityBytes / (1024 * 1024));
            AppendArchiveCaseMergeNote(disk);
            _logger.LogInformation("CLI mount-archive succeeded: {ArchivePath} -> {MountPoint}.", archivePath, disk.MountPoint);
            TryOpenInExplorer(disk.MountPoint);
            return (true, StatusText);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CLI mount-archive failed for {ArchivePath}.", archivePath);
            return (false, Loc.Format("Msg.MountFailed", ex.Message));
        }
    }

    /// <summary>
    /// Mounts an existing <c>.mdr</c> disk image at <paramref name="mountPoint"/>, without any
    /// interactive dialogs, for use by the CLI command channel. Capacity and volume label are
    /// read directly from the image header (mirrors <c>ExecuteImportDiskAsync</c>'s non-interactive
    /// steps). If a saved profile referencing this exact <paramref name="imagePath"/> is found in
    /// settings, its other options (read-only, auto-mount, auto-save interval, compression level,
    /// snapshot limits, high-usage threshold) are reused instead of falling back to
    /// <see cref="DiskOptions"/> defaults; <paramref name="mountPoint"/> and the header-derived
    /// capacity/label always win over the profile's stored values. Any non-null field on
    /// <paramref name="overrides"/> wins over both the saved profile and the built-in default for
    /// that field.
    /// </summary>
    /// <param name="imagePath">Path to an existing <c>.mdr</c> image file.</param>
    /// <param name="mountPoint">The drive letter to mount at (e.g. <c>"R:"</c>).</param>
    /// <param name="overrides">
    /// Per-field values the user explicitly passed via CLI flags; <c>null</c> fields defer to the
    /// saved profile or built-in default.
    /// </param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> with a human-readable reason
    /// otherwise (mount point already in use, image already in use by another disk, invalid
    /// image file, or a mount failure).
    /// </returns>
    public async Task<(bool Success, string Message)> MountImageAsync(string imagePath, string mountPoint, CliMountOverrides overrides)
    {
        _logger.LogInformation("CLI mount requested: {ImagePath} -> {MountPoint}.", imagePath, mountPoint);

        if (Disks.Any(d => string.Equals(d.MountPoint, mountPoint, StringComparison.OrdinalIgnoreCase)))
        {
            return (false, Loc.Format("Val.MountPointAlreadyMounted", mountPoint));
        }

        var otherDisks = GetOtherDiskOptions(excluding: null);
        if (!MountPointValidator.TryValidateDirectoryMountPoint(mountPoint, otherDisks.Select(d => d.MountPoint), out var mountPointError))
        {
            return (false, mountPointError!);
        }

        if (IsPathInUse(otherDisks, imagePath, d => d.PersistImagePath))
        {
            return (false, Loc.Get("Val.ImagePathInUse"));
        }

        ulong capacityBytes;
        string volumeLabel;
        bool isEncrypted;
        try
        {
            DiskImageSerializer.PeekHeader(imagePath, out capacityBytes, out volumeLabel, out isEncrypted);
        }
        catch (InvalidDataException)
        {
            return (false, Loc.Get("Val.ImportInvalidImage"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, Loc.Format("Msg.MountFailed", ex.Message));
        }

        if (isEncrypted && overrides.Password is null)
        {
            return (false, Loc.Get("Val.CliPasswordRequired"));
        }

        // RamDisk.Create would otherwise encrypt the unprotected image with the given password and
        // delete its snapshots, so a stray --password must not be silently honoured.
        if (!isEncrypted && overrides.Password is not null)
        {
            return (false, Loc.Get("Val.CliPasswordNotApplicable"));
        }

        var savedProfile = _settingsStore.Load().Disks
            .FirstOrDefault(p => p.PersistImagePath != null &&
                string.Equals(p.PersistImagePath, imagePath, StringComparison.OrdinalIgnoreCase));

        var options = MountOptionsFactory.BuildImageOptions(
            savedProfile != null ? ProfileToOptions(savedProfile) : null,
            mountPoint, imagePath, capacityBytes, volumeLabel,
            new()
            {
                ReadOnly = overrides.ReadOnly,
                AutoMount = overrides.AutoMount,
                CaseSensitive = overrides.CaseSensitive,
                AutoSaveIntervalMinutes = overrides.AutoSaveIntervalMinutes,
                CompressionLevel = overrides.CompressionLevel,
                MaxSnapshotCount = overrides.MaxSnapshotCount,
                MaxSnapshotSizeBytes = overrides.MaxSnapshotSizeBytes,
                HighUsageWarnPercent = overrides.HighUsageWarnPercent,
            });

        try
        {
            var disk = await Task.Run(() => _mountManager.Mount(options, overrides.Password));
            AddDiskSorted(new(disk));
            SaveSettings();
            StatusText = Loc.Format("Status.MountedWithCapacity", disk.MountPoint, options.VolumeLabel, options.CapacityBytes / (1024 * 1024));
            _logger.LogInformation("CLI mount succeeded: {ImagePath} -> {MountPoint}.", imagePath, disk.MountPoint);
            return (true, StatusText);
        }
        catch (ImagePasswordRequiredException)
        {
            _logger.LogWarning("CLI mount failed for {ImagePath}: password required.", imagePath);
            return (false, Loc.Get("Val.CliPasswordRequired"));
        }
        catch (ImagePasswordIncorrectException)
        {
            _logger.LogWarning("CLI mount failed for {ImagePath}: incorrect password.", imagePath);
            return (false, Loc.Get("Val.CliPasswordIncorrect"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CLI mount failed for {ImagePath}.", imagePath);
            return (false, Loc.Format("Msg.MountFailed", ex.Message));
        }
    }

    /// <summary>
    /// Creates a brand-new, empty RAM disk at <paramref name="mountPoint"/>, without any
    /// interactive dialogs, for use by the CLI command channel.
    /// </summary>
    /// <param name="mountPoint">The drive letter to mount at (e.g. <c>"R:"</c>).</param>
    /// <param name="capacityBytes">The disk's capacity in bytes.</param>
    /// <param name="volumeLabel">The volume label, or <c>null</c> to use the built-in default.</param>
    /// <param name="imagePath">
    /// Optional path to persist the disk to (created on first save); <c>null</c> for a
    /// memory-only disk that is discarded on unmount.
    /// </param>
    /// <param name="password">Optional password to encrypt <paramref name="imagePath"/> with.</param>
    /// <param name="preset">The merged presets the disk is built from, or <c>null</c> for none.</param>
    /// <param name="caseSensitive">
    /// <c>true</c> to make names that differ only by case different files.
    /// </param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> with a human-readable reason
    /// otherwise (mount point already in use, invalid capacity, or image path collision).
    /// </returns>
    public async Task<(bool Success, string Message)> CreateByOptionsAsync(
        string mountPoint, ulong capacityBytes, string? volumeLabel, string? imagePath, string? password,
        PresetComposition? preset = null, bool caseSensitive = false)
    {
        _logger.LogInformation("CLI create requested: {MountPoint}, capacity {CapacityBytes} bytes.", mountPoint, capacityBytes);

        if (GetNewPasswordError(password) is { } passwordError)
        {
            return (false, passwordError);
        }

        if (Disks.Any(d => string.Equals(d.MountPoint, mountPoint, StringComparison.OrdinalIgnoreCase)))
        {
            return (false, Loc.Format("Val.MountPointAlreadyMounted", mountPoint));
        }

        var otherDisks = GetOtherDiskOptions(excluding: null);
        if (!MountPointValidator.TryValidateDirectoryMountPoint(mountPoint, otherDisks.Select(d => d.MountPoint), out var mountPointError))
        {
            return (false, mountPointError!);
        }

        if (capacityBytes == 0)
        {
            return (false, Loc.Get("Val.CliBadCapacity"));
        }

        imagePath = string.IsNullOrWhiteSpace(imagePath) ? null : imagePath.Trim();
        if (imagePath != null)
        {
            var imagePathError = CreateDiskOptionsBuilder.ValidateImagePath(imagePath, mountPoint, otherDisks) switch
            {
                CreateDiskValidationError.None => null,
                CreateDiskValidationError.BadImagePath => "Val.BadImagePath",
                CreateDiskValidationError.ImagePathIsSnapshot => "Val.ImagePathIsSnapshot",
                CreateDiskValidationError.ImagePathOnRamDisk => "Val.ImagePathOnRamDisk",
                _ => "Val.ImagePathInUse",
            };
            if (imagePathError is not null)
            {
                return (false, Loc.Get(imagePathError));
            }
        }

        var options = new DiskOptions
        {
            MountPoint = mountPoint,
            VolumeLabel = string.IsNullOrWhiteSpace(volumeLabel) ? "RAM Disk" : volumeLabel.Trim(),
            CapacityBytes = capacityBytes,
            PersistImagePath = imagePath,
            CaseSensitive = caseSensitive,
            CompressionLevel = preset?.CompressionLevel ?? ZstdLevels.Default,
            Folders = preset is { Folders.Count: > 0 } ? preset.Folders : null,
            EnvRedirects = preset is { EnvRedirects.Count: > 0 } ? preset.EnvRedirects : null,
        };

        try
        {
            var moved = await ReleaseClaimedPresetsAsync(options, null, null);
            var disk = await Task.Run(() => _mountManager.Mount(options, password));
            AddDiskSorted(new(disk));
            SaveSettings();
            StatusText = Loc.Format("Status.MountedWithCapacity", disk.MountPoint, options.VolumeLabel, options.CapacityBytes / (1024 * 1024));
            if (moved is not null)
            {
                StatusText = $"{StatusText} {moved}";
            }

            _logger.LogInformation("CLI create succeeded: {MountPoint}.", disk.MountPoint);
            return (true, StatusText);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CLI create failed for {MountPoint}.", mountPoint);
            return (false, Loc.Format("Msg.MountFailed", ex.Message));
        }
    }

    /// <summary>
    /// Creates a disk from presets for the CLI <c>create --preset</c>. An explicit capacity or label
    /// overrides what the presets suggest.
    /// </summary>
    /// <param name="mountPoint">The mount point of the new disk.</param>
    /// <param name="capacityBytes">The capacity, or <c>null</c> to use the presets' total.</param>
    /// <param name="volumeLabel">The label, or <c>null</c> to use the first preset's.</param>
    /// <param name="imagePath">Optional image path.</param>
    /// <param name="password">Optional image password.</param>
    /// <param name="presetNames">Ids of the presets to combine.</param>
    /// <param name="caseSensitive">
    /// <c>true</c> to make names that differ only by case different files.
    /// </param>
    /// <returns><c>(true, message)</c> on success; <c>(false, message)</c> with the reason otherwise.</returns>
    public async Task<(bool Success, string Message)> CreateWithPresetsByOptionsAsync(
        string mountPoint, ulong? capacityBytes, string? volumeLabel, string? imagePath, string? password, IReadOnlyList<string> presetNames,
        bool caseSensitive = false)
    {
        var chosen = new List<DiskPreset>();
        foreach (var name in presetNames)
        {
            var preset = BuiltInPresets.All.FirstOrDefault(p => string.Equals(p.Id, name, StringComparison.OrdinalIgnoreCase));
            if (preset is null)
            {
                return (false, Loc.Format("Val.CliUnknownPreset", name));
            }

            chosen.Add(preset);
        }

        var merged = PresetComposer.Merge(chosen);
        if (merged.Conflicts.Count > 0)
        {
            return (false, Loc.Format("Msg.PresetConflict", string.Join(", ", merged.Conflicts)));
        }

        return await CreateByOptionsAsync(
            mountPoint, capacityBytes ?? merged.CapacityBytes, volumeLabel ?? merged.VolumeLabel, imagePath, password, merged, caseSensitive);
    }

    /// <summary>
    /// Lists the built-in presets for the CLI <c>preset list</c>.
    /// </summary>
    /// <returns>The presets.</returns>
    public IReadOnlyList<CliPreset> GetCliPresets() =>
        BuiltInPresets.All.Select(preset => new CliPreset(
            preset.Id,
            Loc.Get($"Preset.{preset.Id}.Name"),
            preset.CapacityBytes,
            preset.Folders,
            preset.EnvRedirects.Select(r => $"{r.Variable}={r.SubPath}").ToList())).ToList();

    /// <summary>
    /// Applies non-destructive option changes (capacity, volume label, auto-save interval) to the
    /// disk currently mounted at <paramref name="mountPoint"/>, for use by the CLI command
    /// channel. Mirrors <c>ExecuteEditDiskAsync</c>'s live (non-remounting) path — drive-letter and
    /// read-only changes, which require a full remount, are out of scope for this method.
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
    /// otherwise — including an invalid capacity or a capacity reduction below current usage; or
    /// <c>(false, string.Empty)</c> if no disk is currently mounted at <paramref name="mountPoint"/>.
    /// </returns>
    public async Task<(bool Success, string Message)> EditByMountPointAsync(
        string mountPoint, ulong? capacityBytes, string? volumeLabel, uint? autoSaveIntervalMinutes, bool disableAutoSave)
    {
        _logger.LogInformation("CLI edit requested for {MountPoint}.", mountPoint);

        var vm = FindDisk(mountPoint);
        if (vm == null)
        {
            return (false, string.Empty);
        }

        if (capacityBytes == 0)
        {
            return (false, Loc.Get("Val.CliBadCapacity"));
        }

        // Computed from the options current when the apply runs, so an edit applied meanwhile
        // keeps the fields this command leaves alone.
        var result = await ApplyOptionsAsync(
            vm.Disk,
            current => current with
            {
                CapacityBytes = capacityBytes ?? current.CapacityBytes,
                VolumeLabel = string.IsNullOrWhiteSpace(volumeLabel) ? current.VolumeLabel : volumeLabel.Trim(),
                AutoSaveIntervalMinutes = disableAutoSave ? null : autoSaveIntervalMinutes ?? current.AutoSaveIntervalMinutes,
            });
        if (!result.Applied)
        {
            _logger.LogWarning("CLI edit failed for {MountPoint}: {Error}", mountPoint, result.Error);
            return (false, result.Error);
        }

        vm.Refresh();
        SaveSettings();
        // What this command applied, not a later read of the options.
        var applied = result.Change.After;
        StatusText = Loc.Format("Status.MountedWithCapacity", vm.MountPoint, applied.VolumeLabel, applied.CapacityBytes / (1024 * 1024));
        _logger.LogInformation("CLI edit completed for {MountPoint}.", mountPoint);
        return (true, StatusText);
    }

    /// <summary>
    /// Replaces the contents of the disk mounted at <paramref name="targetMountPoint"/> with a
    /// copy of the disk mounted at <paramref name="sourceMountPoint"/>'s current contents, for use
    /// by the CLI command channel. Mirrors <c>ExecuteCloneDiskAsync</c>'s clone-to-mounted-disk branch,
    /// but without the confirmation dialog.
    /// </summary>
    /// <param name="sourceMountPoint">The mount point to copy content from, e.g. <c>"R:"</c>.</param>
    /// <param name="targetMountPoint">The mount point to overwrite, e.g. <c>"S:"</c>.</param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> with a human-readable reason
    /// otherwise — including either mount point not being mounted, the target being read-only, or
    /// the target's capacity being smaller than the source's used bytes.
    /// </returns>
    public async Task<(bool Success, string Message)> CloneByMountPointAsync(string sourceMountPoint, string targetMountPoint)
    {
        _logger.LogInformation("CLI clone requested: {Source} -> {Target}.", sourceMountPoint, targetMountPoint);

        var source = FindDisk(sourceMountPoint);
        if (source == null)
        {
            return (false, Loc.Format("Msg.CliMountPointNotMounted", sourceMountPoint));
        }

        var target = FindDisk(targetMountPoint);
        if (target == null)
        {
            return (false, Loc.Format("Msg.CliMountPointNotMounted", targetMountPoint));
        }

        if (target == source)
        {
            return (false, Loc.Get("Val.CliCloneTargetIsSource"));
        }

        if (target.IsReadOnly)
        {
            return (false, Loc.Format("Val.CliCloneTargetReadOnly", targetMountPoint));
        }

        // Off the UI thread: copying a large disk's content would otherwise freeze the window.
        var (cloned, error) = await Task.Run(() =>
        {
            var ok = target.Disk.TryCloneFrom(source.Disk, out var cloneError);
            return (ok, cloneError);
        });

        if (!cloned)
        {
            _logger.LogWarning("CLI clone failed: {Source} -> {Target}: {Error}", sourceMountPoint, targetMountPoint, error);
            return (false, error ?? string.Empty);
        }

        // The target may have been unmounted while the clone ran off the UI thread.
        if (!IsStillMounted(target))
        {
            return (false, Loc.Format("Msg.CliMountPointNotMounted", targetMountPoint));
        }

        target.Refresh();
        _logger.LogInformation("CLI clone completed: {Source} -> {Target}.", sourceMountPoint, targetMountPoint);
        return (true, Loc.Format("Status.DiskCloned", sourceMountPoint, targetMountPoint));
    }

    /// <summary>
    /// Saves the disk currently mounted at <paramref name="mountPoint"/> to its backing image
    /// file immediately, for use by the CLI command channel.
    /// </summary>
    /// <param name="mountPoint">The mount point to save (e.g. <c>"R:"</c>).</param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> if no image path is configured
    /// or the save failed; or <c>(false, string.Empty)</c> if no disk is currently mounted at
    /// <paramref name="mountPoint"/>.
    /// </returns>
    public async Task<(bool Success, string Message)> SaveByMountPointAsync(string mountPoint)
    {
        _logger.LogInformation("CLI save requested for {MountPoint}.", mountPoint);

        var vm = FindDisk(mountPoint);
        if (vm == null)
        {
            return (false, string.Empty);
        }

        if (vm.Disk.Options.PersistImagePath == null)
        {
            return (false, Loc.Get("Msg.SaveImageNoPath"));
        }

        try
        {
            await Task.Run(() => vm.Disk.SaveToImageWithSnapshot());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CLI save failed for {MountPoint}.", mountPoint);
            return (false, Loc.Format("Msg.SaveImageFailed", ex.Message));
        }

        StatusText = Loc.Format("Status.ImageSaved", mountPoint);
        _logger.LogInformation("CLI save completed for {MountPoint}.", mountPoint);
        return (true, StatusText);
    }

    /// <summary>
    /// Sets or removes the encryption password of the disk currently mounted at
    /// <paramref name="mountPoint"/>, for use by the CLI command channel. Takes effect on the
    /// next save — mirrors <c>ExecuteEditDiskAsync</c>'s live (non-remounting) password-change path,
    /// since <see cref="RamDisk.SetPassword"/> doesn't require a remount by itself.
    /// </summary>
    /// <param name="mountPoint">The mount point to change, e.g. <c>"R:"</c>.</param>
    /// <param name="newPassword">The new password, or <see langword="null"/> to remove protection.</param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, error)</c> if the password could not be set;
    /// or <c>(false, string.Empty)</c> if no disk is currently mounted at <paramref name="mountPoint"/>.
    /// </returns>
    public async Task<(bool Success, string Message)> SetPasswordByMountPointAsync(string mountPoint, string? newPassword)
    {
        _logger.LogInformation("CLI set-password requested for {MountPoint}.", mountPoint);

        var vm = FindDisk(mountPoint);
        if (vm == null)
        {
            return (false, string.Empty);
        }

        if (GetNewPasswordError(newPassword) is { } lengthError)
        {
            return (false, lengthError);
        }

        if (await Task.Run(() => TrySetPassword(vm.Disk, newPassword)) is { } error)
        {
            return (false, error);
        }

        _logger.LogInformation("CLI set-password completed for {MountPoint}.", mountPoint);
        return (true, newPassword is null
            ? Loc.Format("Status.PasswordRemoved", mountPoint)
            : Loc.Format("Status.PasswordSet", mountPoint));
    }

    /// <summary>
    /// Opens <paramref name="path"/> in Explorer, logging instead of throwing when that fails so a
    /// cosmetic launch problem is never reported as a failed operation.
    /// </summary>
    /// <param name="path">The folder to open.</param>
    private void TryOpenInExplorer(string path)
    {
        try
        {
            Process.Start("explorer.exe", path);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not open {Path} in Explorer.", path);
        }
    }

    /// <summary>
    /// Applies the dialogs' password length rule to a password the CLI is about to encrypt
    /// something with (a new disk, a changed password or an export), which would otherwise accept
    /// an empty or oversized one. Not used for unlocking an existing image: its password may
    /// predate the rule.
    /// </summary>
    /// <param name="password">The password, or <see langword="null"/> when none is being set.</param>
    /// <returns>The localized error message, or <see langword="null"/> when the password is acceptable.</returns>
    internal static string? GetNewPasswordError(string? password) =>
        password is null ? null : CreateDiskOptionsBuilder.ValidatePasswordLength(password) switch
        {
            CreateDiskValidationError.PasswordTooShort => Loc.Format("Val.PasswordTooShort", CreateDiskOptionsBuilder.MinPasswordLength),
            CreateDiskValidationError.PasswordTooLong => Loc.Format("Val.PasswordTooLong", CreateDiskOptionsBuilder.MaxPasswordLength),
            _ => null,
        };

    /// <summary>
    /// Calls <see cref="RamDisk.SetPassword"/>, turning the expected failure (plaintext snapshots
    /// that could not be deleted before encrypting) into a user-facing message instead of an
    /// exception. Safe to call off the UI thread.
    /// </summary>
    /// <param name="disk">The disk whose password is changed.</param>
    /// <param name="newPassword">The new password, or <see langword="null"/> to remove protection.</param>
    /// <returns>The localized error message, or <see langword="null"/> on success.</returns>
    private string? TrySetPassword(RamDisk disk, string? newPassword)
    {
        try
        {
            disk.SetPassword(newPassword);
            return null;
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Setting the password of {MountPoint} failed.", disk.Options.MountPoint);
            return Loc.Format("Msg.SetPasswordFailed", ex.Message);
        }
    }

    /// <summary>
    /// Describes the configuration and current state of the disk currently mounted at
    /// <paramref name="mountPoint"/>, for use by the CLI command channel.
    /// </summary>
    /// <param name="mountPoint">The mount point to describe, e.g. <c>"R:"</c>.</param>
    /// <returns>
    /// <c>(true, string.Empty, details)</c> on success, or <c>(false, string.Empty, null)</c> if no
    /// disk is currently mounted at <paramref name="mountPoint"/>.
    /// </returns>
    public async Task<(bool Success, string Message, CliDiskDetails? Details)> GetDiskInfoByMountPointAsync(string mountPoint)
    {
        _logger.LogInformation("CLI info requested for {MountPoint}.", mountPoint);

        var vm = FindDisk(mountPoint);
        if (vm == null)
        {
            return (false, string.Empty, null);
        }

        var disk = vm.Disk;
        var options = disk.Options;

        int? snapshotCount = null;
        if (options.PersistImagePath is { } imagePath)
        {
            snapshotCount = (await Task.Run(() => SnapshotManager.ListSnapshots(imagePath))).Count;
        }

        return (true, string.Empty, new CliDiskDetails(
            vm.MountPoint,
            vm.VolumeLabel,
            disk.UsedBytes,
            disk.TotalBytes,
            options.ReadOnly,
            options.PersistImagePath,
            options.SourceArchivePath,
            disk.IsPasswordProtected,
            options.AutoSaveIntervalMinutes,
            options.CompressionLevel.ToString(),
            options.MaxSnapshotCount,
            options.MaxSnapshotSizeBytes,
            snapshotCount,
            disk.LastSaveTime,
            options.CaseSensitive));
    }

    /// <summary>
    /// Analyses what uses the memory of the disk currently mounted at <paramref name="mountPoint"/>,
    /// for use by the CLI command channel.
    /// </summary>
    /// <param name="mountPoint">The mount point to analyse, e.g. <c>"R:"</c>.</param>
    /// <param name="top">How many entries each top list holds.</param>
    /// <returns>
    /// <c>(true, string.Empty, usage)</c> on success, or <c>(false, string.Empty, null)</c> if no
    /// disk is currently mounted at <paramref name="mountPoint"/>.
    /// </returns>
    public async Task<(bool Success, string Message, CliSpaceUsage? Usage)> GetSpaceUsageByMountPointAsync(string mountPoint, int top)
    {
        _logger.LogInformation("CLI usage requested for {MountPoint}.", mountPoint);

        var vm = FindDisk(mountPoint);
        if (vm == null)
        {
            return (false, string.Empty, null);
        }

        var disk = vm.Disk;
        var report = await Task.Run(() => SpaceUsageAnalyzer.Analyze(disk.GetAllNodes(), top, disk.Options.CaseSensitive));

        static CliSpaceEntry ToEntry(SpaceUsageEntry e) => new(e.Path, e.Allocated, e.Logical, e.FileCount);

        return (true, string.Empty, new CliSpaceUsage(
            vm.MountPoint,
            disk.TotalBytes,
            report.TotalAllocated,
            report.TotalLogical,
            report.FileCount,
            report.DirectoryCount,
            report.LinkCount,
            report.StreamCount,
            report.TopDirectories.Select(ToEntry).ToList(),
            report.TopFiles.Select(ToEntry).ToList(),
            report.TopExtensions.Select(e => new CliSpaceExtension(e.Extension, e.FileCount, e.Allocated, e.Logical)).ToList()));
    }

    /// <summary>
    /// Lists the immediate children of <paramref name="path"/> on the disk currently mounted at
    /// <paramref name="mountPoint"/>, for use by the CLI command channel.
    /// </summary>
    /// <param name="mountPoint">The mount point to list, e.g. <c>"R:"</c>.</param>
    /// <param name="path">The directory to list; <c>null</c> or empty lists the root.</param>
    /// <returns>
    /// <c>(true, string.Empty, entries)</c> on success (an empty list when the directory has no
    /// children); <c>(false, message, null)</c> if <paramref name="path"/> doesn't exist or names
    /// a file; or <c>(false, string.Empty, null)</c> if no disk is currently mounted at
    /// <paramref name="mountPoint"/>.
    /// </returns>
    public async Task<(bool Success, string Message, IReadOnlyList<CliFileEntry>? Entries)> ListFilesByMountPointAsync(string mountPoint, string? path)
    {
        _logger.LogInformation("CLI ls requested for {MountPoint}, path {Path}.", mountPoint, path);

        var vm = FindDisk(mountPoint);
        if (vm == null)
        {
            return (false, string.Empty, null);
        }

        var disk = vm.Disk;
        var normalizedPath = NormalizeListPath(path);

        // Off the UI thread: both the copy of the node map and the scan grow with the disk.
        var entries = await Task.Run(() => ListDirectory(disk, normalizedPath));

        return entries == null
            ? (false, Loc.Format("Msg.CliPathNotFound", normalizedPath), null)
            : (true, string.Empty, entries);
    }

    /// <summary>
    /// Collects the immediate children of one directory of a disk.
    /// </summary>
    /// <param name="disk">The disk to list.</param>
    /// <param name="normalizedPath">The directory, as returned by <see cref="NormalizeListPath"/>.</param>
    /// <returns>The entries, or <c>null</c> if the path is not a directory of the disk.</returns>
    private static IReadOnlyList<CliFileEntry>? ListDirectory(RamDisk disk, string normalizedPath)
    {
        var nodes = disk.GetAllNodes();

        // Paths are compared the way the disk compares names, so \A and \a stay apart when it is
        // case-sensitive.
        var comparison = disk.Options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        if (normalizedPath != "\\" && !nodes.Any(n =>
            string.Equals(n.Key, normalizedPath, comparison) && n.Value.IsDirectory))
        {
            return null;
        }

        return nodes
            .Where(n => n.Key != "\\" && !n.Value.IsStream &&
                string.Equals(GetParentPath(n.Key), normalizedPath, comparison))
            .Select(n => new CliFileEntry(n.Value.LeafName, n.Value.IsDirectory, n.Value.FileInfo.FileSize))
            .ToList();
    }

    /// <summary>
    /// Normalizes a CLI-supplied directory path into the backslash-rooted form used by
    /// <see cref="FileNode.FilePath"/> (e.g. <c>"Folder"</c> or <c>"/Folder"</c> both become
    /// <c>"\Folder"</c>), for <see cref="ListFilesByMountPointAsync"/>.
    /// </summary>
    /// <param name="path">The raw path, or <c>null</c>/empty for the root.</param>
    /// <returns>The normalized, backslash-rooted path with no trailing separator (except the root itself).</returns>
    private static string NormalizeListPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "\\";
        }

        var normalized = path.Replace('/', '\\').Trim();
        if (!normalized.StartsWith('\\'))
        {
            normalized = "\\" + normalized;
        }

        return normalized.Length > 1 ? normalized.TrimEnd('\\') : normalized;
    }

    /// <summary>
    /// Returns the parent directory path of <paramref name="nodePath"/> (e.g. <c>"\Folder\File.txt"</c>
    /// → <c>"\Folder"</c>), for <see cref="ListFilesByMountPointAsync"/>.
    /// </summary>
    /// <param name="nodePath">A full node path as stored in <see cref="FileNode.FilePath"/>.</param>
    /// <returns>The parent directory path, or <c>"\"</c> for a root-level node.</returns>
    private static string GetParentPath(string nodePath)
    {
        var separatorIndex = nodePath.LastIndexOf('\\');
        return separatorIndex <= 0 ? "\\" : nodePath[..separatorIndex];
    }

    /// <summary>
    /// Exports the disk currently mounted at <paramref name="mountPoint"/> to a standalone file,
    /// for use by the CLI command channel. Mirrors <c>ExecuteCloneOrExportDisk</c>'s export
    /// branch but without any dialogs/busy overlay.
    /// </summary>
    /// <param name="mountPoint">The mount point to export, e.g. <c>"R:"</c>.</param>
    /// <param name="outputPath">Destination file path to write the export to.</param>
    /// <param name="archiveFormat"><c>null</c> to export a <c>.mdr</c> image; otherwise the archive container format.</param>
    /// <param name="compressionLevel">Compression level applied to the export.</param>
    /// <param name="password">
    /// Password to encrypt the exported <c>.mdr</c> image with, or <c>null</c> for no encryption.
    /// Ignored when <paramref name="archiveFormat"/> is set.
    /// </param>
    /// <returns>
    /// <c>(true, message)</c> on success; <c>(false, message)</c> if the export failed; or
    /// <c>(false, string.Empty)</c> if no disk is currently mounted at <paramref name="mountPoint"/>.
    /// </returns>
    public async Task<(bool Success, string Message)> ExportByMountPointAsync(
        string mountPoint, string outputPath, Core.Archive.ArchiveExportFormat? archiveFormat, int compressionLevel, string? password)
    {
        _logger.LogInformation("CLI export requested: {MountPoint} -> {OutputPath}.", mountPoint, outputPath);

        var vm = FindDisk(mountPoint);
        if (vm == null)
        {
            return (false, string.Empty);
        }

        // Same destination rules as the Clone Disk dialog: never overwrite a live disk's own image
        // (its auto-save may be writing it) or write onto a RAM disk.
        var otherDisks = GetOtherDiskOptions(excluding: null);
        if (CloneDiskDialog.GetExportPathError(outputPath, otherDisks, [.. otherDisks.Select(d => d.MountPoint)]) is { } errorKey)
        {
            _logger.LogWarning("CLI export rejected: {MountPoint} -> {OutputPath} ({Reason}).", mountPoint, outputPath, errorKey);
            return (false, Loc.Get(errorKey));
        }

        // The password is ignored for archive exports, so only an image export has one to check.
        if (archiveFormat is null && GetNewPasswordError(password) is { } passwordError)
        {
            return (false, passwordError);
        }

        try
        {
            if (archiveFormat is { } format)
            {
                await Task.Run(() => vm.Disk.ExportToArchive(outputPath, format, compressionLevel));
            }
            else
            {
                await Task.Run(() => vm.Disk.ExportToImage(outputPath, compressionLevel, password));
            }

            StatusText = Loc.Format("Status.DiskExported", vm.MountPoint, outputPath);
            _logger.LogInformation("CLI export completed: {MountPoint} -> {OutputPath}.", mountPoint, outputPath);
            return (true, StatusText);
        }
        catch (OperationCanceledException)
        {
            // No token is passed in, so the only canceller is the disk's own Dispose: it was
            // unmounted while the export was running.
            _logger.LogWarning("CLI export cancelled because the disk was unmounted: {MountPoint} -> {OutputPath}.", mountPoint, outputPath);
            return (false, Loc.Format("Msg.ExportCancelledByUnmount", mountPoint));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CLI export failed: {MountPoint} -> {OutputPath}.", mountPoint, outputPath);
            return (false, Loc.Format("Msg.SaveImageFailed", ex.Message));
        }
    }

    /// <summary>
    /// Unmounts the disk currently mounted at <paramref name="mountPoint"/> without any
    /// interactive confirmation, for use by the CLI command channel. Resets TEMP first if it
    /// currently points into the disk being unmounted.
    /// </summary>
    /// <param name="mountPoint">The mount point to unmount (e.g. <c>"R:"</c>).</param>
    /// <param name="deleteImage">
    /// If <c>true</c>, also deletes the disk's backing image file (and any snapshots) or source
    /// archive file after unmounting.
    /// </param>
    /// <returns>
    /// <c>Unmounted</c> is <c>true</c> if a mounted disk was found and unmounted; <c>false</c> if
    /// no disk is currently mounted at <paramref name="mountPoint"/>, or if saving its image failed
    /// and it was therefore left mounted. <c>SaveError</c> is the message of a failed image save
    /// (before or during the unmount), or <c>null</c> if it succeeded.
    /// </returns>
    public async Task<(bool Unmounted, string? SaveError)> UnmountByMountPointAsync(string mountPoint, bool deleteImage = false)
    {
        _logger.LogInformation("CLI unmount requested for {MountPoint} (deleteImage: {DeleteImage}).", mountPoint, deleteImage);

        var vm = FindDisk(mountPoint);
        if (vm == null)
        {
            return (false, null);
        }

        var persistImagePath = vm.PersistImagePath;
        var sourceArchivePath = vm.Disk.Options.SourceArchivePath;

        // Not when the image is to be deleted anyway.
        if (!deleteImage && await SaveBeforeUnmountAsync(vm, showOverlay: false) is { } error)
        {
            ShowUnmountResult(mountPoint, error);
            return (false, error.Message);
        }

        await RestoreTempBeforeUnmountAsync(vm);

        var saveError = await UnmountDiskAsync(vm);

        await DeleteDiskImageIfRequestedAsync(deleteImage, persistImagePath, sourceArchivePath);

        SaveSettings();
        ShowUnmountResult(mountPoint, saveError);
        return (true, saveError?.Message);
    }
}
