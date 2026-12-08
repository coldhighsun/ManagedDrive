using Fsp;
using System.Buffers.Binary;
using System.Security.AccessControl;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace ManagedDrive.Core.FileSystem;

/// <summary>
/// WinFsp user-mode file system backed entirely by in-memory data structures.
/// Inherits <see cref="FileSystemBase"/> and implements all required callbacks to present a
/// fully functional RAM disk volume to the Windows I/O stack.
/// </summary>
public sealed class MemoryFileSystem : FileSystemBase
{
    /// <summary>
    /// NTSTATUS STATUS_FILE_DELETED, which <see cref="FileSystemBase"/> does not define.
    /// </summary>
    internal const int StatusFileDeleted = unchecked((int)0xC0000123);

    private const uint InvalidFileAttributes = FileNode.InvalidFileAttributes;

    /// <summary>
    /// Low-memory write guard: refuses an operation that would leave less than
    /// <see cref="MemoryHeadroomBudget.ReserveBytes"/> of physical memory available system-wide,
    /// independent of the volume's capacity (a disk can have capacity headroom while the machine
    /// is nearly out of RAM). It is charged inside <see cref="FileContent.TryWriteFrom"/> and
    /// <see cref="FileContent.TryResize"/> with the backing arrays an operation really allocates,
    /// not its growth in allocation size: that growth is sparse, so charging it would both deny
    /// preallocations that cost nothing and let later writes into the preallocated range go
    /// unguarded.
    /// </summary>
    private readonly MemoryHeadroomBudget _memoryBudget;
    private readonly bool _readOnly;

    /// <summary>
    /// Minimum time between two <see cref="WriteRejected"/> events of the same reason.
    /// </summary>
    internal static readonly TimeSpan WriteRejectedMinInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Marks a <see cref="_lastWriteRejectedTicks"/> slot as never raised.
    /// </summary>
    private const long NeverRaised = -1;

    /// <summary>
    /// <see cref="Environment.TickCount64"/> of the last <see cref="WriteRejected"/> event for each
    /// <see cref="WriteRejectionReason"/>, or <see cref="NeverRaised"/>.
    /// </summary>
    private readonly long[] _lastWriteRejectedTicks = [NeverRaised, NeverRaised];

    /// <summary>
    /// Monotonically increasing counter bumped by every mutation (see <see cref="MarkMetadataDirty()"/> and <see cref="MarkContentChanged()"/>).
    /// Compared against <see cref="_savedVersion"/> to determine <see cref="IsDirty"/>.
    /// </summary>
    private long _mutationVersion;

    /// <summary>
    /// The <see cref="_mutationVersion"/> value as of the last successful save
    /// (<see cref="ClearDirtySince"/>).
    /// </summary>
    private long _savedVersion;

    private string? _lastContentReadPath;
    private string? _lastContentWritePath;
    private long _lastContentWriteTicks;
    private ulong _maxCapacity;

    /// <summary>
    /// Cached delegate returning the current capacity ceiling, handed to the capacity-checked
    /// <see cref="FileNodeMap"/> operations so they read it under their own lock.
    /// </summary>
    private Func<ulong>? _maxCapacityProvider;
    private long _totalBytesRead;
    private long _totalBytesWritten;
    private string _volumeLabel;

    /// <summary>
    /// The directories the app is creating itself while a scope from <see cref="BeginAppFolders"/>
    /// is open.
    /// </summary>
    private readonly AppFolderRegistry _appFolders;

    /// <summary>
    /// Initializes a new, empty in-memory file system.
    /// </summary>
    /// <param name="maxCapacity">Maximum capacity of the volume in bytes.</param>
    /// <param name="volumeLabel">NTFS volume label shown in Explorer.</param>
    /// <param name="readOnly">When <c>true</c>, all mutating operations return <c>STATUS_MEDIA_WRITE_PROTECTED</c>.</param>
    /// <param name="availableMemoryProvider">
    /// Overrides the source of "currently available physical memory" used by the low-memory
    /// write guard, for test injection; such a file system gets its own private budget. Defaults to
    /// <see cref="SystemMemoryInfo.GetAvailablePhysicalBytes"/> via the process-wide
    /// <see cref="MemoryHeadroomBudget.Shared"/>.
    /// </param>
    /// <param name="caseSensitive">
    /// When <c>true</c>, names that differ only by case are different entries.
    /// </param>
    public MemoryFileSystem(ulong maxCapacity, string volumeLabel, bool readOnly = false, Func<ulong>? availableMemoryProvider = null, bool caseSensitive = false)
    {
        _readOnly = readOnly;
        _maxCapacity = maxCapacity;
        _volumeLabel = volumeLabel;
        _memoryBudget = availableMemoryProvider == null ? MemoryHeadroomBudget.Shared : new(availableMemoryProvider);
        NodeMap = new(caseSensitive);
        _appFolders = new(caseSensitive);
    }

    /// <summary>
    /// Initializes an in-memory file system pre-populated from an existing node map
    /// (e.g., when restoring from a persisted image).
    /// </summary>
    /// <param name="maxCapacity">Maximum capacity of the volume in bytes.</param>
    /// <param name="volumeLabel">NTFS volume label shown in Explorer.</param>
    /// <param name="existingNodeMap">Pre-populated node map to use as backing store.</param>
    /// <param name="readOnly">When <c>true</c>, all mutating operations return <c>STATUS_MEDIA_WRITE_PROTECTED</c>.</param>
    /// <param name="availableMemoryProvider">
    /// Overrides the source of "currently available physical memory" used by the low-memory
    /// write guard, for test injection; such a file system gets its own private budget. Defaults to
    /// <see cref="SystemMemoryInfo.GetAvailablePhysicalBytes"/> via the process-wide
    /// <see cref="MemoryHeadroomBudget.Shared"/>.
    /// </param>
    public MemoryFileSystem(ulong maxCapacity, string volumeLabel, FileNodeMap existingNodeMap, bool readOnly = false, Func<ulong>? availableMemoryProvider = null)
    {
        _readOnly = readOnly;
        _maxCapacity = maxCapacity;
        _volumeLabel = volumeLabel;
        _memoryBudget = availableMemoryProvider == null ? MemoryHeadroomBudget.Shared : new(availableMemoryProvider);
        NodeMap = existingNodeMap;
        _appFolders = new(existingNodeMap.CaseSensitive);
    }

    /// <summary>
    /// Raised whenever a file's content is read or written, with <c>true</c> for writes and
    /// <c>false</c> for reads. Fired synchronously from WinFsp driver threads (concurrent,
    /// potentially high-frequency) — subscribers must not assume the UI thread and must handle
    /// their own thread safety.
    /// </summary>
    internal event Action<bool>? ContentAccessed;

    /// <summary>
    /// Raised when a write or a growing resize is refused because the volume is full or the
    /// low-memory guard denied it. Fired synchronously from WinFsp driver threads, at most once
    /// per <see cref="WriteRejectedMinInterval"/> for each reason, so a copy that keeps retrying
    /// does not flood subscribers; subscribers must not assume the UI thread.
    /// </summary>
    internal event Action<WriteRejectionReason>? WriteRejected;

    /// <summary>
    /// Gets a value indicating whether the disk's content has changed since the last
    /// successful save (<see cref="ClearDirtySince"/>).
    /// </summary>
    internal bool IsDirty => Interlocked.Read(ref _mutationVersion) != Interlocked.Read(ref _savedVersion);

    /// <summary>
    /// Gets the path of the file most recently read via <see cref="Read"/>, or <c>null</c> if the
    /// disk has never been read from since mount. Best-effort, for UI display only.
    /// </summary>
    internal string? LastContentReadPath => Volatile.Read(ref _lastContentReadPath);

    /// <summary>
    /// Gets the path of the file most recently written via <see cref="Write"/>, or <c>null</c> if
    /// the disk has never been written to since mount. Best-effort, for UI display only.
    /// </summary>
    internal string? LastContentWritePath => Volatile.Read(ref _lastContentWritePath);

    /// <summary>
    /// Gets the UTC timestamp of the most recent content mutation (create/write/rename/delete or
    /// a whole-disk replacement), or <c>null</c> if the disk's content has never changed since
    /// mount. Metadata-only changes (attributes, timestamps, security, reparse data, volume label)
    /// and the preset folders the app creates while mounting (see <see cref="BeginAppFolders"/>)
    /// do not count; neither does a periodic or final save.
    /// </summary>
    internal DateTimeOffset? LastContentWriteTimeUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastContentWriteTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Exposes the underlying node map for serialization and capacity queries.
    /// </summary>
    internal FileNodeMap NodeMap
    {
        get;
    }

    /// <summary>
    /// Gets the cumulative number of bytes read from file content since mount. Never resets;
    /// consumers derive a rate by sampling the delta between two reads of this value over time.
    /// </summary>
    internal long TotalBytesRead => Interlocked.Read(ref _totalBytesRead);

    /// <summary>
    /// Gets the cumulative number of bytes written to file content since mount. Never resets;
    /// consumers derive a rate by sampling the delta between two reads of this value over time.
    /// </summary>
    internal long TotalBytesWritten => Interlocked.Read(ref _totalBytesWritten);

    /// <summary>
    /// Checks whether a file or directory can be deleted.
    /// Directories must be empty before they may be deleted.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS or STATUS_DIRECTORY_NOT_EMPTY.
    /// </returns>
    public override int CanDelete(object fileNode, object fileDesc, string fileName)
    {
        if (_readOnly)
        {
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        var node = (FileNode)fileNode;

        if (node.IsDirectory && NodeMap.HasChildren(AlternateStreamName.KeyOrSelf(fileName)))
        {
            return STATUS_DIRECTORY_NOT_EMPTY;
        }

        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Called when the last handle to a file is closed.
    /// Removes the node from the map if the <c>CleanupDelete</c> flag is set, and
    /// updates timestamps and the archive bit when the corresponding flags are present.
    /// </summary>
    public override void Cleanup(
        object fileNode,
        object fileDesc,
        string fileName,
        uint flags)
    {
        var node = (FileNode)fileNode;
        var now = FileTimeNow();

        var deleted = (flags & CleanupDelete) != 0 && !_readOnly;
        if (deleted)
        {
            // Only this handle's own node: after a format or restore swapped it out, another node
            // may now live at the same path, and it must not be deleted in its place. A directory
            // that gained a child since CanDelete approved it is kept rather than orphaning it.
            NodeMap.TryDelete(AlternateStreamName.KeyOrSelf(fileName), node);
            MarkContentChanged();
        }

        if ((flags & CleanupSetLastWriteTime) != 0)
        {
            node.FileInfo.LastWriteTime = now;
            node.FileInfo.ChangeTime = now;
            node.MetadataVersion++;
            MarkMetadataDirty();
        }

        // NTFS and FAT set a file's archive bit whenever it's modified, so backup tools can find
        // what changed since the last backup cleared it. Skipped for a node deleted above (no
        // attribute to persist) and for directories (Windows doesn't archive-track them).
        if ((flags & CleanupSetArchiveBit) != 0 && !node.IsDirectory && !_readOnly && !deleted)
        {
            const uint ArchiveAttribute = (uint)FileAttributes.Archive;
            if ((node.FileInfo.FileAttributes & ArchiveAttribute) == 0)
            {
                node.FileInfo.FileAttributes |= ArchiveAttribute;
                node.MetadataVersion++;
                MarkMetadataDirty();
            }
        }

        // Skipped for a node deleted above: it's no longer in the map, so trimming it would
        // subtract its allocation from the map's cached total a second time.
        if ((flags & CleanupSetAllocationSize) != 0 && !node.IsDirectory && !_readOnly && !deleted)
        {
            // WinFsp asks for the allocation to be trimmed to the file size on close, releasing
            // space preallocated but never written. Only a real change marks the disk dirty.
            var versionBefore = node.ContentVersion;
            SetFileSizeCore(node, node.FileInfo.FileSize, setAllocationSize: true);
            if (node.ContentVersion != versionBefore)
            {
                MarkMetadataDirty();
            }
        }
    }

    /// <summary>
    /// Called when all references to an open file have been released. No action required for
    /// an in-memory file system.
    /// </summary>
    public override void Close(object fileNode, object fileDesc)
    {
    }

    /// <summary>
    /// Creates a new file or directory node.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS, STATUS_OBJECT_NAME_COLLISION, STATUS_OBJECT_PATH_NOT_FOUND,
    /// STATUS_NOT_A_DIRECTORY, or STATUS_DISK_FULL.
    /// </returns>
    public override int Create(
        string fileName,
        uint createOptions,
        uint grantedAccess,
        uint fileAttributes,
        byte[] securityDescriptor,
        ulong allocationSize,
        out object? fileNode,
        out object? fileDesc,
        out FileInfo fileInfo,
        out string normalizedName)
    {
        fileNode = null;
        fileDesc = null;
        fileInfo = default;
        normalizedName = fileName;

        if (_readOnly)
        {
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        if (!AlternateStreamName.TryNormalize(fileName, out var key))
        {
            return STATUS_OBJECT_NAME_INVALID;
        }

        var isStream = AlternateStreamName.IsStreamKey(key);
        if (isStream && ((createOptions & FILE_DIRECTORY_FILE) != 0 ||
            (fileAttributes & (uint)FileAttributes.Directory) != 0))
        {
            // A stream holds data; it can't be a directory.
            return STATUS_OBJECT_NAME_INVALID;
        }

        if (NodeMap.TryGet(key, out _))
        {
            return STATUS_OBJECT_NAME_COLLISION;
        }

        if (allocationSize > _maxCapacity)
        {
            // Can never fit; also keeps a size near ulong.MaxValue from wrapping around to a small
            // value when aligned below.
            return STATUS_DISK_FULL;
        }

        var aligned = FileNode.AlignToAllocationUnit(allocationSize);

        var now = FileTimeNow();
        var node = NewNode(securityDescriptor, fileAttributes, aligned, now);

        if (aligned > 0 && !node.IsDirectory)
        {
            // Cheap pre-check so a request that obviously exceeds capacity is rejected before
            // paying for CreateZeroed's chunk-pointer allocation (proportional to aligned) below.
            // Not a substitute for the atomic check below — two concurrent creates can still both
            // read a stale total here and pass — just a fast path that avoids the wasted
            // allocation in the common (non-racing) over-capacity case.
            if (NodeMap.GetTotalAllocated() + aligned > _maxCapacity)
            {
                return STATUS_DISK_FULL;
            }

            node.FileData = FileContent.CreateZeroed(aligned);
        }

        // Checking for a collision, the parent directory, and headroom, and adding the node, all
        // happen under one NodeMap write-lock acquisition (see TryCreate): a concurrent create of
        // the same name can't be replaced, a node can't land under a directory being deleted, and
        // two concurrent creates can't both pass a stale capacity check.
        FileNode? createdOwner = null;
        if (isStream)
        {
            var ownerStatus = EnsureStreamOwner(
                AlternateStreamName.OwnerOf(key), securityDescriptor, now, out createdOwner);
            if (ownerStatus != STATUS_SUCCESS)
            {
                return ownerStatus;
            }
        }

        var created = NodeMap.TryCreate(key, node, MaxCapacityProvider);
        if (created != FileNodeMap.CreateResult.Created)
        {
            if (createdOwner is not null)
            {
                // The stream couldn't be created (e.g. the disk is full); don't leave behind the
                // empty file made only to hold it, unless someone has started using it since.
                NodeMap.TryDeleteIfUnused(AlternateStreamName.OwnerOf(key), createdOwner);
            }

            return created switch
            {
                // The file the stream belongs to was deleted between the step above and now.
                FileNodeMap.CreateResult.OwnerNotFound => STATUS_OBJECT_NAME_NOT_FOUND,
                FileNodeMap.CreateResult.NameCollision => STATUS_OBJECT_NAME_COLLISION,
                FileNodeMap.CreateResult.ParentNotFound => STATUS_OBJECT_PATH_NOT_FOUND,
                FileNodeMap.CreateResult.ParentNotDirectory => STATUS_NOT_A_DIRECTORY,
                _ => STATUS_DISK_FULL,
            };
        }

        if (node.IsDirectory && IsAppFolder(key))
        {
            MarkMetadataDirty();
        }
        else
        {
            MarkContentChanged();
        }

        fileNode = node;
        fileInfo = node.FileInfo;
        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Builds a new, empty node with the given attributes and allocation size.
    /// </summary>
    /// <param name="securityDescriptor">The descriptor to store, or <c>null</c>/empty for the default.</param>
    /// <param name="fileAttributes">Attributes requested by the create call.</param>
    /// <param name="allocationSize">The (already aligned) allocation size.</param>
    /// <param name="now">The creation time to stamp, as a FILETIME.</param>
    private static FileNode NewNode(byte[]? securityDescriptor, uint fileAttributes, ulong allocationSize, ulong now) => new()
    {
        FileSecurity = securityDescriptor is { Length: > 0 }
            ? securityDescriptor
            : FileNode.DefaultSecurityDescriptorBytes,
        FileInfo =
        {
            // A reparse point is only ever made by SetReparsePoint, never by create attributes.
            FileAttributes = fileAttributes & ~(uint)FileAttributes.ReparsePoint,
            AllocationSize = allocationSize,
            FileSize       = 0,
            CreationTime   = now,
            LastAccessTime = now,
            LastWriteTime  = now,
            ChangeTime     = now,
            IndexNumber    = FileNode.NewIndexNumber(),
        },
    };

    /// <summary>
    /// Creates the empty file a new stream belongs to when it doesn't exist yet: like NTFS,
    /// creating <c>file:stream</c> also creates <c>file</c>. Losing a race with another create of
    /// the same file is fine, since it exists either way.
    /// </summary>
    /// <param name="ownerPath">Absolute path of the file the stream belongs to.</param>
    /// <param name="securityDescriptor">The descriptor WinFsp computed for the create.</param>
    /// <param name="now">The creation time to stamp, as a FILETIME.</param>
    /// <param name="createdOwner">The file this call created, or <c>null</c> if it already existed.</param>
    /// <returns>
    /// STATUS_SUCCESS, or the status to fail the stream's create with (the file's parent directory
    /// is missing or not a directory).
    /// </returns>
    private int EnsureStreamOwner(string ownerPath, byte[]? securityDescriptor, ulong now, out FileNode? createdOwner)
    {
        createdOwner = null;
        if (NodeMap.TryGet(ownerPath, out _))
        {
            return STATUS_SUCCESS;
        }

        var owner = NewNode(securityDescriptor, (uint)FileAttributes.Archive, 0, now);
        switch (NodeMap.TryCreate(ownerPath, owner, MaxCapacityProvider))
        {
            case FileNodeMap.CreateResult.Created:
                createdOwner = owner;
                return STATUS_SUCCESS;
            case FileNodeMap.CreateResult.ParentNotFound:
                return STATUS_OBJECT_PATH_NOT_FOUND;
            case FileNodeMap.CreateResult.ParentNotDirectory:
                return STATUS_NOT_A_DIRECTORY;
            default:
                // Lost a race with another create of the same file (it exists either way) or
                // the volume is full, which the stream's own create reports.
                return STATUS_SUCCESS;
        }
    }

    /// <summary>
    /// Flushes file data to stable storage. No-op for an in-memory file system.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS.
    /// </returns>
    public override int Flush(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        var node = fileNode as FileNode;
        fileInfo = node?.FileInfo ?? default;
        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Returns metadata for a single named child of a directory without enumerating all entries.
    /// Called by WinFsp to service efficient single-entry queries.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS or STATUS_OBJECT_NAME_NOT_FOUND.
    /// </returns>
    public override int GetDirInfoByName(
        object fileNode,
        object fileDesc,
        string fileName,
        out string normalizedName,
        out FileInfo fileInfo)
    {
        var dir = (FileNode)fileNode;
        var childPath = dir.FilePath.Length == 1
            ? (dir.FilePath + fileName)
            : (dir.FilePath + "\\" + fileName);

        // A stream is not an entry of the directory, so a name with a colon never matches one.
        if (!NodeMap.TryGet(childPath, out var child) || child == null || child.IsStream)
        {
            normalizedName = fileName;
            fileInfo = default;
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }

        normalizedName = child.LeafName;
        fileInfo = child.FileInfo;
        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Returns the current metadata for a file or directory.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS.
    /// </returns>
    public override int GetFileInfo(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        var node = (FileNode)fileNode;
        fileInfo = node.FileInfo;
        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Returns the security descriptor for a file or directory.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS.
    /// </returns>
    public override int GetSecurity(
        object fileNode,
        object fileDesc,
        ref byte[] securityDescriptor)
    {
        var node = (FileNode)fileNode;
        securityDescriptor = SecurityOf(node);
        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Looks up a path and returns its file attributes and, optionally, its security descriptor.
    /// Called by WinFsp during Create/Open to resolve the target path before the operation.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS, STATUS_OBJECT_NAME_NOT_FOUND (the leaf itself doesn't exist),
    /// STATUS_OBJECT_PATH_NOT_FOUND (an intermediate component doesn't exist), or
    /// STATUS_NOT_A_DIRECTORY (an intermediate component names a file).
    /// </returns>
    public override int GetSecurityByName(
        string fileName,
        out uint fileAttributes,
        ref byte[] securityDescriptor)
    {
        if (!AlternateStreamName.TryNormalize(fileName, out fileName))
        {
            fileAttributes = 0;
            return STATUS_OBJECT_NAME_INVALID;
        }

        var lookup = NodeMap.TryGetForLookup(fileName, out var node);
        if (LookupFailureStatus(lookup) is int failureStatus)
        {
            // A path through a symbolic link or junction never exists in the map (a link has no
            // children), so a failed lookup may really be a path WinFsp has to re-resolve against
            // the link's target. STATUS_REPARSE carries the index of the link in fileAttributes.
            if (NodeMap.TryFindReparsePrefix(fileName, out var reparsePointIndex))
            {
                fileAttributes = reparsePointIndex;
                return STATUS_REPARSE;
            }

            fileAttributes = 0;
            return failureStatus;
        }

        fileAttributes = node!.FileInfo.FileAttributes;

        if (securityDescriptor != null)
        {
            securityDescriptor = SecurityOf(node);
        }

        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Returns the reparse data of the node at <paramref name="fileName"/>. WinFsp's native
    /// reparse resolution (<see cref="FileSystemBase.ResolveReparsePoints"/>) calls this to read a
    /// link's target while rewriting a path that runs through it.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS, STATUS_OBJECT_NAME_NOT_FOUND, or STATUS_NOT_A_REPARSE_POINT.
    /// </returns>
    public override int GetReparsePointByName(string fileName, bool isDirectory, ref byte[] reparseData)
    {
        if (!NodeMap.TryGet(fileName, out var node) || node is null)
        {
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }

        if (node.ReparseData is not { } data)
        {
            return STATUS_NOT_A_REPARSE_POINT;
        }

        reparseData = data;
        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Returns the reparse data of an open symbolic link or junction
    /// (<c>FSCTL_GET_REPARSE_POINT</c>).
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS or STATUS_NOT_A_REPARSE_POINT.
    /// </returns>
    public override int GetReparsePoint(object fileNode, object fileDesc, string fileName, ref byte[] reparseData)
    {
        if (((FileNode)fileNode).ReparseData is not { } data)
        {
            return STATUS_NOT_A_REPARSE_POINT;
        }

        reparseData = data;
        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Turns an open file or empty directory into a symbolic link or junction, or replaces the
    /// target of an existing one (<c>FSCTL_SET_REPARSE_POINT</c>). Only symbolic-link and
    /// mount-point tags are accepted, and a junction needs a directory.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS, STATUS_MEDIA_WRITE_PROTECTED, STATUS_ACCESS_DENIED (the volume root),
    /// STATUS_IO_REPARSE_DATA_INVALID, STATUS_IO_REPARSE_TAG_INVALID, STATUS_IO_REPARSE_TAG_MISMATCH
    /// (replacing a link of another tag), STATUS_NOT_A_DIRECTORY (a junction on a file), or
    /// STATUS_DIRECTORY_NOT_EMPTY.
    /// </returns>
    public override int SetReparsePoint(object fileNode, object fileDesc, string fileName, byte[] reparseData)
    {
        if (_readOnly)
        {
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        // Like NTFS, refuse a reparse point on the volume root: path lookups never inspect the
        // root, and a root that is a link would break the drive and be saved into the image.
        if (fileName == "\\")
        {
            return STATUS_ACCESS_DENIED;
        }

        var validation = ReparsePointData.Validate(reparseData);
        if (validation != STATUS_SUCCESS)
        {
            return validation;
        }

        var node = (FileNode)fileNode;
        if (node.IsStream)
        {
            // Only a file or directory can be a link, not one of its streams.
            return STATUS_INVALID_PARAMETER;
        }

        if (node.ReparseData is { } current)
        {
            var replaceable = ReparsePointData.CheckReplaceable(current, reparseData);
            if (replaceable != STATUS_SUCCESS)
            {
                return replaceable;
            }
        }

        if (!node.IsDirectory && ReparsePointData.GetTag(reparseData) == ReparsePointData.MountPointTag)
        {
            return STATUS_NOT_A_DIRECTORY;
        }

        if (node.IsDirectory && NodeMap.HasChildren(fileName))
        {
            return STATUS_DIRECTORY_NOT_EMPTY;
        }

        NodeMap.NoteReparsePoint();
        node.ApplyReparseData(reparseData.ToArray());
        node.MetadataVersion++;
        MarkMetadataDirty();
        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Turns an open symbolic link or junction back into an ordinary file or directory
    /// (<c>FSCTL_DELETE_REPARSE_POINT</c>); the request must carry the link's own tag.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS, STATUS_MEDIA_WRITE_PROTECTED, STATUS_NOT_A_REPARSE_POINT, or
    /// STATUS_IO_REPARSE_TAG_MISMATCH.
    /// </returns>
    public override int DeleteReparsePoint(object fileNode, object fileDesc, string fileName, byte[] reparseData)
    {
        if (_readOnly)
        {
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        var node = (FileNode)fileNode;
        if (node.ReparseData is not { } current)
        {
            return STATUS_NOT_A_REPARSE_POINT;
        }

        var replaceable = ReparsePointData.CheckReplaceable(current, reparseData);
        if (replaceable != STATUS_SUCCESS)
        {
            return replaceable;
        }

        node.ApplyReparseData(null);
        node.MetadataVersion++;
        MarkMetadataDirty();
        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Provides volume size and label to the WinFsp framework.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS.
    /// </returns>
    public override int GetVolumeInfo(out VolumeInfo volumeInfo)
    {
        var used = NodeMap.GetTotalAllocated();
        volumeInfo = default;
        volumeInfo.TotalSize = _maxCapacity;
        volumeInfo.FreeSize = _maxCapacity > used ? _maxCapacity - used : 0;
        volumeInfo.SetVolumeLabel(_volumeLabel);
        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Called by WinFsp after the file system host is initialized. Creates the root directory
    /// if it does not already exist.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS.
    /// </returns>
    public override int Init(object host)
    {
        if (!NodeMap.TryGet("\\", out _))
        {
            var now = FileTimeNow();

            var root = new FileNode
            {
                FileSecurity = FileNode.DefaultSecurityDescriptorBytes,
                FileInfo =
                {
                    FileAttributes = (uint)FileAttributes.Directory,
                    CreationTime   = now,
                    LastAccessTime = now,
                    LastWriteTime  = now,
                    ChangeTime     = now,
                    IndexNumber    = FileNode.NewIndexNumber(),
                },
            };
            NodeMap.Add("\\", root);
        }

        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Opens an existing file or directory node.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS, STATUS_OBJECT_NAME_NOT_FOUND (the leaf itself doesn't exist),
    /// STATUS_OBJECT_PATH_NOT_FOUND (an intermediate component doesn't exist), or
    /// STATUS_NOT_A_DIRECTORY (an intermediate component names a file).
    /// </returns>
    public override int Open(
        string fileName,
        uint createOptions,
        uint grantedAccess,
        out object? fileNode,
        out object? fileDesc,
        out FileInfo fileInfo,
        out string normalizedName)
    {
        fileNode = null;
        fileDesc = null;
        fileInfo = default;
        normalizedName = fileName;

        if (!AlternateStreamName.TryNormalize(fileName, out var key))
        {
            return STATUS_OBJECT_NAME_INVALID;
        }

        var lookup = NodeMap.TryGetForLookup(key, out var node);
        if (LookupFailureStatus(lookup) is int failureStatus)
        {
            return NodeMap.TryFindReparsePrefix(key, out _) ? STATUS_REPARSE : failureStatus;
        }

        fileNode = node;
        fileInfo = node!.FileInfo;
        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Translates a <see cref="FileNodeMap.LookupResult"/> from resolving a path by name (as
    /// opposed to an already-open handle) into the NTSTATUS <see cref="GetSecurityByName"/> and
    /// <see cref="Open"/> both report for it.
    /// </summary>
    /// <param name="lookup">The outcome of <see cref="FileNodeMap.TryGetForLookup"/>.</param>
    /// <returns>
    /// The NTSTATUS to return for a failed lookup, or <c>null</c> if <paramref name="lookup"/> is
    /// <see cref="FileNodeMap.LookupResult.Found"/> (the caller should proceed with the node).
    /// </returns>
    private static int? LookupFailureStatus(FileNodeMap.LookupResult lookup) => lookup switch
    {
        FileNodeMap.LookupResult.NotFound => STATUS_OBJECT_NAME_NOT_FOUND,
        FileNodeMap.LookupResult.ParentNotFound => STATUS_OBJECT_PATH_NOT_FOUND,
        FileNodeMap.LookupResult.ParentNotDirectory => STATUS_NOT_A_DIRECTORY,
        _ => null,
    };

    /// <summary>
    /// Overwrites an existing file, either replacing or merging its file attributes,
    /// then resets its content to zero length.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS, STATUS_DISK_FULL, or STATUS_FILE_DELETED.
    /// </returns>
    public override int Overwrite(
        object fileNode,
        object fileDesc,
        uint fileAttributes,
        bool replaceFileAttributes,
        ulong allocationSize,
        out FileInfo fileInfo)
    {
        if (_readOnly)
        {
            fileInfo = default;
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        var node = (FileNode)fileNode;
        if (allocationSize > _maxCapacity)
        {
            // Can never fit; also keeps a size near ulong.MaxValue from wrapping around to a small
            // value when aligned below.
            fileInfo = node.FileInfo;
            return STATUS_DISK_FULL;
        }

        var aligned = FileNode.AlignToAllocationUnit(allocationSize);

        // Checking headroom and applying the growth happen atomically (see
        // TryUpdateAllocationSizeWithinCapacity), so two concurrent extending writes on different
        // nodes can't both pass a stale capacity check and together push the real total past
        // _maxCapacity.
        if (!NodeMap.TryUpdateAllocationSizeWithinCapacity(node, aligned, MaxCapacityProvider, out var detached))
        {
            fileInfo = node.FileInfo;
            return detached ? StatusFileDeleted : STATUS_DISK_FULL;
        }

        node.FileInfo.FileAttributes = node.WithReparseBit(
            replaceFileAttributes ? fileAttributes : node.FileInfo.FileAttributes | fileAttributes);
        node.FileInfo.FileSize = 0;
        node.FileData = aligned > 0 ? FileContent.CreateZeroed(aligned) : null;
        node.ContentVersion++;

        // The new content must not inherit the old one's streams (e.g. its Zone.Identifier).
        if (!node.IsStream)
        {
            NodeMap.RemoveStreams(node);
        }

        var now = FileTimeNow();
        node.FileInfo.LastAccessTime = now;
        node.FileInfo.LastWriteTime = now;
        node.FileInfo.ChangeTime = now;

        MarkContentChanged();
        fileInfo = node.FileInfo;
        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Reads data from a file into the caller-supplied buffer.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS, or STATUS_END_OF_FILE if the offset is past the end of the file.
    /// </returns>
    public override int Read(
        object fileNode,
        object fileDesc,
        IntPtr buffer,
        ulong offset,
        uint length,
        out uint bytesTransferred)
    {
        var node = (FileNode)fileNode;
        bytesTransferred = 0;

        if (offset >= node.FileInfo.FileSize)
        {
            return STATUS_END_OF_FILE;
        }

        var remaining = node.FileInfo.FileSize - offset;
        var toRead = (uint)Math.Min(length, remaining);

        if (toRead > 0 && node.FileData != null)
        {
            node.FileData.ReadTo(offset, buffer, toRead);
            bytesTransferred = toRead;
            Interlocked.Add(ref _totalBytesRead, toRead);
            RecordLastPath(ref _lastContentReadPath, node.FilePath);
            ContentAccessed?.Invoke(false);
        }

        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Returns the next directory entry during a <c>ReadDirectory</c> operation.
    /// On the first call (<paramref name="context"/> is <c>null</c>), a <see cref="DirContext"/>
    /// is started (including <c>.</c> and <c>..</c>), filtered by <paramref name="pattern"/> and
    /// positioned after <paramref name="marker"/>. Subsequent calls advance through it, fetching
    /// the children in batches.
    /// </summary>
    /// <returns>
    /// <c>true</c> if an entry was written to <paramref name="fileName"/> and
    /// <paramref name="fileInfo"/>; <c>false</c> when enumeration is complete.
    /// </returns>
    public override bool ReadDirectoryEntry(
        object fileNode,
        object fileDesc,
        string? pattern,
        string? marker,
        ref object? context,
        out string? fileName,
        out FileInfo fileInfo)
    {
        context ??= DirectoryEnumeration.Build(NodeMap, (FileNode)fileNode, pattern, marker);

        return ((DirContext)context).TryNext(out fileName, out fileInfo);
    }

    /// <summary>
    /// Returns the next stream of the file or directory behind an open handle during a
    /// <c>FileStreamInformation</c> query: first the unnamed data stream (files only; a directory
    /// has none, as on NTFS), then every named stream, ordered by name. A handle to a stream
    /// reports the streams of its file.
    /// </summary>
    /// <returns>
    /// <c>true</c> if an entry was written to the out parameters; <c>false</c> when the
    /// enumeration is complete.
    /// </returns>
    public override bool GetStreamEntry(
        object fileNode,
        object fileDesc,
        ref object? context,
        out string? streamName,
        out ulong streamSize,
        out ulong streamAllocationSize)
    {
        context ??= BuildStreamList((FileNode)fileNode);

        return ((StreamList)context).TryNext(out streamName, out streamSize, out streamAllocationSize);
    }

    /// <summary>
    /// Snapshots the streams reported for <paramref name="node"/>.
    /// </summary>
    /// <param name="node">The node behind the open handle.</param>
    private StreamList BuildStreamList(FileNode node)
    {
        var ownerPath = node.IsStream ? AlternateStreamName.OwnerOf(node.FilePath) : node.FilePath;
        var owner = (FileNode?)node;
        if (node.IsStream && !NodeMap.TryGet(ownerPath, out owner))
        {
            return new([]);
        }

        List<(string Name, ulong Size, ulong AllocationSize)> entries = [];
        if (!owner!.IsDirectory)
        {
            entries.Add((string.Empty, owner.FileInfo.FileSize, owner.FileInfo.AllocationSize));
        }

        foreach (var (path, stream) in NodeMap.GetStreams(ownerPath))
        {
            entries.Add((AlternateStreamName.NameOf(path), stream.FileInfo.FileSize, stream.FileInfo.AllocationSize));
        }

        return new(entries);
    }

    /// <summary>
    /// Enumeration state of <see cref="GetStreamEntry"/>.
    /// </summary>
    /// <param name="entries">The streams to report, in order.</param>
    private sealed class StreamList(List<(string Name, ulong Size, ulong AllocationSize)> entries)
    {
        /// <summary>
        /// Index of the next entry to report.
        /// </summary>
        private int _next;

        /// <summary>
        /// Advances to the next stream.
        /// </summary>
        /// <param name="name">Receives the stream name; empty for the unnamed data stream.</param>
        /// <param name="size">Receives the stream's size in bytes.</param>
        /// <param name="allocationSize">Receives the stream's allocation size in bytes.</param>
        /// <returns><c>false</c> when every stream has been reported.</returns>
        public bool TryNext(out string? name, out ulong size, out ulong allocationSize)
        {
            if (_next >= entries.Count)
            {
                name = null;
                size = 0;
                allocationSize = 0;
                return false;
            }

            (name, size, allocationSize) = entries[_next++];
            return true;
        }
    }

    /// <summary>
    /// Renames a file or directory. When the target already exists,
    /// it is replaced only if <paramref name="replaceIfExists"/> is <c>true</c>.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS, STATUS_OBJECT_NAME_COLLISION, STATUS_DIRECTORY_NOT_EMPTY,
    /// STATUS_ACCESS_DENIED (renaming a directory into its own subtree), or
    /// STATUS_FILE_IS_A_DIRECTORY/STATUS_NOT_A_DIRECTORY (replacing across the file/directory kind),
    /// STATUS_OBJECT_NAME_NOT_FOUND (the handle's node was replaced, e.g. by a format or restore),
    /// or STATUS_OBJECT_PATH_NOT_FOUND/STATUS_NOT_A_DIRECTORY (the destination's parent is gone or a file).
    /// </returns>
    public override int Rename(
        object fileNode,
        object fileDesc,
        string fileName,
        string newFileName,
        bool replaceIfExists)
    {
        if (_readOnly)
        {
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        if (!AlternateStreamName.TryNormalize(fileName, out fileName) ||
            !AlternateStreamName.TryNormalize(newFileName, out newFileName))
        {
            return STATUS_OBJECT_NAME_INVALID;
        }

        var node = (FileNode)fileNode;

        // A stream can be renamed within its own file, but a file can't become a stream or the
        // other way round, and a stream can't move to another file.
        var newIsStream = AlternateStreamName.IsStreamKey(newFileName);
        if (node.IsStream != newIsStream ||
            (newIsStream && !string.Equals(
                AlternateStreamName.OwnerOf(fileName),
                AlternateStreamName.OwnerOf(newFileName),
                NodeMap.Comparison)))
        {
            return STATUS_OBJECT_NAME_INVALID;
        }

        if (node.IsDirectory &&
            newFileName.Length > fileName.Length &&
            newFileName.StartsWith(fileName, NodeMap.Comparison) &&
            newFileName[fileName.Length] == '\\')
        {
            // Can't move a directory into its own subtree.
            return STATUS_ACCESS_DENIED;
        }

        // Checking for a colliding target and moving the node both happen under one NodeMap.Rename
        // write-lock acquisition, so a concurrent Create/Rename on another WinFsp driver thread
        // can't interleave with this — e.g. land a new child between a "target directory is empty"
        // check and the subtree removal that would otherwise silently delete it.
        var conflict = NodeMap.Rename(fileName, newFileName, node, replaceIfExists);
        switch (conflict)
        {
            case FileNodeMap.RenameConflict.NameCollision:
            case FileNodeMap.RenameConflict.CannotReplaceDirectory:
                return STATUS_OBJECT_NAME_COLLISION;
            case FileNodeMap.RenameConflict.TargetIsDirectory:
                return STATUS_FILE_IS_A_DIRECTORY;
            case FileNodeMap.RenameConflict.TargetIsFile:
                return STATUS_NOT_A_DIRECTORY;
            case FileNodeMap.RenameConflict.DirectoryNotEmpty:
                return STATUS_DIRECTORY_NOT_EMPTY;
            case FileNodeMap.RenameConflict.SourceNotFound:
                return STATUS_OBJECT_NAME_NOT_FOUND;
            case FileNodeMap.RenameConflict.ParentNotFound:
                return STATUS_OBJECT_PATH_NOT_FOUND;
            case FileNodeMap.RenameConflict.ParentNotDirectory:
                return STATUS_NOT_A_DIRECTORY;
        }

        // NodeMap.Rename already bumped the node's MetadataVersion under its write lock.
        MarkContentChanged();
        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Sets file attributes and timestamps. A field is unchanged when its value is zero
    /// (or <see cref="FileNode.InvalidFileAttributes"/> for attributes).
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS.
    /// </returns>
    public override int SetBasicInfo(
        object fileNode,
        object fileDesc,
        uint fileAttributes,
        ulong creationTime,
        ulong lastAccessTime,
        ulong lastWriteTime,
        ulong changeTime,
        out FileInfo fileInfo)
    {
        if (_readOnly)
        {
            fileInfo = default;
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        var node = (FileNode)fileNode;
        var before = node.FileInfo;

        if (fileAttributes != InvalidFileAttributes)
        {
            node.FileInfo.FileAttributes = node.WithReparseBit(fileAttributes);
        }

        if (creationTime != 0)
        {
            node.FileInfo.CreationTime = creationTime;
        }
        if (lastAccessTime != 0)
        {
            node.FileInfo.LastAccessTime = lastAccessTime;
        }
        if (lastWriteTime != 0)
        {
            node.FileInfo.LastWriteTime = lastWriteTime;
        }
        if (changeTime != 0)
        {
            node.FileInfo.ChangeTime = changeTime;
        }

        // Only a real change marks the disk dirty: a request that leaves every field as it was
        // (nothing requested, or the current values re-asserted) must not trigger an auto-save.
        if (node.FileInfo.FileAttributes != before.FileAttributes ||
            node.FileInfo.CreationTime != before.CreationTime ||
            node.FileInfo.LastAccessTime != before.LastAccessTime ||
            node.FileInfo.LastWriteTime != before.LastWriteTime ||
            node.FileInfo.ChangeTime != before.ChangeTime)
        {
            node.MetadataVersion++;
            MarkMetadataDirty();
        }

        fileInfo = node.FileInfo;
        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Sets the file size or allocation size.
    /// When <paramref name="setAllocationSize"/> is <c>true</c>, the allocation buffer is resized
    /// and the file size is clamped if it would exceed the new allocation.
    /// When <c>false</c>, the logical file size is updated and the allocation grows if needed.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS, STATUS_DISK_FULL, or STATUS_INSUFFICIENT_RESOURCES.
    /// </returns>
    public override int SetFileSize(
        object fileNode,
        object fileDesc,
        ulong newSize,
        bool setAllocationSize,
        out FileInfo fileInfo)
    {
        if (_readOnly)
        {
            fileInfo = default;
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        var node = (FileNode)fileNode;
        var versionBefore = node.ContentVersion;
        var result = SetFileSizeCore(node, newSize, setAllocationSize);

        // SetFileSizeCore bumps ContentVersion exactly when it changes something; a no-op resize
        // (common: callers re-assert the current size) must not trigger an auto-save.
        if (node.ContentVersion != versionBefore)
        {
            MarkContentChanged();
        }

        fileInfo = node.FileInfo;
        return result;
    }

    /// <summary>
    /// Merges the requested modifications into the node's security descriptor. WinFsp passes a
    /// <em>modification</em> descriptor, not a complete replacement — it must be combined with the
    /// node's existing descriptor via <see cref="FileSystemBase.ModifySecurityDescriptorEx"/>. Storing the
    /// modification descriptor verbatim leaves the node with a descriptor the kernel rejects, so
    /// every later open (including a delete) fails with STATUS_INVALID_SECURITY_DESCR.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS or an error code from the merge.
    /// </returns>
    public override int SetSecurity(
        object fileNode,
        object fileDesc,
        AccessControlSections sections,
        byte[] securityDescriptor)
    {
        if (_readOnly)
        {
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        // A stream has no security of its own; it shares its file's.
        var node = (FileNode)fileNode;
        if (node.IsStream &&
            NodeMap.TryGet(AlternateStreamName.OwnerOf(node.FilePath), out var owner) &&
            owner is not null)
        {
            node = owner;
        }

        byte[] merged = [];
        var result = ModifySecurityDescriptorEx(
            EffectiveSecurity(node),
            sections,
            securityDescriptor,
            ref merged);

        if (result != STATUS_SUCCESS)
        {
            return result;
        }

        node.FileSecurity = merged;
        node.MetadataVersion++;
        MarkMetadataDirty();
        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Updates the volume label.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS.
    /// </returns>
    public override int SetVolumeLabel(string volumeLabel, out VolumeInfo volumeInfo)
    {
        if (_readOnly)
        {
            volumeInfo = default;
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        _volumeLabel = volumeLabel;
        MarkMetadataDirty();
        VolumeLabelChanged?.Invoke(volumeLabel);
        return GetVolumeInfo(out volumeInfo);
    }

    /// <summary>
    /// Writes data from the caller-supplied buffer into a file, extending it if necessary.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS, STATUS_DISK_FULL, or STATUS_INSUFFICIENT_RESOURCES.
    /// </returns>
    public override int Write(
        object fileNode,
        object fileDesc,
        IntPtr buffer,
        ulong offset,
        uint length,
        bool writeToEndOfFile,
        bool constrainedIo,
        out uint bytesTransferred,
        out FileInfo fileInfo)
    {
        if (_readOnly)
        {
            bytesTransferred = 0;
            fileInfo = default;
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        var node = (FileNode)fileNode;
        bytesTransferred = 0;
        fileInfo = node.FileInfo;

        var writeOffset = writeToEndOfFile ? node.FileInfo.FileSize : offset;

        if (constrainedIo)
        {
            if (writeOffset >= node.FileInfo.FileSize)
            {
                return STATUS_SUCCESS;
            }

            var available = node.FileInfo.FileSize - writeOffset;
            length = (uint)Math.Min(length, available);
        }

        if (writeOffset > ulong.MaxValue - length)
        {
            // An offset this close to ulong.MaxValue can never fit within any real capacity;
            // reject it before the addition below wraps around and is mistaken for a small,
            // already-covered write.
            RaiseWriteRejected(WriteRejectionReason.DiskFull);
            return STATUS_DISK_FULL;
        }

        var writeEnd = writeOffset + length;
        var originalFileSize = node.FileInfo.FileSize;
        var originalAllocationSize = node.FileInfo.AllocationSize;

        if (writeEnd > originalFileSize)
        {
            var result = SetFileSizeCore(node, writeEnd, setAllocationSize: false);
            if (result != STATUS_SUCCESS)
            {
                return result;
            }
        }

        if (length > 0 && node.FileData != null)
        {
            // Growth above only reserves sparse space; this is where memory is actually
            // allocated, so it's where the low-memory guard is charged. On denial, undo the
            // extension: the failed write must neither change the file's size nor keep the disk
            // capacity the growth reserved.
            if (!node.FileData.TryWriteFrom(buffer, writeOffset, length, _memoryBudget))
            {
                if (node.FileInfo.FileSize != originalFileSize || node.FileInfo.AllocationSize > originalAllocationSize)
                {
                    node.FileInfo.FileSize = originalFileSize;
                    ReleaseGrowth(node, originalAllocationSize);
                    MarkMetadataDirty();
                }

                fileInfo = node.FileInfo;
                RaiseWriteRejected(WriteRejectionReason.LowMemory);
                return STATUS_INSUFFICIENT_RESOURCES;
            }

            node.ContentVersion++;
        }

        bytesTransferred = length;
        Interlocked.Add(ref _totalBytesWritten, length);

        var nowOffset = DateTimeOffset.UtcNow;
        var now = (ulong)nowOffset.ToFileTime();
        node.FileInfo.LastAccessTime = now;
        node.FileInfo.LastWriteTime = now;
        node.FileInfo.ChangeTime = now;

        MarkContentChanged(nowOffset);
        RecordLastPath(ref _lastContentWritePath, node.FilePath);
        fileInfo = node.FileInfo;
        return STATUS_SUCCESS;
    }

    /// <summary>
    /// Gets a mutation-version snapshot suitable for a later <see cref="ClearDirtySince"/> call.
    /// A save should capture this <em>before</em> it starts copying node data, so that any
    /// mutation racing the save is not lost when the save completes.
    /// </summary>
    internal long CaptureMutationVersion() => Interlocked.Read(ref _mutationVersion);

    /// <summary>
    /// Marks the disk's content as up to date with the on-disk image as of right now.
    /// Equivalent to <c>ClearDirtySince(CaptureMutationVersion())</c>; a plain convenience for
    /// callers (tests, or a save with no concurrent-mutation concern) that don't need to protect
    /// against a write racing an in-progress save.
    /// </summary>
    internal void ClearDirty() => ClearDirtySince(CaptureMutationVersion());

    /// <summary>
    /// Marks the disk as up to date with the on-disk image, but only if no mutation has
    /// happened since <paramref name="versionAtSaveStart"/> was captured (via
    /// <see cref="CaptureMutationVersion"/>) — otherwise a write that raced the save in
    /// progress would be silently forgotten, leaving the image stale with nothing left dirty
    /// to trigger a later save.
    /// </summary>
    /// <param name="versionAtSaveStart">The mutation version captured before the save began.</param>
    internal void ClearDirtySince(long versionAtSaveStart)
    {
        long current;
        do
        {
            current = Interlocked.Read(ref _savedVersion);
            if (current >= versionAtSaveStart)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _savedVersion, versionAtSaveStart, current) != current);
    }

    /// <summary>
    /// Marks the disk as changed since the last save without counting it as a content write:
    /// metadata, security, volume label and configuration changes need saving but must not move
    /// <see cref="LastContentWriteTimeUtc"/> or raise write activity.
    /// </summary>
    internal void MarkMetadataDirty() => Interlocked.Increment(ref _mutationVersion);

    /// <summary>
    /// Marks the disk's content as changed since the last save, records the time as the last
    /// content write and reports write activity.
    /// </summary>
    internal void MarkContentChanged() => MarkContentChanged(DateTimeOffset.UtcNow);

    /// <summary>
    /// Replaces this file system's entire contents with those of <paramref name="sourceMap"/>.
    /// Fails without modifying this file system when it is read-only, when the source's
    /// allocated bytes exceed this file system's capacity, or (when copying) when the copy's
    /// backing memory would trip the low-memory guard.
    /// </summary>
    /// <param name="sourceMap">The node map to take contents from.</param>
    /// <param name="error">Set to a human-readable message when the method returns <c>false</c>.</param>
    /// <param name="adoptNodes">
    /// <c>false</c> (cloning another mounted disk) deep-copies every node, since the source stays
    /// in use. <c>true</c> moves <paramref name="sourceMap"/>'s nodes in as-is, for a map nobody
    /// else holds (e.g. a snapshot just loaded to restore from): copying it would briefly double
    /// the memory its content already occupies, for a map about to be discarded anyway. The
    /// caller must not use <paramref name="sourceMap"/> afterwards.
    /// </param>
    /// <returns>
    /// <c>true</c> on success; <c>false</c> when the disk is read-only, too small, or the host is
    /// too low on memory for the copy.
    /// </returns>
    internal bool TryReplaceContents(FileNodeMap sourceMap, out string? error, bool adoptNodes = false)
    {
        if (_readOnly)
        {
            error = "Cannot clone into a read-only disk.";
            return false;
        }

        var needed = sourceMap.GetTotalAllocated();
        if (needed > _maxCapacity)
        {
            error = $"Source disk uses {needed:N0} bytes, which exceeds the target disk's capacity ({_maxCapacity:N0} bytes).";
            return false;
        }

        var nodes = sourceMap.GetAllNodes();

        // Checked on the snapshot just taken, before any content is copied, so a source that holds
        // names differing only by case is refused with a message instead of failing the swap later.
        // A case-insensitive source cannot hold such names, so only a case-sensitive one is scanned.
        if (sourceMap.CaseSensitive && !NodeMap.CaseSensitive)
        {
            try
            {
                FileNodeMap.ThrowIfCaseCollision(nodes);
            }
            catch (InvalidDataException ex)
            {
                error = ex.Message;
                return false;
            }
        }

        if (!adoptNodes)
        {
            // The copy materializes every chunk the source has written, all at once, so it goes
            // through the same low-memory guard as writes do. The target's current contents are
            // freed only after this, so aren't credited against the copy.
            var copyBytes = 0L;
            foreach (var kvp in nodes)
            {
                copyBytes += kvp.Value.FileData?.CloneCost() ?? 0;
            }

            if (_memoryBudget.WouldExceed((ulong)copyBytes))
            {
                error = $"Not enough free memory to copy {copyBytes:N0} bytes of file content onto this disk.";
                return false;
            }
        }

        // Copies are made before taking the map's write lock, so a large clone doesn't stall every
        // file-system callback; the swap itself is then atomic.
        var replacement = adoptNodes
            ? nodes
            : nodes.Select(kvp => KeyValuePair.Create(kvp.Key, kvp.Value.Clone())).ToList();

        // Summed over the copies: the source stays writable, so it may have grown since the check above.
        needed = 0;
        foreach (var kvp in replacement)
        {
            needed += kvp.Value.FileInfo.AllocationSize;
        }

        // Checked again under the map's write lock: the check above is only an early exit, and a
        // capacity change (TryUpdateCapacity) does not wait for the caller's locks, so it may have
        // lowered the ceiling since.
        if (!NodeMap.TryReplaceAll(replacement, needed, MaxCapacityProvider, out var capacity, checkCaseCollisions: false))
        {
            error = $"Source disk uses {needed:N0} bytes, which exceeds the target disk's capacity ({capacity:N0} bytes).";
            return false;
        }

        MarkContentChanged();
        error = null;
        return true;
    }

    /// <summary>
    /// Gets a delegate that reads the current capacity ceiling, for the capacity-checked
    /// <see cref="FileNodeMap"/> operations.
    /// </summary>
    private Func<ulong> MaxCapacityProvider => _maxCapacityProvider ??= () => Volatile.Read(ref _maxCapacity);

    /// <summary>
    /// Attempts to update the capacity ceiling.
    /// Returns <c>false</c> if the new capacity is smaller than the bytes currently allocated.
    /// </summary>
    internal bool TryUpdateCapacity(ulong newCapacity) =>
        // Check and assignment under the map's write lock, which excludes every in-flight
        // capacity-checked growth: a plain check-then-set would let one that passed against the
        // old ceiling land afterwards and leave the total permanently above the new capacity.
        NodeMap.TryRunIfTotalAllocatedWithin(newCapacity, () => _maxCapacity = newCapacity);

    /// <summary>
    /// Raised after the volume label was changed from Explorer through <see cref="SetVolumeLabel"/>,
    /// on a WinFsp driver thread.
    /// </summary>
    internal event Action<string>? VolumeLabelChanged;

    /// <summary>
    /// Gets the current volume label, including changes made from Explorer through
    /// <see cref="SetVolumeLabel"/>.
    /// </summary>
    internal string VolumeLabel => _volumeLabel;

    /// <summary>
    /// Updates the volume label reported by <see cref="GetVolumeInfo"/>.
    /// </summary>
    internal void UpdateVolumeLabel(string label) => _volumeLabel = label;

    /// <summary>
    /// Returns the security descriptor WinFsp should see for <paramref name="node"/>: its own, or
    /// for an alternate data stream the one of the file it belongs to, as on NTFS.
    /// </summary>
    /// <param name="node">The node being opened or queried.</param>
    private byte[] SecurityOf(FileNode node) =>
        node.IsStream &&
        NodeMap.TryGet(AlternateStreamName.OwnerOf(node.FilePath), out var owner) &&
        owner is not null
            ? EffectiveSecurity(owner)
            : EffectiveSecurity(node);

    /// <summary>
    /// Returns the security descriptor WinFsp should see for <paramref name="node"/>. Nodes that
    /// carry no security information (e.g. loaded from an image whose entries stored a zero-length
    /// descriptor) must fall back to the default descriptor: handing WinFsp an empty buffer makes
    /// its access check fail with STATUS_INVALID_SECURITY_DESCR, which surfaces as
    /// "The security descriptor structure is invalid" on any open/delete of that node.
    /// </summary>
    private static byte[] EffectiveSecurity(FileNode node) =>
        IsValidSelfRelativeSecurityDescriptor(node.FileSecurity)
            ? node.FileSecurity!
            : FileNode.DefaultSecurityDescriptorBytes;

    private static ulong FileTimeNow() => (ulong)DateTimeOffset.UtcNow.ToFileTime();

    /// <summary>
    /// Checks that a descriptor is usable for WinFsp's access check, which runs in user mode via
    /// the Win32 <c>AccessCheck</c> API: it must be a self-relative, revision-1 descriptor that
    /// carries both an owner and a group SID — <c>AccessCheck</c> fails an ownerless or groupless
    /// descriptor with ERROR_INVALID_SECURITY_DESCR (1338, "the security descriptor structure is
    /// invalid"). This also rejects the DACL-only modification descriptors that earlier builds'
    /// <c>SetSecurity</c> stored verbatim (including any already persisted into a <c>.mdr</c>
    /// image), so those nodes fall back to the default descriptor and become openable/deletable
    /// again instead of failing every open.
    /// </summary>
    private static bool IsValidSelfRelativeSecurityDescriptor(byte[]? securityDescriptor)
    {
        const int HeaderLength = 20;
        const ushort SeSelfRelative = 0x8000;

        if (securityDescriptor is not { Length: >= HeaderLength } sd || sd[0] != 1)
        {
            return false;
        }

        var control = (ushort)(sd[2] | (sd[3] << 8));

        if ((control & SeSelfRelative) == 0)
        {
            return false;
        }

        var ownerOffset = BinaryPrimitives.ReadUInt32LittleEndian(sd.AsSpan(4));
        var groupOffset = BinaryPrimitives.ReadUInt32LittleEndian(sd.AsSpan(8));

        return ownerOffset is > 0 and < int.MaxValue
            && groupOffset is > 0 and < int.MaxValue
            && ownerOffset < (uint)sd.Length
            && groupOffset < (uint)sd.Length;
    }

    /// <summary>
    /// Skips the store when the path is unchanged so repeated I/O to the same file keeps the
    /// field's cache line shared across cores instead of bouncing it on every call.
    /// </summary>
    private static void RecordLastPath(ref string? field, string path)
    {
        if (!ReferenceEquals(Volatile.Read(ref field), path))
            Volatile.Write(ref field, path);
    }

    /// <summary>
    /// Marks the disk's content as changed since the last save, using a caller-supplied
    /// timestamp to avoid redundant <see cref="DateTimeOffset.UtcNow"/> calls on hot paths
    /// that already captured "now" for other purposes. Also records the time as the last
    /// content write and reports write activity.
    /// </summary>
    /// <param name="now">The time to record as the last content write.</param>
    private void MarkContentChanged(DateTimeOffset now)
    {
        Interlocked.Increment(ref _mutationVersion);
        Interlocked.Exchange(ref _lastContentWriteTicks, now.UtcTicks);
        ContentAccessed?.Invoke(true);
    }

    /// <summary>
    /// Makes the directories at <paramref name="subPaths"/> (and the parents they need), when
    /// created while the returned scope is open, count as changes to save but not as content
    /// writes. Used while the app itself creates a freshly mounted disk's preset folders, which
    /// is not a write by the user. Only these exact new directories are exempt: anything else done
    /// in the meantime (a rename, a delete, a file written by a program) still counts.
    /// </summary>
    /// <param name="subPaths">Folders relative to the disk's root, separated by <c>\</c> or <c>/</c>.</param>
    /// <returns>A scope that ends the exemption when disposed.</returns>
    internal IDisposable BeginAppFolders(IEnumerable<string> subPaths) => _appFolders.Begin(subPaths);

    /// <summary>
    /// Whether a directory just created at <paramref name="key"/> is one the app is creating
    /// itself (see <see cref="BeginAppFolders"/>). Costs one volatile read while no scope is open.
    /// </summary>
    /// <param name="key">The normalized path of the new directory.</param>
    /// <returns><c>true</c> if the creation should not count as a content write.</returns>
    private bool IsAppFolder(string key) => _appFolders.Contains(key);

    /// <summary>
    /// Raises <see cref="WriteRejected"/> unless one with the same <paramref name="reason"/> was
    /// raised within <see cref="WriteRejectedMinInterval"/>. Called only on the refusal paths, so
    /// the successful write path pays nothing.
    /// </summary>
    /// <param name="reason">Why the operation was refused.</param>
    private void RaiseWriteRejected(WriteRejectionReason reason)
    {
        var handler = WriteRejected;
        if (handler is null)
        {
            return;
        }

        var now = Environment.TickCount64;
        var previous = Volatile.Read(ref _lastWriteRejectedTicks[(int)reason]);
        if (previous != NeverRaised && TimeSpan.FromMilliseconds(now - previous) < WriteRejectedMinInterval)
        {
            return;
        }

        // Of several threads racing past the check, only the one that wins the swap raises it.
        if (Interlocked.CompareExchange(ref _lastWriteRejectedTicks[(int)reason], now, previous) != previous)
        {
            return;
        }

        handler(reason);
    }

    /// <summary>
    /// Takes back the allocation a refused write added.
    /// </summary>
    /// <param name="node">The file that grew.</param>
    /// <param name="previousAllocationSize">Its allocation before the write.</param>
    private void ReleaseGrowth(FileNode node, ulong previousAllocationSize)
    {
        if (node.FileInfo.AllocationSize <= previousAllocationSize)
        {
            return;
        }

        if (previousAllocationSize == 0)
        {
            node.FileData = null;
        }
        else
        {
            node.FileData?.Resize(previousAllocationSize);
        }

        NodeMap.UpdateAllocationSize(node, previousAllocationSize);
    }

    /// <summary>
    /// Core implementation for both file-size and allocation-size changes.
    /// When <paramref name="setAllocationSize"/> is <c>true</c>, resizes the backing buffer and
    /// clamps FileSize. When <c>false</c>, extends/truncates FileSize and grows allocation
    /// if needed.
    /// </summary>
    /// <returns>
    /// STATUS_SUCCESS, STATUS_DISK_FULL, STATUS_FILE_DELETED, or STATUS_INSUFFICIENT_RESOURCES.
    /// </returns>
    private int SetFileSizeCore(FileNode node, ulong newSize, bool setAllocationSize)
    {
        if (newSize > _maxCapacity)
        {
            // No single file can outgrow the volume. Rejecting this up front also keeps a size
            // near ulong.MaxValue from wrapping around to a small value when aligned below — which
            // would drop the file's data while its FileSize claimed the huge size.
            RaiseWriteRejected(WriteRejectionReason.DiskFull);
            return STATUS_DISK_FULL;
        }

        if (setAllocationSize)
        {
            var aligned = FileNode.AlignToAllocationUnit(newSize);

            if (aligned == node.FileInfo.AllocationSize)
            {
                return STATUS_SUCCESS;
            }

            var previousAllocationSize = node.FileInfo.AllocationSize;

            // Checking headroom and applying the growth happen atomically (see
            // TryUpdateAllocationSizeWithinCapacity), so two concurrent extending writes on
            // different nodes can't both pass a stale capacity check and together push the real
            // total past _maxCapacity.
            if (!NodeMap.TryUpdateAllocationSizeWithinCapacity(node, aligned, MaxCapacityProvider, out var detached))
            {
                // A handle on a file that is gone (format, restore, replaced by a rename) may not
                // grow it, which says nothing about how full the disk is.
                if (detached)
                {
                    return StatusFileDeleted;
                }

                RaiseWriteRejected(WriteRejectionReason.DiskFull);
                return STATUS_DISK_FULL;
            }

            if (aligned > 0)
            {
                if (node.FileData != null)
                {
                    // Growing is sparse and free, except for reallocating a tail chunk that already
                    // holds data; only that is charged against the low-memory guard.
                    if (!node.FileData.TryResize(aligned, _memoryBudget))
                    {
                        // The capacity reservation above already applied; undo it since the growth
                        // didn't actually happen.
                        NodeMap.UpdateAllocationSize(node, previousAllocationSize);
                        RaiseWriteRejected(WriteRejectionReason.LowMemory);
                        return STATUS_INSUFFICIENT_RESOURCES;
                    }
                }
                else
                {
                    node.FileData = FileContent.CreateZeroed(aligned);
                }
            }
            else
            {
                node.FileData = null;
            }

            if (node.FileInfo.FileSize > aligned)
            {
                node.FileInfo.FileSize = aligned;
            }
        }
        else
        {
            if (newSize == node.FileInfo.FileSize)
            {
                return STATUS_SUCCESS;
            }

            if (newSize > node.FileInfo.AllocationSize)
            {
                var result = SetFileSizeCore(node, newSize, setAllocationSize: true);
                if (result != STATUS_SUCCESS)
                {
                    return result;
                }
            }
            else if (newSize < node.FileInfo.FileSize)
            {
                // The allocation (and the bytes in it) outlives a truncation, so clear the cut-off
                // tail now; otherwise a later extension within the same allocation would expose
                // the old data instead of zeros.
                node.FileData?.DiscardRange(newSize, node.FileInfo.FileSize - newSize);
            }

            node.FileInfo.FileSize = newSize;
        }

        node.ContentVersion++;
        return STATUS_SUCCESS;
    }
}
