// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using Microsoft.Win32.SafeHandles;
using static InterfaceDB.Engine.Storage.Files.Transfers.TransferFileSystem;

namespace InterfaceDB.Engine.Storage.Files.Transfers;

// Retain path checks for platforms without a qualified native adapter. These
// platforms require exclusive control of the entire tree during a transfer.
internal sealed class PortableTransferFileSystem : ITransferFileSystem
{
    public TransferDirectory OpenDirectory(TransferDirectory? parent, string name, bool create, bool exclusive, bool privateContainer = false)
    {
        var path = parent is null ? name : Path.Combine(parent.Path, Component(name));
        if (exclusive && (Directory.Exists(path) || File.Exists(path)))
            throw new IOException("Staging path already exists.");
        if (create) Directory.CreateDirectory(path);
        Validate(path, directory: true);
        return new(path, null, default, path);
    }

    public void VerifyDirectory(TransferDirectory? parent, TransferDirectory directory) =>
        Validate(directory.Path, directory: true);

    public SafeFileHandle OpenFile(TransferDirectory parent, string name, bool create, bool writeThrough)
    {
        Validate(parent.Path, directory: true);
        var path = Path.Combine(parent.Path, Component(name));
        if (!create) Validate(path, directory: false);
        var handle = File.OpenHandle(path, create ? FileMode.CreateNew : FileMode.Open,
            create ? FileAccess.ReadWrite : FileAccess.Read, create ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete,
            writeThrough ? FileOptions.WriteThrough : FileOptions.None);
        try { Validate(path, directory: false); return handle; }
        catch { handle.Dispose(); throw; }
    }

    public TransferIdentity FileIdentity(SafeFileHandle handle) => default;

    public void Publish(TransferDirectory container, TransferDirectory payload, TransferDirectory parent, string target)
    {
        Validate(parent.Path, directory: true);
        Validate(container.Path, directory: true);
        Validate(payload.Path, directory: true);
        Directory.Move(payload.Path, Path.Combine(parent.Path, Component(target)));
    }

    public void RemoveFile(TransferDirectory parent, string name, TransferIdentity identity)
    {
        var path = Path.Combine(parent.Path, Component(name));
        Validate(parent.Path, directory: true);
        Validate(path, directory: false);
        File.Delete(path);
    }

    public void RemoveDirectory(TransferDirectory parent, TransferDirectory directory)
    {
        Validate(parent.Path, directory: true);
        Validate(directory.Path, directory: true);
        Directory.Delete(directory.Path, recursive: false);
    }

    private static void Validate(string path, bool directory)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
            || attributes.HasFlag(FileAttributes.Directory) != directory)
            throw InvalidEntry(path);
    }
}
