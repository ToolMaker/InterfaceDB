// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.Files.Contracts;

/// <summary>Flush and publish operations used by the append-only storage engines.</summary>
public interface IDurableFileSystem
{
    string DirectoryFlushStrategy { get; }

    /// <summary>Describe the backing volume at open. Unknown keeps a custom provider on the conservative path.</summary>
    StoreFileSystem InspectVolume(string directoryPath) => StoreFileSystem.Unknown;

    /// <summary>Synchronize a writable store file. Failure must prevent acknowledgement.</summary>
    void FlushFile(SafeFileHandle handle);

    /// <summary>Flush data and all metadata needed for retrieval. Defaults to the full barrier.</summary>
    void FlushData(SafeFileHandle handle) => FlushFile(handle);

    /// <summary>Advertise only independently qualified methods for this particular directory.</summary>
    CommitCapabilities GetCommitCapabilities(string directoryPath) => CommitCapabilities.None;

    void FlushDirectory(string directoryPath);

    void PublishFile(string temporaryPath, string finalPath);

    void ReplaceFile(string temporaryPath, string finalPath);
}
