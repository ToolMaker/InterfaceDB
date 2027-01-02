// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files.Contracts;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.Files;

/// <summary>One publisher owns the pending directory barriers for this instance.</summary>
public sealed class PlatformFilePublication : IFilePublication
{
    public static PlatformFilePublication Instance { get; } = new();
    private readonly FilePublisher _publisher;
    private readonly IDurableFileSystem _files;

    public PlatformFilePublication() : this(DurableFileSystem.Instance) { }

    public PlatformFilePublication(IDurableFileSystem files)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _publisher = new(files);
    }

    public IDurableFileSystem FileSystem => _files;
    public void FlushFile(SafeFileHandle file) => _files.FlushFile(file);

    public void EnsureDirectory(string directoryPath) => _publisher.EnsureDirectory(directoryPath);
    public void Replace(string stagedPath, string destinationPath) => _publisher.Replace(stagedPath, destinationPath);
    public void Delete(string path) => _publisher.Delete(path);
    public void FlushDirectory(string directoryPath) => _publisher.FlushDirectory(directoryPath);
}
