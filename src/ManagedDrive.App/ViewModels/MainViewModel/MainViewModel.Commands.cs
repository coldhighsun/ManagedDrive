using System.Windows.Input;
using static ManagedDrive.App.ViewModels.MainViewModelHelpers;

namespace ManagedDrive.App.ViewModels;

/// <summary>
/// WPF command handlers (toolbar, context menu, import/export flows).
/// </summary>
public sealed partial class MainViewModel
{
    private void ExecuteAbout()
    {
        _logger.LogInformation("About dialog opened.");

        AppDialogs.ShowAbout(UpdateCheckService, Application.Current.MainWindow, IsExiting);
    }

    private async Task ExecuteCloneDiskAsync(DiskViewModel? vm)
    {
        if (vm == null || RejectIfBusy())
        {
            return;
        }

        var targets = Disks.Where(d => d != vm && !d.IsReadOnly && !d.IsRemounting).ToList();

        // Include the source disk's own options (excluding: null) so exporting to a path that
        // the source itself is already persisting to is also rejected — that file may be
        // concurrently written by the source's auto-save timer.
        var dialog = new CloneDiskDialog(vm, targets, GetOtherDiskOptions(excluding: null))
        {
            Owner = Application.Current.MainWindow
        };

        if (dialog.ShowDialog() != true || !IsStillMounted(vm))
        {
            return;
        }

        if (dialog.TargetDisk is { } target)
        {
            var confirm = new ConfirmDialog(
                Loc.Get("Msg.CloneDiskConfirmTitle"),
                Loc.Format("Msg.CloneDiskConfirmBody", vm.MountPoint, target.MountPoint, target.VolumeLabel))
            {
                Owner = Application.Current.MainWindow
            };

            if (confirm.ShowDialog() != true || !IsStillMounted(vm) || !IsStillMounted(target))
            {
                return;
            }

            // Copying every file's content is memory-bound work that scales with the disk's used
            // size, so it runs off the UI thread behind the busy overlay (which also stops another
            // long operation from starting meanwhile).
            if (!TryStartBusyOverlay(Loc.Get("Busy.CloningDisk"), indeterminate: true))
            {
                return;
            }

            bool cloned;
            string? error;
            try
            {
                (cloned, error) = await Task.Run(() =>
                {
                    var ok = target.Disk.TryCloneFrom(vm.Disk, out var cloneError);
                    return (ok, cloneError);
                });
            }
            finally
            {
                BusyOverlay.Stop();
            }

            if (!cloned)
            {
                _logger.LogWarning("Clone disk failed: {Source} -> {Target}: {Error}", vm.MountPoint, target.MountPoint, error);
                ShowWarning(error);
                return;
            }

            // The target may have been unmounted while the clone ran off the UI thread.
            if (!IsStillMounted(target))
            {
                return;
            }

            target.Refresh();
            StatusText = Loc.Format("Status.DiskCloned", vm.MountPoint, target.MountPoint);
            _logger.LogInformation("Disk cloned: {Source} -> {Target}.", vm.MountPoint, target.MountPoint);
        }
        else if (dialog.ExportPath is { } exportPath)
        {
            _logger.LogInformation("Disk export requested: {Source} -> {ExportPath}.", vm.MountPoint, exportPath);
            using var cts = new CancellationTokenSource();
            if (!TryStartBusyOverlay(Loc.Get("Busy.ExportingImage"), totalBytes: vm.Disk.UsedBytes, cancellationSource: cts))
            {
                return;
            }

            var progress = CreateOverlayProgress();
            try
            {
                if (dialog.ExportArchiveFormat is { } archiveFormat)
                {
                    await Task.Run(() => vm.Disk.ExportToArchive(exportPath, archiveFormat, dialog.ExportCompressionLevel, progress, cts.Token));
                }
                else
                {
                    await Task.Run(() => vm.Disk.ExportToImage(exportPath, dialog.ExportCompressionLevel, progress: progress, cancellationToken: cts.Token));
                }
                StatusText = Loc.Format("Status.DiskExported", vm.MountPoint, exportPath);
                _logger.LogInformation("Disk export completed: {Source} -> {ExportPath}.", vm.MountPoint, exportPath);
            }
            catch (OperationCanceledException)
            {
                StatusText = Loc.Get("Status.OperationCancelled");
                _logger.LogInformation("Disk export cancelled: {Source} -> {ExportPath}.", vm.MountPoint, exportPath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Disk export failed: {Source} -> {ExportPath}.", vm.MountPoint, exportPath);
                ShowError(Loc.Format("Msg.SaveImageFailed", ex.Message));
            }
            finally
            {
                progress.Complete();
                BusyOverlay.Stop();
            }
        }
    }

    private async Task ExecuteCreateDiskAsync()
    {
        var config = _settingsStore.Load();
        var dialog = new CreateDiskDialog(
            GetOtherDiskOptions(excluding: null),
            config.DefaultCompressionLevel,
            config.DefaultImageDirectory,
            ConfirmTempDirWarning)
        {
            Owner = Application.Current.MainWindow
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        _logger.LogInformation("Create disk requested: {MountPoint}, capacity {CapacityBytes} bytes.",
            dialog.Result!.MountPoint, dialog.Result!.CapacityBytes);
        var moved = await ReleaseClaimedPresetsAsync(dialog.Result!, null, null);
        await MountAndAddAsync(dialog.Result!, dialog.PasswordChanged ? dialog.Password : null);
        if (moved is not null)
        {
            StatusText = $"{StatusText} {moved}";
        }
    }

    /// <summary>
    /// How many colliding name pairs <see cref="RefuseCaseSensitiveOffAsync"/> lists in its message.
    /// </summary>
    private const int CaseCollisionExamples = 5;

    /// <summary>
    /// Checks whether the case-sensitive disk <paramref name="vm"/> holds names that differ only by
    /// case and, if so, tells the user why case sensitivity cannot be turned off yet. The scan runs
    /// off the UI thread.
    /// </summary>
    /// <param name="vm">The disk being edited.</param>
    /// <returns>
    /// <c>true</c> when the edit must be abandoned: colliding names exist, or the disk was
    /// unmounted while the scan ran. <c>false</c> when it is safe to continue.
    /// </returns>
    private async Task<bool> RefuseCaseSensitiveOffAsync(DiskViewModel vm)
    {
        var collisions = await Task.Run(() => vm.Disk.FindCaseCollisions(CaseCollisionExamples));
        if (!IsStillMounted(vm))
        {
            return true;
        }

        if (collisions.Count == 0)
        {
            return false;
        }

        _logger.LogWarning(
            "Turning off case sensitivity refused for {MountPoint}: names collide, e.g. {First} and {Second}.",
            vm.MountPoint, collisions[0].First, collisions[0].Second);

        var examples = string.Join(Environment.NewLine, collisions.Select(c => $"{c.First}  =  {c.Second}"));
        AppMessageBox.Show(
            Loc.Format("Msg.CaseSensitiveOffBlocked", vm.MountPoint, examples),
            Loc.Get("Msg.EditDiskConfirmTitle"),
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
        return true;
    }

    /// <summary>
    /// Mounts a disk again with the options it had before a failed edit.
    /// </summary>
    /// <param name="previous">The options the disk had before the edit.</param>
    /// <param name="password">The password of the disk's image, or <c>null</c> when it has none.</param>
    /// <returns><c>true</c> when the disk is mounted again; <c>false</c> when this failed too.</returns>
    private async Task<bool> TryRemountPreviousAsync(DiskOptions previous, string? password)
    {
        try
        {
            var disk = await Task.Run(() => _mountManager.Mount(previous, password));
            AddDiskSorted(new(disk));
            SaveSettings();
            StatusText = Loc.Format("Status.Mounted", disk.MountPoint, previous.VolumeLabel);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Remounting {MountPoint} with its previous options failed.", previous.MountPoint);
            return false;
        }
    }

    private async Task ExecuteEditDiskAsync(DiskViewModel? vm)
    {
        if (vm == null)
        {
            return;
        }

        // What the dialog starts from: an edit is merged onto the options current when it is
        // applied, field by field (folders and redirects entry by entry), so whatever another
        // change (the CLI, a preset moved to another disk) set while the dialog was open survives
        // unless the user changed that field or entry too.
        var opened = vm.Disk.Options;
        var effectiveOptions = WithEnvironmentPresets(opened);
        var dialog = new CreateDiskDialog(effectiveOptions, GetOtherDiskOptions(excluding: vm), vm.Disk.CurrentPassword, ConfirmTempDirWarning)
        {
            Owner = Application.Current.MainWindow
        };

        if (dialog.ShowDialog() != true || !IsStillMounted(vm))
        {
            return;
        }

        var edited = dialog.Result!;
        var old = vm.Disk.Options;
        var newOptions = DiskOptionsMerge.MergeEdit(opened, edited, old);
        var needsRemount = DiskOptionsMerge.RequiresRemount(old, newOptions);

        _logger.LogInformation("Edit disk requested: {MountPoint} (remount: {NeedsRemount}).", vm.MountPoint, needsRemount);

        // Before anything is confirmed or unmounted: turning case sensitivity off would merge names
        // that differ only by case, so the remount would fail and leave the disk unmounted.
        if (DiskOptionsMerge.TurnsOffCaseSensitivity(old, newOptions) && await RefuseCaseSensitiveOffAsync(vm))
        {
            return;
        }

        string? movedPresets = null;

        if (dialog.PasswordChanged && dialog.Password is null && vm.Disk.IsPasswordProtected)
        {
            var confirmRemove = new ConfirmDialog(
                Loc.Get("Msg.RemovePasswordConfirmTitle"),
                Loc.Get("Msg.RemovePasswordConfirmBody"))
            {
                Owner = Application.Current.MainWindow
            };

            if (confirmRemove.ShowDialog() != true || !IsStillMounted(vm))
            {
                return;
            }

            _logger.LogInformation("Password removal confirmed for disk {MountPoint}.", vm.MountPoint);
        }
        else if (dialog.PasswordChanged && dialog.Password is not null && !vm.Disk.IsPasswordProtected &&
            newOptions.PersistImagePath is { } imagePath &&
            (await Task.Run(() => SnapshotManager.ListSnapshots(imagePath))).Count > 0)
        {
            // RamDisk.SetPassword deletes the existing plaintext snapshots when encryption is added.
            var confirmAdd = new ConfirmDialog(
                Loc.Get("Msg.AddPasswordConfirmTitle"),
                Loc.Get("Msg.AddPasswordConfirmBody"))
            {
                Owner = Application.Current.MainWindow
            };

            if (confirmAdd.ShowDialog() != true || !IsStillMounted(vm))
            {
                return;
            }

            _logger.LogInformation("Password addition confirmed for disk {MountPoint}.", vm.MountPoint);
        }
        else if (dialog.PasswordChanged)
        {
            _logger.LogInformation("Password changed for disk {MountPoint}.", vm.MountPoint);
        }

        if (needsRemount)
        {
            var body = Loc.Format("Msg.EditDiskConfirmBody", vm.MountPoint, vm.VolumeLabel);
            if (vm.IsCurrentTempDir)
            {
                body += "\n\n" + Loc.Get("Msg.TempDirWillBeReset");
            }

            var confirm = new ConfirmDialog(Loc.Get("Msg.EditDiskConfirmTitle"), body)
            {
                Owner = Application.Current.MainWindow
            };

            if (confirm.ShowDialog() != true || !IsStillMounted(vm))
            {
                return;
            }

            // The dialogs above can stay open as long as the user likes while the disk stays
            // writable, so a pair of names differing only by case may have appeared since the first
            // check; one more scan (milliseconds) is cheaper than a remount that fails.
            if (DiskOptionsMerge.TurnsOffCaseSensitivity(old, newOptions) && await RefuseCaseSensitiveOffAsync(vm))
            {
                return;
            }

            // Before anything is changed: if the image cannot be written, the new mount would load the
            // previous one and silently roll the disk back, so the edit is abandoned instead.
            if (await SaveBeforeUnmountAsync(vm, showOverlay: true) is { } saveError)
            {
                ShowError(Loc.Format("Msg.RemountSaveFailed", vm.MountPoint, saveError.Message));
                return;
            }

            // From here on the disk is out of reach of every other command and CLI request (see
            // ResolveTarget/FindDisk/IsStillMounted): its RamDisk is about to be disposed, and a
            // second edit racing this one would otherwise mount the same image twice.
            SetRemounting(vm, true);
            await RestoreTempBeforeUnmountAsync(vm);

            var currentPassword = vm.Disk.CurrentPassword;
            var oldMountPoint = old.MountPoint;

            try
            {
                // Inside the try: MountManager.Unmount drops the disk from its list before
                // disposing it, so a throw here leaves it just as unmounted as a Mount failure.
                // Writes made since the save above are only covered by the one inside Unmount; if that
                // fails the new mount loads an older image, which the user must be told.
                Exception? finalSaveError = null;
                void OnFinalSaveFailed(object? sender, Exception ex) => finalSaveError = ex;
                var oldDisk = vm.Disk;
                oldDisk.SaveFailed += OnFinalSaveFailed;
                try
                {
                    await Task.Run(() => _mountManager.Unmount(oldMountPoint));
                }
                finally
                {
                    oldDisk.SaveFailed -= OnFinalSaveFailed;
                }

                // Merged again now that the disk is gone: the confirmations above took as long as the
                // user wanted, and unmounting waited for any apply still in flight, so these are the
                // disk's final options. The environment-backed view is moved onto them the same way,
                // so the presets released below only differ by what the user changed.
                old = vm.Disk.Options;
                newOptions = DiskOptionsMerge.MergeEdit(opened, edited, old);
                var effectiveBefore = DiskOptionsMerge.MergeEdit(opened, effectiveOptions, old);

                // A password failure must not escape the lambda: the disk is already mounted by
                // then, and the catch below would drop it from Disks while it stays mounted.
                string? passwordError = null;
                var disk = await Task.Run(() =>
                {
                    var mounted = _mountManager.Mount(newOptions, currentPassword);
                    if (dialog.PasswordChanged)
                    {
                        passwordError = TrySetPassword(mounted, dialog.Password);
                    }
                    return mounted;
                });

                // The new mount worked; only now are the presets taken from the other disks, before
                // AddDiskSorted applies this disk's variables.
                movedPresets = await ReleaseClaimedPresetsAsync(newOptions, effectiveBefore, vm);
                vm.Dispose();

                // Removing the old disk makes OnDisksChangedRestoreEnvRedirects put back every variable
                // recorded for its mount point, whatever the new options list (see the Restore tests in
                // UserEnvironmentRedirectorTests). That is what makes turning a disk that redirected
                // TEMP or caches into a read-only one safe: the dialog only makes the user untick the
                // presets, it does not restore the variables itself.
                Disks.Remove(vm);
                AddDiskSorted(new(disk));
                SaveSettings();
                StatusText = Loc.Format("Status.MountedWithCapacity", disk.MountPoint, newOptions.VolumeLabel, newOptions.CapacityBytes / (1024 * 1024));
                if (movedPresets is not null)
                {
                    StatusText = $"{StatusText} {movedPresets}";
                }
                if (passwordError != null)
                {
                    ShowError(passwordError);
                }
                if (finalSaveError is not null)
                {
                    ShowError(Loc.Format("Status.SaveFailed", oldMountPoint, finalSaveError.Message));
                }
                _logger.LogInformation("Edit disk remount succeeded: {OldMountPoint} -> {NewMountPoint}.", oldMountPoint, disk.MountPoint);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Edit disk remount failed: {OldMountPoint} -> {NewMountPoint}.", oldMountPoint, newOptions.MountPoint);
                vm.Dispose();
                Disks.Remove(vm);

                // A name pair differing only by case can appear after the last check, while the disk
                // was still writable; the new mount then refuses the image. Put the disk back with
                // its previous options instead of leaving it unmounted.
                if (CaseCollision.IsCaseCollision(ex) &&
                    DiskOptionsMerge.TurnsOffCaseSensitivity(old, newOptions) &&
                    await TryRemountPreviousAsync(old, currentPassword))
                {
                    ShowError(Loc.Format("Msg.CaseSensitiveOffRemountFailed", oldMountPoint, ex.Message));
                    return;
                }

                // Keep the disk's profile (with its pre-edit options, which still match the image
                // on disk — the new drive letter may be the very reason the mount failed) so it is
                // not silently dropped from the settings the next time they are saved.
                RetainSavedProfiles([ToProfile(old)]);
                SaveSettings();
                ShowError(Loc.Format("Msg.MountFailed", ex.Message));
                StatusText = Loc.Get("Status.MountFailed");
            }
        }
        else
        {
            // Kept apart from the apply error: once the options are applied live they must be
            // refreshed and saved even if the password change then fails.
            string? passwordError = null;

            // Merged again when the apply runs: it can wait for a long save, and another change may
            // land meanwhile.
            var result = await ApplyOptionsAsync(
                vm.Disk,
                current => DiskOptionsMerge.MergeEdit(opened, edited, current),
                _ =>
                {
                    if (dialog.PasswordChanged)
                    {
                        passwordError = TrySetPassword(vm.Disk, dialog.Password);
                    }
                });

            if (!result.Applied)
            {
                _logger.LogWarning("Edit disk failed for {MountPoint}: {Error}", vm.MountPoint, result.Error);
                AppMessageBox.Show(
                    result.Error,
                    Loc.Get("Msg.EditDiskConfirmTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            // The environment-backed view of the options the edit was merged onto: what the
            // presets released and the effects synced below are compared with, so a change another
            // command made meanwhile is in both and is not mistaken for the user's.
            newOptions = result.Change.After;
            var effectiveBefore = DiskOptionsMerge.MergeEdit(opened, effectiveOptions, result.Change.Before);
            movedPresets = await ReleaseClaimedPresetsAsync(newOptions, effectiveBefore, vm);
            await SyncDiskEffectsAsync(vm.Disk, effectiveBefore, newOptions);
            vm.Refresh();
            SaveSettings();
            StatusText = Loc.Format("Status.MountedWithCapacity", vm.MountPoint, newOptions.VolumeLabel, newOptions.CapacityBytes / (1024 * 1024));
            if (movedPresets is not null)
            {
                StatusText = $"{StatusText} {movedPresets}";
            }
            if (passwordError != null)
            {
                ShowError(passwordError);
            }
            _logger.LogInformation("Edit disk applied live for {MountPoint}.", vm.MountPoint);
        }
    }

    private void ExecuteExit()
    {
        _logger.LogInformation("Exit requested from UI.");

        if (Disks.Count == 0)
        {
            ExitRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        var tempOnRamDisk = TempDirCompatChecker.IsTempOnAnyDisk(Disks);

        var body = Loc.Get("Msg.ExitConfirmBody");
        if (tempOnRamDisk)
        {
            body = body + "\n\n" + Loc.Get("Msg.ExitTempDirWillBeReset");
        }

        var dialog = new ConfirmDialog(
            Loc.Get("Msg.ExitConfirmTitle"),
            body)
        {
            Owner = Application.Current.MainWindow
        };

        if (dialog.ShowDialog() == true)
        {
            if (tempOnRamDisk)
            {
                RestoreUserTemp();
            }
            ExitRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task ExecuteFormatDiskAsync(DiskViewModel? vm)
    {
        if (vm == null)
        {
            return;
        }

        // A disk with an image is also wiped on disk: say so, since that part cannot be undone.
        // That can be two files when the image path was changed after the last save.
        var imagePaths = GetImagePathsToClean(vm);
        var confirmBody = vm.IsReadOnly || imagePaths.Count == 0
            ? Loc.Format("Msg.FormatDiskConfirmBody", vm.MountPoint, vm.VolumeLabel)
            : Loc.Format(
                "Msg.FormatDiskConfirmBodyWithImage", vm.MountPoint, vm.VolumeLabel, string.Join("\n", imagePaths));

        var confirm = new ConfirmDialog(Loc.Get("Msg.FormatDiskConfirmTitle"), confirmBody)
        {
            Owner = Application.Current.MainWindow
        };

        if (confirm.ShowDialog() != true || !IsStillMounted(vm))
        {
            return;
        }

        _logger.LogInformation("Format disk confirmed for {MountPoint}.", vm.MountPoint);

        // Format takes the disk's save lock, which a running auto-save can hold for a long time.
        var (result, error) = await FormatDiskAsync(vm, imagePaths);
        if (error is not null)
        {
            if (IsStillMounted(vm))
            {
                ShowWarning(error);
            }

            return;
        }

        // The disk can be unmounted by a CLI command or the tray while the format runs.
        if (!IsStillMounted(vm))
        {
            return;
        }

        if (!result.Formatted)
        {
            _logger.LogWarning("Format disk failed for {MountPoint}: disk is read-only.", vm.MountPoint);
            ShowWarning(Loc.Get("Msg.FormatDiskReadOnly"));
            return;
        }

        vm.Refresh();
        StatusText = Loc.Format("Status.FormatDisk", vm.MountPoint);
        _logger.LogInformation("Format disk completed for {MountPoint}.", vm.MountPoint);
        ShowInfo(Loc.Format("Msg.FormatDiskSuccess", vm.MountPoint));
    }

    private async Task ExecuteImportArchiveAsync()
    {
        if (RejectIfBusy())
        {
            return;
        }

        var openDialog = new OpenFileDialog
        {
            Title = Loc.Get("ImportArchiveDlg.Title"),
            Filter = Loc.Get("ArchiveDlg.Filter"),
            CheckFileExists = true,
        };

        if (openDialog.ShowDialog() != true)
        {
            return;
        }

        await ImportArchiveAsync(openDialog.FileName);
    }

    private async Task ExecuteImportDiskAsync()
    {
        if (RejectIfBusy())
        {
            return;
        }

        var openDialog = new OpenFileDialog
        {
            Title = Loc.Get("ImportDlg.Title"),
            Filter = Loc.Get("SaveDlg.Filter"),
            CheckFileExists = true,
        };

        if (openDialog.ShowDialog() != true)
        {
            return;
        }

        await ImportDiskAsync(openDialog.FileName);
    }

    /// <summary>
    /// Imports an archive file (<c>.zip</c> etc.) at <paramref name="archivePath"/> as a new
    /// read-only disk, prompting for mount options via <see cref="CreateDiskDialog"/>. Shared by
    /// <see cref="ExecuteImportArchiveAsync"/> (file picker) and drag-and-drop (see
    /// <see cref="ImportDroppedFileAsync"/>).
    /// </summary>
    private async Task ImportArchiveAsync(string archivePath)
    {
        var otherDisks = GetOtherDiskOptions(excluding: null);
        if (IsPathInUse(otherDisks, archivePath, d => d.SourceArchivePath))
        {
            ShowWarning(Loc.Get("Val.ArchivePathInUse"));
            return;
        }

        ulong totalBytes;
        string suggestedLabel;

        // Reading an archive's entry list can take seconds, so it runs off the UI thread, with the
        // overlay up so a second import cannot start meanwhile.
        if (!TryStartBusyOverlay(Loc.Get("Busy.ImportingArchive"), indeterminate: true))
        {
            return;
        }

        try
        {
            // Inner block so the overlay is down before a warning is shown.
            try
            {
                (totalBytes, suggestedLabel) = await PeekArchiveAsync(archivePath);
            }
            finally
            {
                BusyOverlay.Stop();
            }
        }
        catch (InvalidDataException)
        {
            ShowWarning(Loc.Get("Val.ImportInvalidArchive"));
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowWarning(Loc.Format("Msg.MountFailed", ex.Message));
            return;
        }

        var dialog = CreateDiskDialog.ForArchiveImport(archivePath, totalBytes, suggestedLabel, otherDisks);
        dialog.Owner = Application.Current.MainWindow;

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        _logger.LogInformation("Import archive requested: {ArchivePath} -> {MountPoint}.", archivePath, dialog.Result!.MountPoint);
        using var cts = new CancellationTokenSource();
        if (!TryStartBusyOverlay(Loc.Get("Busy.ImportingArchive"), indeterminate: totalBytes == 0, totalBytes: totalBytes > 0 ? totalBytes : null, cancellationSource: cts))
        {
            return;
        }

        var progress = CreateOverlayProgress();
        try
        {
            await MountAndAddAsync(dialog.Result!, progress: progress, cancellationToken: cts.Token);
        }
        finally
        {
            progress.Complete();
            BusyOverlay.Stop();
        }
    }

    /// <summary>
    /// Imports a <c>.mdr</c> disk image at <paramref name="imagePath"/>, prompting for mount
    /// options via <see cref="CreateDiskDialog"/>. Shared by <see cref="ExecuteImportDiskAsync"/>
    /// (file picker) and drag-and-drop (see <see cref="ImportDroppedFileAsync"/>).
    /// </summary>
    private async Task ImportDiskAsync(string imagePath)
    {
        var otherDisks = GetOtherDiskOptions(excluding: null);
        if (IsPathInUse(otherDisks, imagePath, d => d.PersistImagePath))
        {
            ShowWarning(Loc.Get("Val.ImagePathInUse"));
            return;
        }

        ulong capacityBytes;
        string volumeLabel;
        try
        {
            DiskImageSerializer.PeekHeader(imagePath, out capacityBytes, out volumeLabel, out _);
        }
        catch (InvalidDataException)
        {
            ShowWarning(Loc.Get("Val.ImportInvalidImage"));
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowWarning(Loc.Format("Msg.MountFailed", ex.Message));
            return;
        }

        var dialog = new CreateDiskDialog(imagePath, capacityBytes, volumeLabel, otherDisks)
        {
            Owner = Application.Current.MainWindow
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        _logger.LogInformation("Import disk image requested: {ImagePath} -> {MountPoint}.", imagePath, dialog.Result!.MountPoint);

        var fileSizeBytes = (ulong)new FileInfo(imagePath).Length;
        using var cts = new CancellationTokenSource();
        if (!TryStartBusyOverlay(Loc.Get("Busy.ImportingImage"), totalBytes: fileSizeBytes, cancellationSource: cts))
        {
            return;
        }

        var progress = CreateOverlayProgress();
        try
        {
            await MountAndAddAsync(dialog.Result!, progress: progress, cancellationToken: cts.Token);
        }
        finally
        {
            progress.Complete();
            BusyOverlay.Stop();
        }
    }

    /// <summary>
    /// Imports a file dropped onto the main window: <c>.mdr</c> goes through
    /// <see cref="ImportDiskAsync"/>, anything else through <see cref="ImportArchiveAsync"/> (the
    /// archive importer validates the format itself and reports <c>Val.ImportInvalidArchive</c>
    /// if it isn't one).
    /// </summary>
    /// <param name="path">Absolute path of the dropped file.</param>
    public Task ImportDroppedFileAsync(string path) =>
        Path.GetExtension(path).Equals(".mdr", StringComparison.OrdinalIgnoreCase)
            ? ImportDiskAsync(path)
            : ImportArchiveAsync(path);

    /// <summary>
    /// Gets the groups of redirected environment variables the user can restore now.
    /// </summary>
    /// <param name="groups">The groups, in menu order; empty when there is nothing to restore or they cannot be read.</param>
    /// <returns><c>false</c> when the groups could not be read, so the menu can say so instead of claiming there is nothing to restore.</returns>
    public bool TryGetEnvRestoreGroups(out IReadOnlyList<EnvRestoreGroup> groups)
    {
        // Both menus call this while they open; a failure here must leave them usable, not break them.
        try
        {
            groups = _envRestore.GetGroups();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            _logger.LogWarning(ex, "Listing the environment variables that can be restored failed.");
            groups = [];
            return false;
        }
    }

    /// <summary>
    /// Reports in the status bar and returns <c>true</c> when another operation (such as a mount that
    /// is still applying its variables) is running, because a restore then could be undone at once.
    /// </summary>
    /// <returns><c>true</c> if the caller must not restore now.</returns>
    public bool RejectEnvRestoreIfBusy() => RejectIfBusy();

    /// <summary>
    /// Restores a group of redirected environment variables without asking; the caller has
    /// confirmed already. The mounted disks that had the restored presets lose them, exactly as if
    /// the presets were unticked in the disk's menu, so the disk, its saved profile and the
    /// environment agree and the next mount does not redirect the variables again. Folders and files
    /// on the disk stay. A disk only loses what was really restored, so a partly failed restore
    /// leaves the rest alone. The busy overlay is held meanwhile so no mount or edit interleaves.
    /// Call it on the UI thread.
    /// </summary>
    /// <param name="group">The group to restore; <c>null</c> restores every group.</param>
    /// <returns>What was done and which disks changed, or <c>null</c> when nothing was attempted because another operation is running.</returns>
    public async Task<EnvRestoreReport?> RestoreEnvAsync(EnvRestoreGroup? group)
    {
        if (!TryStartBusyOverlay(Loc.Get("Status.RestoringEnv"), indeterminate: true))
        {
            return null;
        }

        try
        {
            // The coordinator plans before the restore, while the environment still shows which disks
            // own the variables, and updates the disks afterwards even if the restore throws.
            var run = await _diskRestore.RunAsync(
                Disks.Select(disk => new MountedDiskAdapter(this, disk)).ToList(),
                () => Task.Run(() => _envRestore.Restore(group)),
                outcome =>
                {
                    if (outcome.ReleasedFrom.Count > 0)
                    {
                        SaveSettings();
                    }

                    if (outcome.NotUpdated.Count > 0)
                    {
                        ShowStickyStatus(Loc.Format("Status.RestoreEnvDisksNotUpdated", string.Join(", ", outcome.NotUpdated)));
                    }
                });
            return new(run.Result, run.Outcome.ReleasedFrom);
        }
        finally
        {
            BusyOverlay.Stop();
        }
    }

    /// <summary>
    /// Lets <see cref="DiskRestoreCoordinator"/> work with a mounted disk's view model.
    /// </summary>
    /// <param name="owner">The view model whose disk list says whether the disk is still mounted.</param>
    /// <param name="vm">The disk.</param>
    private sealed class MountedDiskAdapter(MainViewModel owner, DiskViewModel vm) : IMountedDisk
    {
        /// <inheritdoc />
        public string MountPoint => vm.Disk.Options.MountPoint;

        /// <inheritdoc />
        public bool IsMounted => owner.Disks.Contains(vm);

        /// <inheritdoc />
        public bool IsRemounting => vm.IsRemounting;

        /// <inheritdoc />
        public DiskOptions Options => vm.Disk.Options;

        /// <inheritdoc />
        public Task<OptionsApplyResult> ApplyOptionsAsync(Func<DiskOptions, DiskOptions> edit) => MainViewModel.ApplyOptionsAsync(vm.Disk, edit);

        /// <inheritdoc />
        public void Refresh() => vm.Refresh();
    }

    /// <summary>
    /// Restores a group of redirected environment variables after the user confirms.
    /// </summary>
    /// <param name="group">The group to restore; <c>null</c> restores every group.</param>
    private async Task ExecuteRestoreEnvAsync(EnvRestoreGroup? group)
    {
        if (RejectIfBusy())
        {
            return;
        }

        var confirm = new ConfirmDialog(
            Loc.Get("Msg.RestoreEnvConfirmTitle"),
            EnvRestoreGroupText.GetConfirmBody(group))
        {
            Kind = ConfirmKind.Question,
            Owner = Application.Current.MainWindow
        };

        if (confirm.ShowDialog() != true)
        {
            return;
        }

        _logger.LogInformation("Restore environment variables confirmed (group {Group}).", group?.Id ?? "all");
        EnvRestoreReport? attempted;
        try
        {
            attempted = await RestoreEnvAsync(group);
        }
        catch (Exception ex)
        {
            // Reported here with a message specific to this command; OnCommandFailed is only the backstop.
            _logger.LogError(ex, "Restoring environment variables failed.");
            ShowError(Loc.Get("Msg.RestoreEnvFailed"));
            return;
        }

        if (attempted is not { } report)
        {
            return;
        }

        _logger.LogInformation("Restore environment variables finished: {Result}.", report.Result);
        var message = EnvRestoreGroupText.GetResultMessage(report);
        if (report.Result == EnvRestoreResult.Failed)
        {
            ShowError(message);
        }
        else
        {
            ShowInfo(message);
        }
    }

    private async Task ExecuteSaveImageAsync(DiskViewModel? vm)
    {
        if (vm == null || RejectIfBusy())
        {
            return;
        }

        if (vm.Disk.Options.PersistImagePath == null)
        {
            var dlg = new SaveFileDialog
            {
                Title = Loc.Get("SaveDlg.Title"),
                Filter = Loc.Get("SaveDlg.Filter"),
                DefaultExt = ".mdr",
                OverwritePrompt = true,
            };

            if (dlg.ShowDialog() != true || !IsStillMounted(vm))
            {
                return;
            }

            var pathError = CreateDiskOptionsBuilder.ValidateImagePath(dlg.FileName, vm.Disk.Options.MountPoint, GetOtherDiskOptions(excluding: vm));
            if (pathError != CreateDiskValidationError.None)
            {
                _logger.LogWarning("Save image path rejected for {MountPoint}: {ImagePath} ({Error}).", vm.MountPoint, dlg.FileName, pathError);
                ShowWarning(pathError switch
                {
                    CreateDiskValidationError.ImagePathIsSnapshot => Loc.Get("Val.ImagePathIsSnapshot"),
                    CreateDiskValidationError.ImagePathInUse => Loc.Get("Val.ImagePathInUse"),
                    CreateDiskValidationError.ImagePathOnRamDisk => Loc.Get("Val.ImagePathOnRamDisk"),
                    _ => Loc.Get("Val.BadImagePath"),
                });
                return;
            }

            // Takes the disk's save lock, which a running auto-save can hold for a long time.
            // Only the image path is changed, on top of whatever the options are when it runs.
            var result = await ApplyOptionsAsync(vm.Disk, current => current with { PersistImagePath = dlg.FileName });
            if (!IsStillMounted(vm))
            {
                return;
            }

            if (!result.Applied)
            {
                _logger.LogWarning("Save image path could not be applied for {MountPoint}: {Error}", vm.MountPoint, result.Error);
                ShowWarning(result.Error);
                return;
            }

            SaveSettings();
        }

        _logger.LogInformation("Save image requested for {MountPoint}.", vm.MountPoint);
        await SaveImageWithSnapshotAsync(vm);
    }

    /// <summary>
    /// Opens the settings dialog, or brings it forward if it is already open.
    /// </summary>
    private void ExecuteSettings()
    {
        // Settings and About share one gate and yield to the exit confirmation; while the disks are
        // being saved and torn down, settings cannot take effect any more.
        SettingsDialog? dialog = null;
        var result = AppDialogs.ShowModal(
            () => dialog = new SettingsDialog(_settingsStore.Load()), Application.Current.MainWindow, IsExiting);

        // Exit may have begun while the dialog was open; the settings store is being torn down.
        if (result == true && !IsExiting && dialog is not null)
        {
            // The dialog is modal but the dispatcher keeps running under it, so CLI commands, the
            // tray menu and update checks may have saved settings since `config` was read.
            if (_settingsStore.Update(latest => SettingsDialog.ApplyEdits(latest, dialog.Result!)))
            {
                _logger.LogInformation("Settings saved.");
            }
            else
            {
                _logger.LogWarning("Settings could not be saved.");
                ShowError(Loc.Get("Msg.SaveSettingsFailed"));
            }
        }
    }

    /// <summary>
    /// Gets the ids of the presets that are in effect on a disk: those that redirect variables when
    /// the user's environment really points them into the disk, and folder-only ones when the disk
    /// lists their folders.
    /// </summary>
    /// <param name="vm">The disk.</param>
    /// <returns>The preset ids.</returns>
    public IReadOnlyList<string> GetActivePresetIds(DiskViewModel vm)
    {
        // A read-only disk gets no presets applied, even when its options still list them.
        if (!vm.Disk.Options.AppliesPresets())
        {
            return [];
        }

        var effective = WithEnvironmentPresets(vm.Disk.Options);
        return PresetSelection.Detect(BuiltInPresets.All, effective.Folders ?? [], effective.EnvRedirects ?? []);
    }

    /// <summary>
    /// Turns a preset on or off for a mounted disk, from the disk's context menu. The change is
    /// applied at once and saved; a preset that redirects variables is taken from the disk that had
    /// it, and TEMP asks for the compatibility warning first.
    /// </summary>
    /// <param name="vm">The disk.</param>
    /// <param name="presetId">The id of the preset.</param>
    /// <param name="enabled"><c>true</c> to turn the preset on, <c>false</c> to turn it off.</param>
    /// <returns>A task completing when the change is applied.</returns>
    public async Task SetPresetAsync(DiskViewModel? vm, string presetId, bool enabled)
    {
        var preset = BuiltInPresets.All.FirstOrDefault(p => p.Id == presetId);
        if (vm is null || preset is null || RejectIfBusy() || !IsStillMounted(vm) || !vm.Disk.Options.AppliesPresets())
        {
            return;
        }

        try
        {
            var snapshot = vm.Disk.Options;
            var effective = WithEnvironmentPresets(snapshot);
            var active = PresetSelection.Detect(BuiltInPresets.All, effective.Folders ?? [], effective.EnvRedirects ?? []);
            if (active.Contains(presetId) == enabled)
            {
                return;
            }

            if (enabled &&
                preset.EnvRedirects.Any(r => TempVariables.Contains(r.Variable, StringComparer.OrdinalIgnoreCase)) &&
                !ConfirmTempDirWarning(Application.Current.MainWindow))
            {
                return;
            }

            // Presets the saved settings list but the environment does not back (another disk owns the
            // variables, or applying them failed) are not touched by changing a different item.
            var unbacked = PresetSelection
                .Detect(BuiltInPresets.All, vm.Disk.Options.Folders ?? [], vm.Disk.Options.EnvRedirects ?? [])
                .Where(id => id != presetId && !active.Contains(id))
                .ToList();
            var kept = BuiltInPresets.All.Where(p => unbacked.Contains(p.Id)).ToList();
            var before = PresetSelection.Apply(
                BuiltInPresets.All, BuiltInPresets.All.Where(p => active.Contains(p.Id)).Concat(kept).ToList(),
                effective.Folders ?? [], effective.EnvRedirects ?? []);
            effective = effective with
            {
                Folders = before.Folders.Count == 0 ? null : before.Folders,
                EnvRedirects = before.EnvRedirects.Count == 0 ? null : before.EnvRedirects,
            };

            var selected = BuiltInPresets.All
                .Where(p => p.Id == presetId ? enabled : active.Contains(p.Id))
                .Concat(kept)
                .ToList();
            var result = PresetSelection.Apply(BuiltInPresets.All, selected, effective.Folders ?? [], effective.EnvRedirects ?? []);
            if (result.Conflicts.Count > 0)
            {
                ShowError(Loc.Format("Msg.PresetConflict", string.Join(", ", result.Conflicts)));
                return;
            }

            _logger.LogInformation("Preset {PresetId} {Action} on {MountPoint}.", presetId, enabled ? "turned on" : "turned off", vm.MountPoint);

            // Merged entry by entry onto the options current when the apply runs, so a folder or
            // redirect another change added or took away meanwhile (a preset moved to another disk)
            // keeps that change.
            var target = WithEffects(snapshot, result.Folders, result.EnvRedirects);
            var applied = await ApplyOptionsAsync(vm.Disk, current => DiskOptionsMerge.MergeEdit(snapshot, target, current));
            if (!applied.Applied)
            {
                _logger.LogWarning("Changing preset {PresetId} on {MountPoint} failed: {Error}", presetId, vm.MountPoint, applied.Error);
                AppMessageBox.Show(applied.Error, Loc.Get("Msg.EditDiskConfirmTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // The environment-backed view of what the change was applied onto, so a change another
            // command made meanwhile is in both and is not mistaken for this one.
            var newOptions = applied.Change.After;
            var beforeApply = DiskOptionsMerge.MergeEdit(snapshot, effective, applied.Change.Before);

            // Only now that this disk has the change are the presets taken from the others.
            var moved = await ReleaseClaimedPresetsAsync(newOptions, beforeApply, vm);
            await SyncDiskEffectsAsync(vm.Disk, beforeApply, newOptions);
            vm.Refresh();
            SaveSettings();
            StatusText = Loc.Format(
                enabled ? "Status.PresetEnabled" : "Status.PresetDisabled", vm.MountPoint, Loc.Get($"Preset.{presetId}.Name"));
            if (moved is not null)
            {
                StatusText = $"{StatusText} {moved}";
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Changing preset {PresetId} on {MountPoint} failed.", presetId, vm.MountPoint);
            ShowError(ex.Message);
        }
    }

    private async Task ExecuteUnmountAsync(DiskViewModel? vm)
    {
        if (vm == null)
        {
            return;
        }

        var body = Loc.Format("Msg.UnmountConfirmBody", vm.MountPoint, vm.VolumeLabel);
        if (vm.IsCurrentTempDir)
        {
            body += "\n\n" + Loc.Get("Msg.TempDirWillBeReset");
        }

        var confirm = new ConfirmDialog(Loc.Get("Msg.UnmountConfirmTitle"), body)
        {
            Owner = Application.Current.MainWindow
        };

        if (vm.HasImagePath)
        {
            confirm.ShowOption(Loc.Get("Msg.DeleteImageOption"));
        }

        if (confirm.ShowDialog() != true || !IsStillMounted(vm))
        {
            return;
        }

        var deleteImage = confirm.IsOptionChecked;
        var persistImagePath = vm.PersistImagePath;
        var sourceArchivePath = vm.Disk.Options.SourceArchivePath;

        _logger.LogInformation("Unmount confirmed for {MountPoint} (deleteImage: {DeleteImage}).", vm.MountPoint, deleteImage);

        // Not when the image is to be deleted anyway.
        var discardChanges = false;
        if (!deleteImage && await SaveBeforeUnmountAsync(vm, showOverlay: true) is { } error)
        {
            // The user may still give up the unsaved changes, e.g. when the image drive is gone.
            var discard = new ConfirmDialog(
                Loc.Get("Msg.UnmountSaveFailedTitle"),
                Loc.Format("Msg.UnmountSaveFailedBody", vm.MountPoint, error.Message))
            {
                Owner = Application.Current.MainWindow
            };

            if (discard.ShowDialog() != true || !IsStillMounted(vm))
            {
                return;
            }

            discardChanges = true;
        }

        await RestoreTempBeforeUnmountAsync(vm);

        var mountPoint = vm.Disk.Options.MountPoint;
        Exception? saveError;
        try
        {
            saveError = await UnmountDiskAsync(vm, discardChanges);
        }
        catch
        {
            // The unmount failed or raced with another one: the settings must still list whichever
            // disks are mounted, and the failure being reported must not be replaced by a failed save.
            TrySaveSettings();
            throw;
        }

        // Before the image is deleted: a failure there must neither skip the save nor hide a failed
        // final save of the disk.
        SaveSettings();
        ShowUnmountResult(mountPoint, saveError);
        await DeleteDiskImageIfRequestedAsync(deleteImage, persistImagePath, sourceArchivePath);
        _logger.LogInformation("Unmount completed for {MountPoint}.", mountPoint);
    }

    /// <summary>
    /// Opens the space-usage analysis of <paramref name="vm"/>.
    /// </summary>
    /// <param name="vm">The disk to analyse; nothing happens for <c>null</c>.</param>
    private void ExecuteAnalyzeSpace(DiskViewModel? vm)
    {
        if (vm == null)
        {
            return;
        }

        var dialog = new SpaceUsageDialog(
            vm,
            SpaceUsageAnalyzer.ClampListSize(_settingsStore.Load().SpaceUsageListSize),
            size => _settingsStore.Update(latest => latest with { SpaceUsageListSize = size }))
        {
            Owner = Application.Current.MainWindow
        };
        dialog.ShowDialog();
    }

    private void ExecuteViewDiskContents(DiskViewModel? vm)
    {
        if (vm == null)
        {
            return;
        }

        var dialog = new DiskContentDialog(vm)
        {
            Owner = Application.Current.MainWindow
        };
        dialog.ShowDialog();
    }
}
