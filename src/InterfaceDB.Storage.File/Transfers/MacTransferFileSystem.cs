// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static InterfaceDB.Engine.Storage.Files.Transfers.TransferFileSystem;

namespace InterfaceDB.Engine.Storage.Files.Transfers;

// Darwin has directory-relative transfer operations but no qualified file
// witness protocol here. Do not advertise IAnchorFileSystem for this adapter.
internal sealed class MacTransferFileSystem : ITransferFileSystem
{
    private const int ReadWrite = 2, NonBlocking = 4, Sync = 0x80, NoFollow = 0x100;
    private const int ExclusiveCreate = 0x200 | 0x800, DirectoryOnly = 0x100000, CloseOnExec = 0x1000000;
    private const int AtNoFollow = 0x20, AtRemoveDirectory = 0x80, RenameExclusive = 4;
    private const int Missing = 2, Exists = 17, NotDirectory = 20, LinkLoop = 62;
    private const uint OwnerDirectory = 0x1c0, OwnerFile = 0x180; // 0700 and 0600
    private static readonly bool Arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    public TransferDirectory OpenDirectory(TransferDirectory? parent, string name, bool create, bool exclusive, bool privateContainer = false)
    {
        if (parent is null && (name != "/" || create)) throw InvalidEntry(name);
        var path = parent is null ? "/" : Path.Combine(parent.Path, Component(name));
        if (create && MkdirAt(parent!.Handle!, name, OwnerDirectory) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (exclusive || error != Exists) throw Failure(name, error);
        }

        const int flags = DirectoryOnly | NoFollow | CloseOnExec;
        var fd = parent is null ? OpenRoot("/", flags) : OpenAt(parent.Handle!, name, flags);
        if (fd < 0) throw Failure(name, Marshal.GetLastPInvokeError());
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try { return new(path, handle, Identity(handle, directory: true), path); }
        catch { handle.Dispose(); throw; }
    }

    public void VerifyDirectory(TransferDirectory? parent, TransferDirectory directory)
    {
        if (parent is null) return;
        var name = Path.GetFileName(directory.Path);
        if (Entry(parent, name, directory: true) != directory.Identity) throw InvalidEntry(directory.Path);
    }

    public SafeFileHandle OpenFile(TransferDirectory parent, string name, bool create, bool writeThrough)
    {
        Component(name);
        var flags = NoFollow | CloseOnExec | (writeThrough ? Sync : 0);
        int fd;
        TransferIdentity expected = default;
        if (create)
        {
            flags |= ReadWrite | ExclusiveCreate;
            fd = Arm64
                ? CreateAtArm64(parent.Handle!, name, flags, 0, 0, 0, 0, 0, OwnerFile)
                : CreateAtX64(parent.Handle!, name, flags, OwnerFile);
        }
        else
        {
            // Reject special files before opening for I/O. Check the handle
            // against that identity as well as the tree's previous observation.
            expected = Entry(parent, name, directory: false);
            fd = OpenAt(parent.Handle!, name, flags | NonBlocking);
        }
        if (fd < 0) throw Failure(name, Marshal.GetLastPInvokeError());
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (create) return handle;
        try
        {
            if (FileIdentity(handle) != expected) throw InvalidEntry(name);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    public TransferIdentity FileIdentity(SafeFileHandle handle) => Identity(handle, directory: false);

    public void Publish(TransferDirectory container, TransferDirectory payload, TransferDirectory parent, string target)
    {
        VerifyDirectory(container, payload);
        if (RenameAt(container.Handle!, Path.GetFileName(payload.Path), parent.Handle!, Component(target), RenameExclusive) != 0)
            throw Failure(target, Marshal.GetLastPInvokeError());
    }

    public void RemoveFile(TransferDirectory parent, string name, TransferIdentity identity)
    {
        if (Entry(parent, Component(name), directory: false) == identity)
            _ = UnlinkAt(parent.Handle!, name, 0);
    }

    public void RemoveDirectory(TransferDirectory parent, TransferDirectory directory)
    {
        VerifyDirectory(parent, directory);
        _ = UnlinkAt(parent.Handle!, Path.GetFileName(directory.Path), AtRemoveDirectory);
    }

    private static TransferIdentity Entry(TransferDirectory parent, string name, bool directory)
    {
        Stat stat;
        var result = Arm64 ? StatAtArm64(parent.Handle!, name, out stat, AtNoFollow)
                           : StatAtX64(parent.Handle!, name, out stat, AtNoFollow);
        if (result != 0) throw Failure(name, Marshal.GetLastPInvokeError());
        return CheckedIdentity(in stat, directory, name);
    }

    private static TransferIdentity Identity(SafeFileHandle handle, bool directory)
    {
        Stat stat;
        var result = Arm64 ? StatArm64(handle, out stat) : StatX64(handle, out stat);
        if (result != 0) throw Failure("pinned entry", Marshal.GetLastPInvokeError());
        return CheckedIdentity(in stat, directory, "pinned entry");
    }

    private static TransferIdentity CheckedIdentity(in Stat stat, bool directory, string name)
    {
        if ((stat.Mode & 0xf000) != (directory ? 0x4000 : 0x8000)
            || stat.Links == 0 || !directory && stat.Links != 1)
            throw InvalidEntry(name);
        return new(stat.Device, stat.Inode, unchecked(stat.BirthSeconds * 1_000_000_000L + stat.BirthNanos));
    }

    private static Exception Failure(string name, int error) => error switch
    {
        Missing => new FileNotFoundException("Backup entry does not exist.", name),
        LinkLoop or NotDirectory => InvalidEntry(name),
        _ => new IOException($"Filesystem operation failed for '{name}'.", new Win32Exception(error))
    };

    // Darwin sys/stat.h, 64-bit inode layout. On Intel request the 64-bit
    // inode symbols explicitly. On Apple silicon that layout is the default.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct Stat
    {
        [FieldOffset(0)] public uint Device;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort Links;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(80)] public long BirthSeconds;
        [FieldOffset(88)] public long BirthNanos;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenRoot(string path, int flags);
    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(SafeFileHandle directory, string path, int flags);
    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int CreateAtX64(SafeFileHandle directory, string path, int flags, uint mode);
    // Darwin arm64 puts the first variadic argument (mode) in the first
    // stack slot. Reserve the unused argument registers x3 through x7.
    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int CreateAtArm64(SafeFileHandle directory, string path, int flags,
        nint x3, nint x4, nint x5, nint x6, nint x7, uint mode);
    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int StatArm64(SafeFileHandle file, out Stat stat);
    [DllImport("libc", EntryPoint = "fstat64", SetLastError = true)]
    private static extern int StatX64(SafeFileHandle file, out Stat stat);
    [DllImport("libc", EntryPoint = "fstatat", SetLastError = true)]
    private static extern int StatAtArm64(SafeFileHandle directory, string path, out Stat stat, int flags);
    [DllImport("libc", EntryPoint = "fstatat64", SetLastError = true)]
    private static extern int StatAtX64(SafeFileHandle directory, string path, out Stat stat, int flags);
    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int MkdirAt(SafeFileHandle directory, string path, uint mode);
    [DllImport("libc", EntryPoint = "renameatx_np", SetLastError = true)]
    private static extern int RenameAt(SafeFileHandle from, string name, SafeFileHandle to, string target, uint flags);
    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int UnlinkAt(SafeFileHandle directory, string name, int flags);
}
