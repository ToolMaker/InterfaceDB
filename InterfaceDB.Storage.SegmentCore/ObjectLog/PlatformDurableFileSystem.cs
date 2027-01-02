// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;

/// <summary>Preserves the SegmentCore API for existing applications and file system implementations.</summary>
public sealed class PlatformDurableFileSystem : IDurableFileSystem, Files.Contracts.IDirectFileSystem
{
    public static PlatformDurableFileSystem Instance { get; } = new(DurableFileSystem.Instance);

    private readonly Files.Contracts.IDurableFileSystem _files;

    /// <summary>Adapts a shared, borrowed file system to the original SegmentCore options.</summary>
    public PlatformDurableFileSystem(Files.Contracts.IDurableFileSystem files)
        => _files = files ?? throw new ArgumentNullException(nameof(files));

    public Files.Contracts.IDirectFileWriter? TryOpenDirectWriter(SafeFileHandle file, string directory) =>
        (_files as Files.Contracts.IDirectFileSystem)?.TryOpenDirectWriter(file, directory);

    public StoreFileSystem InspectVolume(string directoryPath) => _files.InspectVolume(directoryPath);
    public CommitCapabilities GetCommitCapabilities(string path) => _files.GetCommitCapabilities(path);
    public void FlushData(SafeFileHandle file) => _files.FlushData(file);
    public string DirectoryFlushStrategy => _files.DirectoryFlushStrategy;
    public void FlushFile(SafeFileHandle handle) => _files.FlushFile(handle);
    public void FlushDirectory(string directoryPath) => _files.FlushDirectory(directoryPath);
    public void PublishFile(string temporaryPath, string finalPath)
        => _files.PublishFile(temporaryPath, finalPath);
    public void ReplaceFile(string temporaryPath, string finalPath)
        => _files.ReplaceFile(temporaryPath, finalPath);
}
