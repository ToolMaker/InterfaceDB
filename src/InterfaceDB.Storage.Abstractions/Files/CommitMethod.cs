// Copyright (c) 2027 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage;

/// <summary>Choosing Automatic never lowers a store's requested durability.</summary>
public enum CommitMethod
{
    /// <summary>Use the full file barrier for durable commits. Explicit write-through profiles retain their contract.</summary>
    Conservative = 0,
    /// <summary>Allow only methods qualified for this format, file system and device class.</summary>
    Automatic = 1
}

/// <summary>Capabilities of the store directory, independent of the requested policy.</summary>
[Flags]
public enum CommitCapabilities { None = 0, PreparedExtents = 1 }

/// <summary>The actual request used to complete a save on this store.</summary>
public enum CommitBarrier { FullFlush = 0, WriteThrough = 1, Performance = 2, PreparedData = 3, AfterWrite = 4 }

/// <summary>Bounded diagnostics. No volume name, device identifier or path is recorded.</summary>
public enum StoreFileSystem
{
    Unknown, Ntfs, Refs, Fat, ExFat, Ext4, Xfs, Btrfs, Zfs, F2fs, Apfs, Hfs, Overlay, Network, Removable, Memory
}

public enum CommitSelectionReason
{
    Conservative, ExplicitWriteThrough, PerformanceMode, UnsupportedVolume, NotQualified, ExistingFormat,
    ProviderUnavailable, Prepared, CallerSelectedAfterWrite
}

/// <summary>One decision made at open, outside the write path.</summary>
public sealed record StorageCommitInfo(CommitMethod Requested, CommitBarrier Barrier, StoreFileSystem FileSystem,
    CommitSelectionReason Reason)
{
    /// <summary>What the caller requested. Inspect the active barrier and direct writer separately.</summary>
    public StorageWriteOptions Writes { get; init; }

    /// <summary>A direct writer was opened. Some formats also need buffered edges or smaller writes.</summary>
    public bool DirectWriterOpened { get; init; }

    /// <summary>False when a successful save can still be in volatile caches.</summary>
    public bool ConfirmsDurability => Barrier is CommitBarrier.FullFlush or CommitBarrier.WriteThrough or CommitBarrier.PreparedData;
}

/// <summary>Older or external providers can omit this diagnostic.</summary>
public interface IStorageCommitDiagnostics
{
    StorageCommitInfo? CommitInfo => null;
}
