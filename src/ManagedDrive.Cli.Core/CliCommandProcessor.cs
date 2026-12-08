using System.CommandLine;

namespace ManagedDrive.Cli.Core;

/// <summary>
/// Parses and dispatches ManagedDrive's CLI subcommands (<c>mount</c>, <c>unmount</c>,
/// <c>list</c>, <c>snapshot</c>, <c>exit</c>) using <c>System.CommandLine</c>. Returns a structured
/// <see cref="CliOutcome"/> rather than rendered text — terminal rendering is the caller's
/// concern (see <c>ManagedDrive.Cli</c>'s renderer).
/// </summary>
public static class CliCommandProcessor
{
    /// <summary>
    /// The highest Zstd compression level. Cli.Core cannot see <c>ZstdLevels.Max</c>, so a test
    /// keeps the two equal.
    /// </summary>
    internal const int MaxZstdLevel = 22;

    /// <summary>
    /// The highest compression level of the zip/7z export scale. Cli.Core cannot see
    /// <c>ZstdLevels.ArchiveMax</c>, so a test keeps the two equal.
    /// </summary>
    internal const int MaxArchiveLevel = 9;

    /// <summary>
    /// The shortest password the app accepts when encrypting something. Cli.Core cannot see
    /// <c>CreateDiskOptionsBuilder.MinPasswordLength</c>, so a test keeps the two equal.
    /// </summary>
    internal const int MinNewPasswordLength = 8;

    /// <summary>
    /// The longest password the app accepts when encrypting something; kept equal to
    /// <c>CreateDiskOptionsBuilder.MaxPasswordLength</c> by a test.
    /// </summary>
    internal const int MaxNewPasswordLength = 64;

    /// <summary>
    /// The phrase added to the help of every option that supplies a password to encrypt with, as
    /// opposed to one that unlocks an existing image (whose password may predate the limit).
    /// </summary>
    private static readonly string NewPasswordLengthNote = $"({MinNewPasswordLength} to {MaxNewPasswordLength} characters)";

    /// <summary>
    /// Determines whether <paramref name="args"/> is exactly the <c>exit</c> command.
    /// </summary>
    /// <param name="args">The command-line arguments.</param>
    /// <returns><c>true</c> when the only argument is <c>exit</c>.</returns>
    public static bool IsExitCommand(string[] args) =>
        args is [var only] && string.Equals(only, "exit", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Determines whether <paramref name="args"/> is the <c>watch</c> command (optionally with
    /// <c>--json</c>, before or after it). Unlike every other command it is not answered with one
    /// response but with a stream of them, so the pipe server and client handle it themselves
    /// instead of passing it to <see cref="ExecuteAsync"/>. <c>watch --help</c> and other argument
    /// errors are not matched and go to <see cref="ExecuteAsync"/> like any command.
    /// </summary>
    /// <param name="args">The command-line arguments.</param>
    /// <param name="json">Whether events are to be printed as JSON lines.</param>
    /// <returns><c>true</c> for <c>watch</c> and <c>watch --json</c>.</returns>
    public static bool IsWatchCommand(string[] args, out bool json)
    {
        json = false;
        var seenWatch = false;

        foreach (var arg in args)
        {
            if (!seenWatch && string.Equals(arg, "watch", StringComparison.OrdinalIgnoreCase))
            {
                seenWatch = true;
            }
            else if (string.Equals(arg, "--json", StringComparison.OrdinalIgnoreCase))
            {
                json = true;
            }
            else
            {
                json = false;
                return false;
            }
        }

        json &= seenWatch;
        return seenWatch;
    }

    /// <summary>
    /// Parses <paramref name="args"/> and executes the matching subcommand against
    /// <paramref name="diskController"/>.
    /// </summary>
    /// <param name="args">The command-line arguments, without the executable name.</param>
    /// <param name="diskController">The disk operations the commands act on.</param>
    /// <param name="workingDirectory">
    /// The working directory of the process the command was typed into. Relative host-file paths
    /// (image, archive, export output, <c>--password-file</c>) are resolved against it, since the
    /// command runs inside the app process, whose own working directory is unrelated. When
    /// <see langword="null"/>, paths are passed through unchanged.
    /// </param>
    public static async Task<CliOutcome> ExecuteAsync(string[] args, ICliDiskController diskController, string? workingDirectory = null)
    {
        var buffer = new StringWriter();
        CliOutcome? outcome = null;

        var jsonOption = new Option<bool>("--json")
        {
            Description = "Print the result as JSON instead of text, for scripting. Argument errors and --help are still plain text.",
            Recursive = true,
        };

        var mountImageArgument = new Argument<string>("image-path")
        {
            Description = "Path to an existing .mdr disk image.",
        };
        var mountDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter to mount at (e.g. R:), or the path of an existing empty directory.",
        };
        var mountReadOnlyOption = new Option<bool?>("--read-only")
        {
            Description = "Mount as read-only. If omitted, keeps the saved profile's value (or the default: writable).",
        };
        var mountAutoMountOption = new Option<bool?>("--auto-mount")
        {
            Description = "Re-mount this disk automatically on next app startup. If omitted, keeps the saved profile's value (or the default: off).",
        };
        var mountCaseSensitiveOption = new Option<bool?>("--case-sensitive")
        {
            Description = "Treat names that differ only by case as different files, as WSL and git expect. If omitted, keeps the saved profile's value (or the default: off). Fails if the image holds names that collide once case is ignored.",
        };
        var mountAutoSaveMinutesOption = new Option<uint?>("--auto-save-minutes")
        {
            Description = "Auto-save interval in minutes. If omitted, keeps the saved profile's value (or the default: disabled).",
        };
        var mountCompressionOption = new Option<int?>("--compression")
        {
            Description = "Image compression as a Zstd level: 0 = no compression, 1 (fastest) to 22 (smallest). If omitted, keeps the saved profile's value (or the default: 1).",
        };
        var mountMaxSnapshotCountOption = new Option<uint?>("--max-snapshot-count")
        {
            Description = "Maximum number of retained snapshots. If omitted, keeps the saved profile's value (or the default: unlimited).",
        };
        var mountMaxSnapshotSizeMbOption = new Option<uint?>("--max-snapshot-size-mb")
        {
            Description = "Maximum total size, in MB, of retained snapshots. If omitted, keeps the saved profile's value (or the default: unlimited).",
        };
        var mountHighUsageWarnPercentOption = new Option<double?>("--high-usage-warn-percent")
        {
            Description = "Usage percentage (greater than 0, at most 100) at which a high-usage warning is raised. If omitted, keeps the saved profile's value (or the default: 90).",
        };
        var mountPasswordOption = new Option<string?>("--password")
        {
            Description = "Password to unlock the image, if it is encrypted. Prefer --password-file to avoid the password appearing in shell history or the process list.",
        };
        var mountPasswordFileOption = new Option<string?>("--password-file")
        {
            Description = "Path to a file whose first line is the password to unlock the image, if it is encrypted. Mutually exclusive with --password.",
        };

        var mountCommand = new Command("mount", "Mounts an existing .mdr disk image at a drive letter.");
        mountCommand.Arguments.Add(mountImageArgument);
        mountCommand.Arguments.Add(mountDriveArgument);
        mountCommand.Options.Add(mountReadOnlyOption);
        mountCommand.Options.Add(mountAutoMountOption);
        mountCommand.Options.Add(mountCaseSensitiveOption);
        mountCommand.Options.Add(mountAutoSaveMinutesOption);
        mountCommand.Options.Add(mountCompressionOption);
        mountCommand.Options.Add(mountMaxSnapshotCountOption);
        mountCommand.Options.Add(mountMaxSnapshotSizeMbOption);
        mountCommand.Options.Add(mountHighUsageWarnPercentOption);
        mountCommand.Options.Add(mountPasswordOption);
        mountCommand.Options.Add(mountPasswordFileOption);
        mountCommand.SetAction(async (parseResult, _) =>
        {
            var maxSnapshotSizeMb = parseResult.GetValue(mountMaxSnapshotSizeMbOption);
            var compressionLevel = parseResult.GetValue(mountCompressionOption);
            var highUsageWarnPercent = parseResult.GetValue(mountHighUsageWarnPercentOption);
            var password = parseResult.GetValue(mountPasswordOption);
            var passwordFile = parseResult.GetValue(mountPasswordFileOption);

            if (compressionLevel is < 0 or > MaxZstdLevel)
            {
                outcome = new(false, $"--compression must be between 0 and {MaxZstdLevel}.", null, 1);
                return 1;
            }

            // 0 would warn on an empty disk; NaN fails both comparisons.
            if (highUsageWarnPercent is { } percent && percent is not (> 0 and <= 100))
            {
                outcome = new(false, "--high-usage-warn-percent must be greater than 0 and at most 100.", null, 1);
                return 1;
            }

            if (password is not null && passwordFile is not null)
            {
                outcome = new(false, "--password and --password-file cannot both be specified.", null, 1);
                return 1;
            }

            if (passwordFile is not null && !TryReadPasswordFile(ResolvePath(passwordFile, workingDirectory), out password, out var readError))
            {
                outcome = new(false, readError!, null, 1);
                return 1;
            }

            var overrides = new CliMountOverrides
            {
                ReadOnly = parseResult.GetValue(mountReadOnlyOption),
                AutoMount = parseResult.GetValue(mountAutoMountOption),
                CaseSensitive = parseResult.GetValue(mountCaseSensitiveOption),
                AutoSaveIntervalMinutes = parseResult.GetValue(mountAutoSaveMinutesOption),
                CompressionLevel = compressionLevel,
                MaxSnapshotCount = parseResult.GetValue(mountMaxSnapshotCountOption),
                MaxSnapshotSizeBytes = maxSnapshotSizeMb * 1024UL * 1024UL,
                HighUsageWarnPercent = highUsageWarnPercent,
                Password = password,
            };

            var exitCode = await MountAsync(
                ResolvePath(parseResult.GetValue(mountImageArgument)!, workingDirectory),
                ResolveMountPoint(parseResult.GetValue(mountDriveArgument)!, workingDirectory),
                overrides,
                diskController,
                o => outcome = o);
            return exitCode;
        });

        var mountArchiveArgument = new Argument<string>("archive-path")
        {
            Description = "Path to an archive file (zip, 7z, rar, tar, ...) to mount as a read-only disk.",
        };
        var mountArchiveDriveArgument = new Argument<string?>("drive-letter")
        {
            Description = "Drive letter to mount at (e.g. R:), or the path of an existing empty directory. If omitted, the first free letter from Z: down to D: is picked automatically.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var mountArchiveAutoMountOption = new Option<bool?>("--auto-mount")
        {
            Description = "Re-mount this disk automatically on next app startup. If omitted, keeps the saved profile's value (or the default: off).",
        };

        var mountArchiveCommand = new Command("mount-archive", "Mounts the contents of an archive file as a new read-only disk.");
        mountArchiveCommand.Arguments.Add(mountArchiveArgument);
        mountArchiveCommand.Arguments.Add(mountArchiveDriveArgument);
        mountArchiveCommand.Options.Add(mountArchiveAutoMountOption);
        mountArchiveCommand.SetAction(async (parseResult, _) =>
        {
            var overrides = new CliMountOverrides
            {
                AutoMount = parseResult.GetValue(mountArchiveAutoMountOption),
            };

            var exitCode = await MountArchiveAsync(
                ResolvePath(parseResult.GetValue(mountArchiveArgument)!, workingDirectory),
                parseResult.GetValue(mountArchiveDriveArgument) is { } archiveMountPoint
                    ? ResolveMountPoint(archiveMountPoint, workingDirectory)
                    : null,
                overrides,
                diskController,
                o => outcome = o);
            return exitCode;
        });

        var unmountDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter of a currently mounted disk, e.g. R:",
        };
        var unmountDeleteImageOption = new Option<bool>("--delete-image")
        {
            Description = "Also delete the disk's backing image file (and any snapshots) after unmounting.",
        };
        var unmountCommand = new Command("unmount", "Unmounts a mounted disk by drive letter.");
        unmountCommand.Arguments.Add(unmountDriveArgument);
        unmountCommand.Options.Add(unmountDeleteImageOption);
        unmountCommand.SetAction(async (parseResult, _) =>
            await UnmountAsync(
                parseResult.GetValue(unmountDriveArgument)!,
                parseResult.GetValue(unmountDeleteImageOption),
                diskController,
                o => outcome = o));

        var formatDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter of a currently mounted disk, e.g. R:",
        };
        var formatYesOption = new Option<bool>("--yes", "-y")
        {
            Description = "Confirm the destructive format operation.",
        };
        var formatCommand = new Command("format", "Formats a mounted disk, permanently deleting all files on it.");
        formatCommand.Arguments.Add(formatDriveArgument);
        formatCommand.Options.Add(formatYesOption);
        formatCommand.SetAction(async (parseResult, _) =>
            await FormatAsync(
                parseResult.GetValue(formatDriveArgument)!,
                parseResult.GetValue(formatYesOption),
                diskController,
                o => outcome = o));

        var saveDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter of a currently mounted disk, e.g. R:",
        };
        var saveCommand = new Command("save", "Saves a mounted disk's contents to its backing .mdr image immediately.");
        saveCommand.Arguments.Add(saveDriveArgument);
        saveCommand.SetAction(async (parseResult, _) =>
            await SaveAsync(parseResult.GetValue(saveDriveArgument)!, diskController, o => outcome = o));

        var setPasswordDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter of a currently mounted disk, e.g. R:",
        };
        var setPasswordOption = new Option<string?>("--password")
        {
            Description = $"The new password {NewPasswordLengthNote}. Prefer --password-file to avoid it appearing in shell history or the process list.",
        };
        var setPasswordFileOption = new Option<string?>("--password-file")
        {
            Description = $"Path to a file whose first line is the new password {NewPasswordLengthNote}. Mutually exclusive with --password.",
        };
        var setPasswordRemoveOption = new Option<bool>("--remove")
        {
            Description = "Remove password protection instead of setting a new password.",
        };
        var setPasswordCommand = new Command("set-password", "Sets or removes the encryption password of a mounted disk. Takes effect on the next save.");
        setPasswordCommand.Arguments.Add(setPasswordDriveArgument);
        setPasswordCommand.Options.Add(setPasswordOption);
        setPasswordCommand.Options.Add(setPasswordFileOption);
        setPasswordCommand.Options.Add(setPasswordRemoveOption);
        setPasswordCommand.SetAction(async (parseResult, _) =>
        {
            var password = parseResult.GetValue(setPasswordOption);
            var passwordFile = parseResult.GetValue(setPasswordFileOption);
            var remove = parseResult.GetValue(setPasswordRemoveOption);

            var specifiedCount = (password is not null ? 1 : 0) + (passwordFile is not null ? 1 : 0) + (remove ? 1 : 0);
            if (specifiedCount != 1)
            {
                outcome = new(false, "Specify exactly one of --password, --password-file, or --remove.", null, 1);
                return 1;
            }

            if (passwordFile is not null && !TryReadPasswordFile(ResolvePath(passwordFile, workingDirectory), out password, out var readError))
            {
                outcome = new(false, readError!, null, 1);
                return 1;
            }

            var exitCode = await SetPasswordAsync(
                parseResult.GetValue(setPasswordDriveArgument)!,
                remove ? null : password,
                diskController,
                o => outcome = o);
            return exitCode;
        });

        var createDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter to mount the new disk at (e.g. R:), or the path of an existing empty directory.",
        };
        var createCapacityMbOption = new Option<uint?>("--capacity-mb")
        {
            Description = "The disk's capacity in MB. Required unless --preset supplies it; an explicit value overrides the presets.",
        };
        var createPresetOption = new Option<string[]>("--preset")
        {
            Description = "A preset to build the disk from (see 'preset list'). Repeat to combine several, e.g. --preset node --preset nuget.",
            AllowMultipleArgumentsPerToken = false,
        };
        var createLabelOption = new Option<string?>("--label")
        {
            Description = "The volume label. Defaults to \"RAM Disk\" if omitted.",
        };
        var createImageOption = new Option<string?>("--image")
        {
            Description = "Path to persist the disk to (created on first save). Omit for a memory-only disk discarded on unmount.",
        };
        var createPasswordOption = new Option<string?>("--password")
        {
            Description = $"Password to encrypt --image with {NewPasswordLengthNote}. Requires --image. Prefer --password-file to avoid it appearing in shell history or the process list.",
        };
        var createPasswordFileOption = new Option<string?>("--password-file")
        {
            Description = $"Path to a file whose first line is the password to encrypt --image with {NewPasswordLengthNote}. Mutually exclusive with --password.",
        };

        var createCaseSensitiveOption = new Option<bool>("--case-sensitive")
        {
            Description = "Treat names that differ only by case as different files, as WSL and git expect. Fixed once the disk is created; changing it later remounts the disk.",
        };

        var createCommand = new Command("create", "Creates a brand-new, empty RAM disk.");
        createCommand.Arguments.Add(createDriveArgument);
        createCommand.Options.Add(createCaseSensitiveOption);
        createCommand.Options.Add(createCapacityMbOption);
        createCommand.Options.Add(createPresetOption);
        createCommand.Options.Add(createLabelOption);
        createCommand.Options.Add(createImageOption);
        createCommand.Options.Add(createPasswordOption);
        createCommand.Options.Add(createPasswordFileOption);
        createCommand.SetAction(async (parseResult, _) =>
        {
            var password = parseResult.GetValue(createPasswordOption);
            var passwordFile = parseResult.GetValue(createPasswordFileOption);

            if (password is not null && passwordFile is not null)
            {
                outcome = new(false, "--password and --password-file cannot both be specified.", null, 1);
                return 1;
            }

            if (passwordFile is not null && !TryReadPasswordFile(ResolvePath(passwordFile, workingDirectory), out password, out var readError))
            {
                outcome = new(false, readError!, null, 1);
                return 1;
            }

            var imagePath = parseResult.GetValue(createImageOption) is { } rawImagePath
                ? ResolvePath(rawImagePath, workingDirectory)
                : null;
            if (password is not null && imagePath is null)
            {
                outcome = new(false, "--password/--password-file requires --image.", null, 1);
                return 1;
            }

            var capacityMb = parseResult.GetValue(createCapacityMbOption);
            var presets = parseResult.GetValue(createPresetOption) ?? [];
            if (capacityMb is null && presets.Length == 0)
            {
                outcome = new(false, "Specify --capacity-mb or at least one --preset.", null, 1);
                return 1;
            }

            var exitCode = await CreateAsync(
                ResolveMountPoint(parseResult.GetValue(createDriveArgument)!, workingDirectory),
                capacityMb is { } mb ? mb * 1024UL * 1024UL : null,
                presets,
                parseResult.GetValue(createLabelOption),
                imagePath,
                password,
                parseResult.GetValue(createCaseSensitiveOption),
                diskController,
                o => outcome = o);
            return exitCode;
        });

        var lsDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter of a currently mounted disk, e.g. R:",
        };
        var lsPathArgument = new Argument<string?>("path")
        {
            Description = "Directory to list, e.g. \\Folder. Omit to list the root.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var lsCommand = new Command("ls", "Lists the immediate children of a directory on a mounted disk.");
        lsCommand.Arguments.Add(lsDriveArgument);
        lsCommand.Arguments.Add(lsPathArgument);
        lsCommand.SetAction(async (parseResult, _) =>
            await LsAsync(
                parseResult.GetValue(lsDriveArgument)!,
                parseResult.GetValue(lsPathArgument),
                diskController,
                o => outcome = o));

        var infoDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter of a currently mounted disk, e.g. R:",
        };
        var infoCommand = new Command("info", "Shows the configuration and current state of a mounted disk.");
        infoCommand.Arguments.Add(infoDriveArgument);
        infoCommand.SetAction(async (parseResult, _) =>
            await InfoAsync(parseResult.GetValue(infoDriveArgument)!, diskController, o => outcome = o));

        var usageDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter of a currently mounted disk, e.g. R:",
        };
        var usageTopOption = new Option<int?>("--top")
        {
            Description = $"How many entries each list shows, 1-{UsageMaxTop}. Default: {UsageDefaultTop}.",
        };
        var usageByOption = new Option<string?>("--by")
        {
            Description = "Show only one list: dir (directories), file (files) or ext (extensions). Default: all three. Ignored with --json, which always has everything.",
        };
        var usageCommand = new Command("usage", "Shows what uses the memory of a mounted disk: the biggest directories, files and extensions.");
        usageCommand.Arguments.Add(usageDriveArgument);
        usageCommand.Options.Add(usageTopOption);
        usageCommand.Options.Add(usageByOption);
        usageCommand.SetAction(async (parseResult, _) =>
            await UsageAsync(
                parseResult.GetValue(usageDriveArgument)!,
                parseResult.GetValue(usageTopOption),
                parseResult.GetValue(usageByOption),
                diskController,
                o => outcome = o));

        var presetListCommand = new Command("list", "Lists the presets 'create --preset' accepts.");
        presetListCommand.SetAction(async (_, _) => await PresetListAsync(diskController, o => outcome = o));
        var presetCommand = new Command("preset", "Disk presets: ready-made capacity, folders and environment variables for caches.");
        presetCommand.Subcommands.Add(presetListCommand);

        var snapshotCreateDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter of a currently mounted disk, e.g. R:",
        };
        var snapshotCreateCommand = new Command("create", "Writes a timestamped snapshot of a mounted disk right now.");
        snapshotCreateCommand.Arguments.Add(snapshotCreateDriveArgument);
        snapshotCreateCommand.SetAction(async (parseResult, _) =>
            await SnapshotCreateAsync(parseResult.GetValue(snapshotCreateDriveArgument)!, diskController, o => outcome = o));

        var snapshotListDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter of a currently mounted disk, e.g. R:",
        };
        var snapshotListCommand = new Command("list", "Lists available snapshots of a mounted disk, newest first.");
        snapshotListCommand.Arguments.Add(snapshotListDriveArgument);
        snapshotListCommand.SetAction(async (parseResult, _) =>
            await SnapshotListAsync(parseResult.GetValue(snapshotListDriveArgument)!, diskController, o => outcome = o));

        var snapshotRestoreDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter of a currently mounted disk, e.g. R:",
        };
        var snapshotRestoreIndexArgument = new Argument<int>("index")
        {
            Description = "1-based snapshot index from 'snapshot list' (1 = newest).",
        };
        var snapshotRestoreCommand = new Command("restore", "Restores a mounted disk's contents from a snapshot, replacing its current contents.");
        snapshotRestoreCommand.Arguments.Add(snapshotRestoreDriveArgument);
        snapshotRestoreCommand.Arguments.Add(snapshotRestoreIndexArgument);
        snapshotRestoreCommand.SetAction(async (parseResult, _) =>
            await SnapshotRestoreAsync(
                parseResult.GetValue(snapshotRestoreDriveArgument)!,
                parseResult.GetValue(snapshotRestoreIndexArgument),
                diskController,
                o => outcome = o));

        var snapshotDeleteDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter of a currently mounted disk, e.g. R:",
        };
        var snapshotDeleteIndexArgument = new Argument<int>("index")
        {
            Description = "1-based snapshot index from 'snapshot list' (1 = newest).",
        };
        var snapshotDeleteCommand = new Command("delete", "Deletes a single snapshot of a mounted disk.");
        snapshotDeleteCommand.Arguments.Add(snapshotDeleteDriveArgument);
        snapshotDeleteCommand.Arguments.Add(snapshotDeleteIndexArgument);
        snapshotDeleteCommand.SetAction(async (parseResult, _) =>
            await SnapshotDeleteAsync(
                parseResult.GetValue(snapshotDeleteDriveArgument)!,
                parseResult.GetValue(snapshotDeleteIndexArgument),
                diskController,
                o => outcome = o));

        var snapshotDiffDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter of a currently mounted disk, e.g. R:",
        };
        var snapshotDiffIndexArgument = new Argument<int>("index")
        {
            Description = "1-based snapshot index from 'snapshot list' (1 = newest).",
        };
        var snapshotDiffCommand = new Command("diff", "Compares a snapshot against a mounted disk's current contents.");
        snapshotDiffCommand.Arguments.Add(snapshotDiffDriveArgument);
        snapshotDiffCommand.Arguments.Add(snapshotDiffIndexArgument);
        snapshotDiffCommand.SetAction(async (parseResult, _) =>
            await SnapshotDiffAsync(
                parseResult.GetValue(snapshotDiffDriveArgument)!,
                parseResult.GetValue(snapshotDiffIndexArgument),
                diskController,
                o => outcome = o));

        var snapshotExtractDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter of a currently mounted disk, e.g. R:",
        };
        var snapshotExtractIndexArgument = new Argument<int>("index")
        {
            Description = "1-based snapshot index from 'snapshot list' (1 = newest).",
        };
        var snapshotExtractPathArgument = new Argument<string>("snapshot-path")
        {
            Description = "File or directory inside the snapshot, e.g. \\Folder\\a.txt. Use \\ for the whole disk.",
        };
        var snapshotExtractOutputArgument = new Argument<string>("output-path")
        {
            Description = "Host path to write to. A file goes to this path (or into it, if it is a directory); a directory's contents go into it.",
        };
        var snapshotExtractForceOption = new Option<bool>("--force", "-f")
        {
            Description = "Overwrite existing files in the output.",
        };
        var snapshotExtractCommand = new Command("extract", "Copies a file or directory out of a snapshot to the host, leaving the disk untouched.");
        snapshotExtractCommand.Arguments.Add(snapshotExtractDriveArgument);
        snapshotExtractCommand.Arguments.Add(snapshotExtractIndexArgument);
        snapshotExtractCommand.Arguments.Add(snapshotExtractPathArgument);
        snapshotExtractCommand.Arguments.Add(snapshotExtractOutputArgument);
        snapshotExtractCommand.Options.Add(snapshotExtractForceOption);
        snapshotExtractCommand.SetAction(async (parseResult, _) =>
            await SnapshotExtractAsync(
                parseResult.GetValue(snapshotExtractDriveArgument)!,
                parseResult.GetValue(snapshotExtractIndexArgument),
                parseResult.GetValue(snapshotExtractPathArgument)!,
                ResolvePath(parseResult.GetValue(snapshotExtractOutputArgument)!, workingDirectory),
                parseResult.GetValue(snapshotExtractForceOption),
                diskController,
                o => outcome = o));

        var snapshotCommand = new Command("snapshot", "Manages timestamped snapshots of a mounted disk's backing image.");
        snapshotCommand.Subcommands.Add(snapshotCreateCommand);
        snapshotCommand.Subcommands.Add(snapshotListCommand);
        snapshotCommand.Subcommands.Add(snapshotRestoreCommand);
        snapshotCommand.Subcommands.Add(snapshotDeleteCommand);
        snapshotCommand.Subcommands.Add(snapshotDiffCommand);
        snapshotCommand.Subcommands.Add(snapshotExtractCommand);

        var editDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter of a currently mounted disk, e.g. R:",
        };
        var editCapacityMbOption = new Option<uint?>("--capacity-mb")
        {
            Description = "The disk's new capacity in MB. If omitted, keeps the current value.",
        };
        var editLabelOption = new Option<string?>("--label")
        {
            Description = "The new volume label. If omitted, keeps the current value.",
        };
        var editAutoSaveMinutesOption = new Option<uint?>("--auto-save-minutes")
        {
            Description = "The new auto-save interval in minutes. If omitted, keeps the current value. Mutually exclusive with --disable-auto-save.",
        };
        var editDisableAutoSaveOption = new Option<bool>("--disable-auto-save")
        {
            Description = "Disables auto-save entirely. Mutually exclusive with --auto-save-minutes.",
        };
        var editCommand = new Command("edit", "Applies non-destructive option changes (capacity, label, auto-save interval) to a mounted disk.");
        editCommand.Arguments.Add(editDriveArgument);
        editCommand.Options.Add(editCapacityMbOption);
        editCommand.Options.Add(editLabelOption);
        editCommand.Options.Add(editAutoSaveMinutesOption);
        editCommand.Options.Add(editDisableAutoSaveOption);
        editCommand.SetAction(async (parseResult, _) =>
        {
            var capacityMb = parseResult.GetValue(editCapacityMbOption);
            var label = parseResult.GetValue(editLabelOption);
            var autoSaveMinutes = parseResult.GetValue(editAutoSaveMinutesOption);
            var disableAutoSave = parseResult.GetValue(editDisableAutoSaveOption);

            if (autoSaveMinutes is not null && disableAutoSave)
            {
                outcome = new(false, "--auto-save-minutes and --disable-auto-save cannot both be specified.", null, 1);
                return 1;
            }

            if (capacityMb is null && label is null && autoSaveMinutes is null && !disableAutoSave)
            {
                outcome = new(false, "Specify at least one of --capacity-mb, --label, --auto-save-minutes, or --disable-auto-save.", null, 1);
                return 1;
            }

            var exitCode = await EditAsync(
                parseResult.GetValue(editDriveArgument)!,
                capacityMb * 1024UL * 1024UL,
                label,
                autoSaveMinutes,
                disableAutoSave,
                diskController,
                o => outcome = o);
            return exitCode;
        });

        var cloneSourceDriveArgument = new Argument<string>("source-drive-letter")
        {
            Description = "Drive letter of the mounted disk to copy content from, e.g. R:",
        };
        var cloneTargetDriveArgument = new Argument<string>("target-drive-letter")
        {
            Description = "Drive letter of the mounted, writable disk to overwrite, e.g. S:",
        };
        var cloneCommand = new Command("clone", "Replaces a mounted disk's contents with a copy of another mounted disk's current contents.");
        cloneCommand.Arguments.Add(cloneSourceDriveArgument);
        cloneCommand.Arguments.Add(cloneTargetDriveArgument);
        cloneCommand.SetAction(async (parseResult, _) =>
            await CloneAsync(
                parseResult.GetValue(cloneSourceDriveArgument)!,
                parseResult.GetValue(cloneTargetDriveArgument)!,
                diskController,
                o => outcome = o));

        var exportDriveArgument = new Argument<string>("drive-letter")
        {
            Description = "Drive letter of a currently mounted disk, e.g. R:",
        };
        var exportOutputArgument = new Argument<string>("output-path")
        {
            Description = "Path to write the exported .mdr image or archive to.",
        };
        var exportFormatOption = new Option<ArchiveExportFormat?>("--format")
        {
            Description = "Export as an archive instead of a .mdr image: Zip or SevenZip.",
        };
        var exportCompressionOption = new Option<int>("--compression")
        {
            DefaultValueFactory = _ => 1,
            Description = $"Compression level: 0 = none, 1 (fastest) to {MaxZstdLevel} (smallest) for .mdr (Zstd), 1 to {MaxArchiveLevel} for --format archives.",
        };
        var exportPasswordOption = new Option<string?>("--password")
        {
            Description = $"Encrypt the exported .mdr image with this password {NewPasswordLengthNote}. Not valid together with --format.",
        };
        var exportPasswordFileOption = new Option<string?>("--password-file")
        {
            Description = $"Path to a file whose first line is the password to encrypt the exported .mdr image with {NewPasswordLengthNote}. Mutually exclusive with --password.",
        };

        var exportForceOption = new Option<bool>("--force", "-f")
        {
            Description = "Overwrite the output file if it already exists.",
        };
        var exportCommand = new Command("export", "Exports a mounted disk to a standalone .mdr image or archive file.");
        exportCommand.Arguments.Add(exportDriveArgument);
        exportCommand.Arguments.Add(exportOutputArgument);
        exportCommand.Options.Add(exportFormatOption);
        exportCommand.Options.Add(exportCompressionOption);
        exportCommand.Options.Add(exportPasswordOption);
        exportCommand.Options.Add(exportPasswordFileOption);
        exportCommand.Options.Add(exportForceOption);
        exportCommand.SetAction(async (parseResult, _) =>
        {
            var format = parseResult.GetValue(exportFormatOption);
            var password = parseResult.GetValue(exportPasswordOption);
            var passwordFile = parseResult.GetValue(exportPasswordFileOption);
            var exportCompression = parseResult.GetValue(exportCompressionOption);
            var maxExportLevel = format is null ? MaxZstdLevel : MaxArchiveLevel;

            if (exportCompression < 0 || exportCompression > maxExportLevel)
            {
                outcome = new(false, $"--compression must be between 0 and {maxExportLevel} for this export.", null, 1);
                return 1;
            }

            if (password is not null && passwordFile is not null)
            {
                outcome = new(false, "--password and --password-file cannot both be specified.", null, 1);
                return 1;
            }

            if ((password is not null || passwordFile is not null) && format is not null)
            {
                outcome = new(false, "--password/--password-file cannot be used together with --format.", null, 1);
                return 1;
            }

            if (passwordFile is not null && !TryReadPasswordFile(ResolvePath(passwordFile, workingDirectory), out password, out var readError))
            {
                outcome = new(false, readError!, null, 1);
                return 1;
            }

            var exitCode = await ExportAsync(
                parseResult.GetValue(exportDriveArgument)!,
                ResolvePath(parseResult.GetValue(exportOutputArgument)!, workingDirectory),
                format,
                exportCompression,
                password,
                parseResult.GetValue(exportForceOption),
                diskController,
                o => outcome = o);
            return exitCode;
        });

        var listCommand = new Command("list", "Lists currently mounted disks.");
        listCommand.SetAction((parseResult, _) =>
        {
            var disks = diskController.ListDisks();
            outcome = new(true, string.Empty, disks, 0, Json: parseResult.GetValue(jsonOption));
            return Task.FromResult(0);
        });

        // Registered so --help lists it. The pipe server and client run `watch` themselves (see
        // IsWatchCommand); it only gets here when ExecuteAsync is called without that path.
        var watchCommand = new Command(
            "watch",
            "Prints disk events (mounted, unmounted, save-completed, save-failed, high-usage) as they happen, until interrupted with Ctrl+C. With --json, one JSON object per line.");
        watchCommand.SetAction((_, _) =>
        {
            outcome = new(false, "watch streams events and can only be run through the mdrive command-line client.", null, 1);
            return Task.FromResult(1);
        });

        var exitCommand = new Command("exit", "Exits the running ManagedDrive application.");
        exitCommand.SetAction(async (_, _) =>
        {
            await diskController.RequestExitAsync();
            outcome = new(true, "ManagedDrive is exiting.", null, 0);
            return 0;
        });

        var rootCommand = new RootCommand("ManagedDrive CLI — quick mount/unmount for RAM disks.");
        rootCommand.Options.Add(jsonOption);
        rootCommand.Subcommands.Add(mountCommand);
        rootCommand.Subcommands.Add(mountArchiveCommand);
        rootCommand.Subcommands.Add(createCommand);
        rootCommand.Subcommands.Add(cloneCommand);
        rootCommand.Subcommands.Add(editCommand);
        rootCommand.Subcommands.Add(unmountCommand);
        rootCommand.Subcommands.Add(formatCommand);
        rootCommand.Subcommands.Add(saveCommand);
        rootCommand.Subcommands.Add(setPasswordCommand);
        rootCommand.Subcommands.Add(exportCommand);
        rootCommand.Subcommands.Add(listCommand);
        rootCommand.Subcommands.Add(lsCommand);
        rootCommand.Subcommands.Add(infoCommand);
        rootCommand.Subcommands.Add(usageCommand);
        rootCommand.Subcommands.Add(presetCommand);
        rootCommand.Subcommands.Add(snapshotCommand);
        rootCommand.Subcommands.Add(watchCommand);
        rootCommand.Subcommands.Add(exitCommand);

        var invocationConfiguration = new InvocationConfiguration
        {
            Output = buffer,
            Error = buffer,
        };

        var parseResult = rootCommand.Parse(args);
        var exitCode = await parseResult.InvokeAsync(invocationConfiguration);

        if (outcome != null)
        {
            return parseResult.GetValue(jsonOption) ? CliJson.ToJsonOutcome(outcome) : outcome;
        }

        // No handler ran to completion (parse error, --help, unknown subcommand, etc.) — fall
        // back to whatever System.CommandLine wrote to the buffer.
        return new(exitCode == 0, buffer.ToString(), null, exitCode);
    }

    private static async Task<int> CreateAsync(
        string driveLetter, ulong? capacityBytes, IReadOnlyList<string> presets, string? volumeLabel, string? imagePath, string? password,
        bool caseSensitive, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        // Without presets or --case-sensitive this is the plain create, so controllers that know
        // nothing of either are called exactly as before.
        var (success, message) = caseSensitive
            ? await diskController.CreateCaseSensitiveAsync(driveLetter, capacityBytes, volumeLabel, imagePath, password, presets)
            : presets.Count == 0
                ? await diskController.CreateAsync(driveLetter, capacityBytes!.Value, volumeLabel, imagePath, password)
                : await diskController.CreateWithPresetsAsync(driveLetter, capacityBytes, volumeLabel, imagePath, password, presets);
        setOutcome(new(success, message, null, success ? 0 : 1));
        return success ? 0 : 1;
    }

    /// <summary>
    /// Handles <c>preset list</c>.
    /// </summary>
    /// <param name="diskController">The controller that knows the presets.</param>
    /// <param name="setOutcome">Receives the result.</param>
    /// <returns>The exit code.</returns>
    private static async Task<int> PresetListAsync(ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        var presets = await diskController.GetPresetsAsync();
        var lines = presets.Count == 0
            ? ["No presets available."]
            : presets.Select(preset =>
                $"{preset.Id}  {preset.Name}  {ByteFormatter.Format(preset.CapacityBytes)}"
                + (preset.Variables.Count == 0 ? string.Empty : $"  {string.Join(' ', preset.Variables)}")).ToList();
        setOutcome(new(true, string.Join(Environment.NewLine, lines), null, 0, Data: presets));
        return 0;
    }

    private static async Task<int> CloneAsync(string sourceDriveLetter, string targetDriveLetter, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        sourceDriveLetter = NormalizeDriveLetter(sourceDriveLetter);
        targetDriveLetter = NormalizeDriveLetter(targetDriveLetter);

        var (success, message) = await diskController.CloneAsync(sourceDriveLetter, targetDriveLetter);
        setOutcome(new(success, message, null, success ? 0 : 1));
        return success ? 0 : 1;
    }

    private static async Task<int> EditAsync(
        string driveLetter, ulong? capacityBytes, string? volumeLabel, uint? autoSaveIntervalMinutes, bool disableAutoSave,
        ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        var (success, message) = await diskController.EditAsync(driveLetter, capacityBytes, volumeLabel, autoSaveIntervalMinutes, disableAutoSave);
        setOutcome(new(
            success,
            string.IsNullOrEmpty(message) ? $"No disk is currently mounted at {driveLetter}." : message,
            null,
            success ? 0 : 1));
        return success ? 0 : 1;
    }

    private static async Task<int> SnapshotDiffAsync(string driveLetter, int index, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        var (success, message, diff) = await diskController.DiffSnapshotAsync(driveLetter, index);
        if (!success)
        {
            setOutcome(new(
                false,
                string.IsNullOrEmpty(message) ? $"No disk is currently mounted at {driveLetter}." : message,
                null,
                1));
            return 1;
        }

        setOutcome(new(true, FormatSnapshotDiff(diff!), null, 0, Data: diff));
        return 0;
    }

    /// <summary>
    /// Renders a <see cref="CliSnapshotDiff"/> into plain text lines for <c>snapshot diff</c>
    /// output: <c>+</c>-prefixed added paths, <c>-</c>-prefixed removed paths, and
    /// <c>~</c>-prefixed modified files, plus an unchanged-file summary line.
    /// </summary>
    private static string FormatSnapshotDiff(CliSnapshotDiff diff)
    {
        var lines = new List<string>();
        lines.AddRange(diff.AddedDirectories.Select(p => $"+ {p}\\"));
        lines.AddRange(diff.AddedFiles.Select(p => $"+ {p}"));
        lines.AddRange(diff.RemovedDirectories.Select(p => $"- {p}\\"));
        lines.AddRange(diff.RemovedFiles.Select(p => $"- {p}"));
        lines.AddRange(diff.ModifiedFiles.Select(p => $"~ {p}"));

        if (lines.Count == 0)
        {
            lines.Add("No differences.");
        }

        lines.Add($"{diff.UnchangedFileCount} unchanged file(s).");
        return string.Join('\n', lines);
    }

    private static async Task<int> SnapshotCreateAsync(string driveLetter, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        var (success, message) = await diskController.CreateSnapshotAsync(driveLetter);
        setOutcome(new(
            success,
            string.IsNullOrEmpty(message) ? $"No disk is currently mounted at {driveLetter}." : message,
            null,
            success ? 0 : 1));
        return success ? 0 : 1;
    }

    private static async Task<int> LsAsync(string driveLetter, string? path, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        var (success, message, entries) = await diskController.ListFilesAsync(driveLetter, path);
        if (!success)
        {
            setOutcome(new(
                false,
                string.IsNullOrEmpty(message) ? $"No disk is currently mounted at {driveLetter}." : message,
                null,
                1));
            return 1;
        }

        var lines = entries!.Select(e => e.IsDirectory ? $"{e.Name}/" : $"{e.Name}\t{e.SizeBytes}");
        setOutcome(new(true, string.Join('\n', lines), null, 0, Data: entries));
        return 0;
    }

    private static async Task<int> InfoAsync(string driveLetter, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        var (success, message, details) = await diskController.GetDiskInfoAsync(driveLetter);
        if (!success)
        {
            setOutcome(new(
                false,
                string.IsNullOrEmpty(message) ? $"No disk is currently mounted at {driveLetter}." : message,
                null,
                1));
            return 1;
        }

        setOutcome(new(true, FormatDiskDetails(details!), null, 0, Data: details));
        return 0;
    }

    /// <summary>
    /// Renders a <see cref="CliDiskDetails"/> into the aligned <c>label: value</c> lines of the
    /// <c>info</c> command's text output.
    /// </summary>
    /// <param name="details">The disk's configuration and state.</param>
    /// <returns>The lines, joined with newlines.</returns>
    private static string FormatDiskDetails(CliDiskDetails details)
    {
        var usedPercent = details.TotalBytes > 0 ? (double)details.UsedBytes / details.TotalBytes * 100.0 : 0.0;
        var snapshotLimits = new List<string>();
        if (details.MaxSnapshotCount is { } maxCount)
        {
            snapshotLimits.Add($"at most {maxCount}");
        }

        if (details.MaxSnapshotSizeBytes is { } maxSize)
        {
            snapshotLimits.Add($"at most {ByteFormatter.Format(maxSize)}");
        }

        var snapshots = snapshotLimits.Count == 0
            ? "not enabled"
            : $"{details.SnapshotCount?.ToString() ?? "0"} kept ({string.Join(", ", snapshotLimits)})";

        var lines = new (string Label, string Value)[]
        {
            ("Mount point", details.MountPoint),
            ("Label", details.VolumeLabel),
            ("Used", $"{ByteFormatter.Format(details.UsedBytes)} of {ByteFormatter.Format(details.TotalBytes)} ({usedPercent:0.#}%)"),
            ("Read-only", details.ReadOnly ? "yes" : "no"),
            ("Case-sensitive", details.CaseSensitive ? "yes" : "no"),
            ("Image", details.ImagePath ?? "(memory only)"),
            ("Source archive", details.SourceArchivePath ?? "(none)"),
            ("Encrypted", details.PasswordProtected ? "yes" : "no"),
            ("Auto-save", details.AutoSaveIntervalMinutes is > 0 and var minutes ? $"every {minutes} min" : "off"),
            ("Compression", details.CompressionLevel == "0" ? "0 (off)" : details.CompressionLevel),
            ("Snapshots", snapshots),
            ("Last save", details.LastSaveTime is { } saved ? saved.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "(not saved yet)"),
        };

        var width = lines.Max(l => l.Label.Length) + 2;
        return string.Join('\n', lines.Select(l => $"{(l.Label + ":").PadRight(width)}{l.Value}"));
    }

    /// <summary>
    /// How many entries each <c>usage</c> list shows when <c>--top</c> is not given.
    /// </summary>
    private const int UsageDefaultTop = 10;

    /// <summary>
    /// The largest <c>--top</c> the <c>usage</c> command accepts.
    /// </summary>
    private const int UsageMaxTop = 1000;

    /// <summary>
    /// Handles <c>usage</c>: validates the options, asks the controller for the analysis and renders it.
    /// </summary>
    /// <param name="driveLetter">The disk to analyse.</param>
    /// <param name="top">The <c>--top</c> value, or <c>null</c> for the default.</param>
    /// <param name="by">The <c>--by</c> value, or <c>null</c> for all lists.</param>
    /// <param name="diskController">The controller providing the analysis.</param>
    /// <param name="setOutcome">Receives the result.</param>
    /// <returns>The process exit code.</returns>
    private static async Task<int> UsageAsync(
        string driveLetter, int? top, string? by, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        var count = top ?? UsageDefaultTop;
        if (count is < 1 or > UsageMaxTop)
        {
            setOutcome(new(false, $"--top must be between 1 and {UsageMaxTop}.", null, 1));
            return 1;
        }

        var list = by?.ToLowerInvariant();
        if (list is not (null or "dir" or "file" or "ext"))
        {
            setOutcome(new(false, "--by must be dir, file or ext.", null, 1));
            return 1;
        }

        var (success, message, usage) = await diskController.GetSpaceUsageAsync(driveLetter, count);
        if (!success)
        {
            setOutcome(new(
                false,
                string.IsNullOrEmpty(message) ? $"No disk is currently mounted at {driveLetter}." : message,
                null,
                1));
            return 1;
        }

        setOutcome(new(true, FormatSpaceUsage(usage!, list), null, 0, Data: usage));
        return 0;
    }

    /// <summary>
    /// Renders a <see cref="CliSpaceUsage"/> as the text of the <c>usage</c> command: a summary line
    /// followed by the requested lists.
    /// </summary>
    /// <param name="usage">The analysis.</param>
    /// <param name="list">
    /// <c>dir</c>, <c>file</c> or <c>ext</c> to print only that list; <c>null</c> prints all three.
    /// </param>
    /// <returns>The lines, joined with newlines.</returns>
    private static string FormatSpaceUsage(CliSpaceUsage usage, string? list)
    {
        var lines = new List<string>
        {
            $"{usage.MountPoint}  {ByteFormatter.Format(usage.UsedBytes)} of {ByteFormatter.Format(usage.CapacityBytes)} used, "
                + $"{usage.FileCount} files, {usage.DirectoryCount} directories, {usage.LinkCount} links, {usage.StreamCount} streams "
                + $"(logical size {ByteFormatter.Format(usage.LogicalBytes)})",
        };

        if (list is null or "dir")
        {
            AppendEntries(lines, "Directories", usage.TopDirectories, usage.UsedBytes);
        }

        if (list is null or "file")
        {
            AppendEntries(lines, "Files", usage.TopFiles, usage.UsedBytes);
        }

        if (list is null or "ext")
        {
            lines.Add(string.Empty);
            lines.Add("Extensions (size, share of used, files):");
            lines.AddRange(usage.TopExtensions.Select(e =>
                $"  {ByteFormatter.Format(e.AllocatedBytes),10}  {Share(e.AllocatedBytes, usage.UsedBytes),6}  {e.FileCount,7}  {e.Extension}"));
        }

        return string.Join('\n', lines);
    }

    /// <summary>
    /// Adds one titled list of directories or files to the <c>usage</c> text.
    /// </summary>
    /// <param name="lines">The text so far.</param>
    /// <param name="title">The list's heading.</param>
    /// <param name="entries">The entries, largest first.</param>
    /// <param name="usedBytes">The disk's used bytes, the base of the shares.</param>
    private static void AppendEntries(List<string> lines, string title, IReadOnlyList<CliSpaceEntry> entries, ulong usedBytes)
    {
        lines.Add(string.Empty);
        lines.Add($"{title} (size, share of used, files):");
        lines.AddRange(entries.Select(e =>
            $"  {ByteFormatter.Format(e.AllocatedBytes),10}  {Share(e.AllocatedBytes, usedBytes),6}  {e.FileCount,7}  {e.Path}"));
    }

    /// <summary>
    /// Formats <paramref name="part"/> as a percentage of <paramref name="whole"/>.
    /// </summary>
    /// <param name="part">The part, in bytes.</param>
    /// <param name="whole">The whole, in bytes.</param>
    /// <returns>For example <c>12.3%</c>; <c>0%</c> when the whole is zero.</returns>
    private static string Share(ulong part, ulong whole) =>
        whole == 0 ? "0%" : $"{(double)part / whole * 100.0:0.#}%";

    private static async Task<int> ExportAsync(
        string driveLetter, string outputPath, ArchiveExportFormat? archiveFormat, int compressionLevel,
        string? password, bool overwrite, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        // A script re-run with the same arguments would otherwise silently replace an earlier
        // export (or any unrelated file that happens to have that name).
        if (!overwrite && File.Exists(outputPath))
        {
            setOutcome(new(false, $"'{outputPath}' already exists. Re-run with --force to overwrite it.", null, 1));
            return 1;
        }

        var (success, message) = await diskController.ExportAsync(driveLetter, outputPath, archiveFormat, compressionLevel, password);
        setOutcome(new(
            success,
            string.IsNullOrEmpty(message) ? $"No disk is currently mounted at {driveLetter}." : message,
            null,
            success ? 0 : 1));
        return success ? 0 : 1;
    }

    private static async Task<int> FormatAsync(string driveLetter, bool confirmed, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        if (!confirmed)
        {
            setOutcome(new(false, $"Formatting {driveLetter} will permanently delete all files. Re-run with --yes to confirm.", null, 1));
            return 1;
        }

        var (success, message) = await diskController.FormatAsync(driveLetter);
        if (success)
        {
            setOutcome(new(true, message, null, 0));
            return 0;
        }

        setOutcome(new(
            false,
            string.IsNullOrEmpty(message) ? $"No disk is currently mounted at {driveLetter}." : message,
            null,
            1));
        return 1;
    }

    private static async Task<int> MountArchiveAsync(string archivePath, string? driveLetter, CliMountOverrides overrides, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = driveLetter == null ? null : NormalizeDriveLetter(driveLetter);

        if (!File.Exists(archivePath))
        {
            setOutcome(new(false, $"Archive file not found: {archivePath}", null, 1));
            return 1;
        }

        var (success, message) = await diskController.MountArchiveAsync(archivePath, driveLetter, overrides);
        setOutcome(new(success, message, null, success ? 0 : 1));
        return success ? 0 : 1;
    }

    private static async Task<int> MountAsync(string imagePath, string driveLetter, CliMountOverrides overrides, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        if (!File.Exists(imagePath))
        {
            setOutcome(new(false, $"Image file not found: {imagePath}", null, 1));
            return 1;
        }

        var (success, message) = await diskController.MountImageAsync(imagePath, driveLetter, overrides);
        setOutcome(new(success, message, null, success ? 0 : 1));
        return success ? 0 : 1;
    }

    /// <summary>
    /// Resolves a host-file path typed on the command line against the invoking process's
    /// <paramref name="workingDirectory"/>. Blank and fully qualified paths, and every path when
    /// <paramref name="workingDirectory"/> is missing or not fully qualified itself, are returned
    /// unchanged, as are paths <see cref="Path.GetFullPath(string, string)"/> rejects, so the
    /// command reports those through its normal invalid-path handling.
    /// </summary>
    /// <param name="path">The path as typed.</param>
    /// <param name="workingDirectory">The invoking process's working directory, if known.</param>
    /// <returns>The absolute path, or <paramref name="path"/> unchanged.</returns>
    internal static string ResolvePath(string path, string? workingDirectory)
    {
        // A blank path would otherwise resolve to the working directory itself.
        if (string.IsNullOrWhiteSpace(path) ||
            workingDirectory is null || !Path.IsPathFullyQualified(workingDirectory) || Path.IsPathFullyQualified(path))
        {
            return path;
        }

        try
        {
            return Path.GetFullPath(path, workingDirectory);
        }
        catch (ArgumentException)
        {
            return path;
        }
    }

    /// <summary>
    /// Resolves a mount-point argument that is either a drive letter (<c>R</c>, <c>R:</c>), which
    /// is returned unchanged, or a directory path, which is resolved against the invoking
    /// process's working directory like any other path argument (the app validates it from its
    /// own working directory otherwise).
    /// </summary>
    /// <param name="mountPoint">The mount point as typed.</param>
    /// <param name="workingDirectory">The invoking process's working directory, if known.</param>
    /// <returns>The drive letter unchanged, or the absolute directory path.</returns>
    internal static string ResolveMountPoint(string mountPoint, string? workingDirectory)
    {
        var trimmed = mountPoint.Trim();
        var isDriveLetter = trimmed.Length == 1 && char.IsLetter(trimmed[0]) ||
            trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':';

        return isDriveLetter ? mountPoint : ResolvePath(mountPoint, workingDirectory);
    }

    /// <summary>
    /// Reads the first line of <paramref name="passwordFile"/> as a password, for the
    /// <c>--password-file</c> option shared by <c>mount</c>, <c>export</c>, and <c>set-password</c>.
    /// </summary>
    /// <param name="passwordFile">Path to the file whose first line is the password.</param>
    /// <param name="password">The read password on success; <see langword="null"/> on failure.</param>
    /// <param name="error">A human-readable message on failure; <see langword="null"/> on success.</param>
    /// <returns><see langword="true"/> on success.</returns>
    private static bool TryReadPasswordFile(string passwordFile, out string? password, out string? error)
    {
        try
        {
            password = File.ReadLines(passwordFile).FirstOrDefault() ?? string.Empty;
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            password = null;
            error = $"Could not read --password-file: {ex.Message}";
            return false;
        }
    }

    private static string NormalizeDriveLetter(string input)
    {
        input = input.Trim();
        if (input.Length == 1 && char.IsLetter(input[0]))
        {
            return $"{char.ToUpperInvariant(input[0])}:";
        }

        if (input.Length >= 2 && char.IsLetter(input[0]) && input[1] == ':')
        {
            return char.ToUpperInvariant(input[0]) + input[1..];
        }

        return input;
    }

    private static async Task<int> SaveAsync(string driveLetter, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        var (success, message) = await diskController.SaveAsync(driveLetter);
        if (success)
        {
            setOutcome(new(true, message, null, 0));
            return 0;
        }

        setOutcome(new(
            false,
            string.IsNullOrEmpty(message) ? $"No disk is currently mounted at {driveLetter}." : message,
            null,
            1));
        return 1;
    }

    private static async Task<int> SetPasswordAsync(string driveLetter, string? newPassword, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        var (success, message) = await diskController.SetPasswordAsync(driveLetter, newPassword);
        setOutcome(new(
            success,
            string.IsNullOrEmpty(message) ? $"No disk is currently mounted at {driveLetter}." : message,
            null,
            success ? 0 : 1));
        return success ? 0 : 1;
    }

    private static async Task<int> SnapshotExtractAsync(
        string driveLetter, int index, string snapshotPath, string outputPath, bool overwrite,
        ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        var (success, message) = await diskController.ExtractSnapshotAsync(driveLetter, index, snapshotPath, outputPath, overwrite);
        setOutcome(new(
            success,
            string.IsNullOrEmpty(message) ? $"No disk is currently mounted at {driveLetter}." : message,
            null,
            success ? 0 : 1));
        return success ? 0 : 1;
    }

    private static async Task<int> SnapshotDeleteAsync(string driveLetter, int index, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        var (success, message) = await diskController.DeleteSnapshotAsync(driveLetter, index);
        setOutcome(new(
            success,
            string.IsNullOrEmpty(message) ? $"No disk is currently mounted at {driveLetter}." : message,
            null,
            success ? 0 : 1));
        return success ? 0 : 1;
    }

    private static async Task<int> SnapshotListAsync(string driveLetter, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        var (success, message, snapshots) = await diskController.ListSnapshotsAsync(driveLetter);
        if (!success)
        {
            setOutcome(new(
                false,
                string.IsNullOrEmpty(message) ? $"No disk is currently mounted at {driveLetter}." : message,
                null,
                1));
            return 1;
        }

        setOutcome(new(true, message, null, 0, snapshots, Data: snapshots));
        return 0;
    }

    private static async Task<int> SnapshotRestoreAsync(string driveLetter, int index, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        var (success, message) = await diskController.RestoreSnapshotAsync(driveLetter, index);
        setOutcome(new(
            success,
            string.IsNullOrEmpty(message) ? $"No disk is currently mounted at {driveLetter}." : message,
            null,
            success ? 0 : 1));
        return success ? 0 : 1;
    }

    private static async Task<int> UnmountAsync(string driveLetter, bool deleteImage, ICliDiskController diskController, Action<CliOutcome> setOutcome)
    {
        driveLetter = NormalizeDriveLetter(driveLetter);

        var (unmounted, saveError) = await diskController.UnmountAsync(driveLetter, deleteImage);
        if (unmounted)
        {
            // The disk is gone, but its contents were not persisted: scripts must not see success.
            if (saveError is not null)
            {
                setOutcome(new(false, $"Unmounted {driveLetter}, but saving its image failed: {saveError}", null, 1));
                return 1;
            }

            setOutcome(new(
                true,
                deleteImage ? $"Unmounted {driveLetter} and deleted its image file." : $"Unmounted {driveLetter}.",
                null,
                0));
            return 0;
        }

        setOutcome(new(
            false,
            saveError is null
                ? $"No disk is currently mounted at {driveLetter}."
                : $"{driveLetter} is still mounted because saving its image failed: {saveError}",
            null,
            1));
        return 1;
    }
}

/// <summary>
/// Structured result of a completed CLI command: success/failure, a human-readable message,
/// an optional disk list (populated only by <c>list</c>), and the process exit code. Rendering
/// this into terminal output (colors, tables) is the caller's responsibility.
/// </summary>
/// <param name="Success">Whether the command succeeded.</param>
/// <param name="Message">
/// The text to print; when <paramref name="Json"/> is set and <paramref name="Disks"/> is not, it
/// is already the JSON document and is printed verbatim.
/// </param>
/// <param name="Disks">The mounted disks, populated only by <c>list</c>.</param>
/// <param name="ExitCode">The process exit code.</param>
/// <param name="Snapshots">The snapshot history, populated only by <c>snapshot list</c> in text mode.</param>
/// <param name="Json">Whether the result is to be printed as JSON.</param>
/// <param name="Data">
/// What a data-returning command prints under <c>--json</c> (an <c>ls</c> listing, a snapshot
/// diff, ...). Consumed by <see cref="CliJson"/> inside <see cref="CliCommandProcessor.ExecuteAsync"/>
/// and never sent over the pipe.
/// </param>
public sealed record CliOutcome(
    bool Success,
    string Message,
    IReadOnlyList<CliDiskInfo>? Disks,
    int ExitCode,
    IReadOnlyList<CliSnapshotInfo>? Snapshots = null,
    bool Json = false,
    object? Data = null);
