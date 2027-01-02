// Copyright (c) 2026 Ernie Gunning. All rights reserved.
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

internal sealed class LinuxTransferFileSystem : ITransferFileSystem, IAnchorFileSystem
{
    private const int AtEmptyPath = 0x1000, AtRemoveDir = 0x200;
    private const int PathOnly = 0x200000, CloseOnExec = 0x80000, ReadWrite = 2;
    private const int ExclusiveCreate = 0x40 | 0x80, Sync = 0x101000, NoReplace = 1;
    private const int Missing = 2, Interrupted = 4, WouldBlock = 11, Exists = 17, NotDirectory = 20, LinkLoop = 40;
    private const int Shared = 1, Exclusive = 2, Nonblocking = 4;
    private const uint OwnerDirectory = 0x1c0, OwnerFile = 0x180; // 0700 and 0600
    private static readonly bool Arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;
    private static readonly int NoFollow = Arm ? 0x8000 : 0x20000;
    private static readonly int DirectoryOnly = Arm ? 0x4000 : 0x10000;

    public TransferDirectory OpenDirectory(TransferDirectory? parent, string name, bool create, bool exclusive, bool privateContainer = false)
    {
        var path = parent is null ? "/" : Path.Combine(parent.Path, Component(name));
        if (parent is null && (name != "/" || create)) throw InvalidEntry(name);
        if (create && MkDirAt(parent!.Handle!, name, OwnerDirectory) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (exclusive || error != Exists) throw Failure(name, error);
        }

        var handle = Open(parent?.Handle, name, DirectoryOnly | PathOnly | NoFollow);
        try
        {
            var identity = Identity(handle, directory: true);
            return new(path, handle, identity, ProcPath(handle));
        }
        catch { handle.Dispose(); throw; }
    }

    public void VerifyDirectory(TransferDirectory? parent, TransferDirectory directory)
    {
        if (parent is null) return;
        using var reopened = OpenDirectory(parent, Path.GetFileName(directory.Path), false, false);
        if (reopened.Identity != directory.Identity) throw InvalidEntry(directory.Path);
    }

    public SafeFileHandle OpenFile(TransferDirectory parent, string name, bool create, bool writeThrough) =>
        OpenRegular(parent, name, create, write: create, writeThrough);

    public SafeFileHandle? TryOpenAnchor(TransferDirectory parent, string name, AnchorAccess access)
    {
        var write = access != AnchorAccess.Verify;
        var handle = OpenRegular(parent, name, access == AnchorAccess.Create, write, writeThrough: write);
        // A native descriptor wrapped in FileStream does not acquire FileShare
        // locks. Hold flock on this open file description until the last close.
        while (Flock(handle, (write ? Exclusive : Shared) | Nonblocking) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == Interrupted) continue;
            handle.Dispose();
            if (error == WouldBlock && access != AnchorAccess.Create) return null;
            throw Failure(name, error);
        }
        return handle;
    }

    private SafeFileHandle OpenRegular(TransferDirectory parent, string name, bool create, bool write, bool writeThrough)
    {
        var fd = parent.Handle!;
        Component(name);
        if (create)
        {
            return Open(fd, name, ReadWrite | ExclusiveCreate | NoFollow | (writeThrough ? Sync : 0));
        }

        // Inspect without opening a device, FIFO or socket for I/O. Reopen only the
        // verified descriptor via procfs, never a second lookup of the source name.
        using var pinned = Open(fd, name, PathOnly | NoFollow);
        var expected = FileIdentity(pinned);
        var handle = Open(null, ProcPath(pinned), (write ? ReadWrite : 0) | (writeThrough ? Sync : 0));
        GC.KeepAlive(pinned);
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
        // The rename source lives under a private 0700 container. Both sides
        // remain bound even if another process replaces the external parent.
        VerifyDirectory(container, payload);
        if (RenameAt2(container.Handle!, Path.GetFileName(payload.Path), parent.Handle!,
                Component(target), NoReplace) != 0)
            throw Failure(target, Marshal.GetLastPInvokeError());
    }

    public void RemoveFile(TransferDirectory parent, string name, TransferIdentity identity)
    {
        using var pinned = Open(parent.Handle!, Component(name), PathOnly | NoFollow);
        if (FileIdentity(pinned) == identity) _ = UnlinkAt(parent.Handle!, name, 0);
    }

    public void RemoveDirectory(TransferDirectory parent, TransferDirectory directory)
    {
        VerifyDirectory(parent, directory);
        _ = UnlinkAt(parent.Handle!, Path.GetFileName(directory.Path), AtRemoveDir);
    }

    private static string ProcPath(SafeFileHandle handle) => $"/proc/self/fd/{handle.DangerousGetHandle().ToInt32()}";

    private static SafeFileHandle Open(SafeFileHandle? directory, string name, int flags)
    {
        var result = directory is null
            ? OpenAbsolute(name, flags | CloseOnExec)
            : OpenAt(directory, name, flags | CloseOnExec, OwnerFile);
        if (result < 0) throw Failure(name, Marshal.GetLastPInvokeError());
        return new SafeFileHandle((nint)result, ownsHandle: true);
    }

    private static Exception Failure(string name, int error) => error switch
    {
        Missing => new FileNotFoundException("Backup entry does not exist.", name),
        LinkLoop or NotDirectory => InvalidEntry(name),
        _ => new IOException($"Filesystem operation failed for '{name}'.", new Win32Exception(error))
    };

    private static TransferIdentity Identity(SafeFileHandle handle, bool directory)
    {
        const uint required = 0x105; // STATX_TYPE | STATX_NLINK | STATX_INO
        if (Statx(handle, "", AtEmptyPath, required | 0x800, out var stat) != 0)
            throw Failure("pinned entry", Marshal.GetLastPInvokeError());
        if ((stat.Mask & required) != required || (stat.Mode & 0xf000) != (directory ? 0x4000 : 0x8000)
            || !directory && stat.Links != 1 || stat.Links == 0)
            throw InvalidEntry("pinned entry");
        return new(((ulong)stat.Major << 32) | stat.Minor, stat.Inode,
            unchecked(stat.BirthSeconds * 1_000_000_000L + stat.BirthNanos));
    }

    // Linux's fixed-width statx ABI is the same for 32-bit and 64-bit callers.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Stat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(80)] public long BirthSeconds;
        [FieldOffset(88)] public uint BirthNanos;
        [FieldOffset(136)] public uint Major;
        [FieldOffset(140)] public uint Minor;
    }

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle file, int operation);
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenAbsolute(string path, int flags);
    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(SafeFileHandle directory, string path, int flags, uint mode);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(SafeFileHandle file, string path, int flags, uint mask, out Stat value);
    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int MkDirAt(SafeFileHandle directory, string name, uint mode);
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(SafeFileHandle from, string name, SafeFileHandle to, string target, uint flags);
    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int UnlinkAt(SafeFileHandle parent, string name, int flags);
}
