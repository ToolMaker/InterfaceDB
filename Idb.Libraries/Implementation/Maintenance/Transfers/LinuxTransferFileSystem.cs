using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static Idb.Libraries.Implementation.Maintenance.Transfers.TransferFileSystem;

namespace Idb.Libraries.Implementation.Maintenance.Transfers;

internal sealed class LinuxTransferFileSystem : ITransferFileSystem
{
    private const int AtCwd = -100, AtEmptyPath = 0x1000, AtRemoveDir = 0x200;
    private const int PathOnly = 0x200000, CloseOnExec = 0x80000, ReadWrite = 2;
    private const int ExclusiveCreate = 0x40 | 0x80, Sync = 0x101000, NoReplace = 1;
    private const int Missing = 2, Exists = 17, NotDirectory = 20, LinkLoop = 40;
    private const uint OwnerDirectory = 0x1c0, OwnerFile = 0x180; // 0700 and 0600
    private static readonly bool Arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;
    private static readonly int NoFollow = Arm ? 0x8000 : 0x20000;
    private static readonly int DirectoryOnly = Arm ? 0x4000 : 0x10000;

    public TransferDirectory OpenDirectory(TransferDirectory? parent, string name, bool create, bool exclusive, bool privateContainer = false)
    {
        var fd = parent is null ? AtCwd : Descriptor(parent);
        var path = parent is null ? "/" : Path.Combine(parent.Path, Component(name));
        if (parent is null && name != "/") throw InvalidEntry(name);
        if (create && MkDirAt(fd, name, OwnerDirectory) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (exclusive || error != Exists) throw Failure(name, error);
        }

        var handle = Open(fd, name, DirectoryOnly | PathOnly | NoFollow);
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

    public SafeFileHandle OpenFile(TransferDirectory parent, string name, bool create, bool writeThrough)
    {
        var fd = Descriptor(parent);
        Component(name);
        if (create)
        {
            return Open(fd, name, ReadWrite | ExclusiveCreate | NoFollow | (writeThrough ? Sync : 0));
        }

        // Inspect without opening a device, FIFO or socket for I/O. Reopen only the
        // verified descriptor via procfs, never a second lookup of the source name.
        using var pinned = Open(fd, name, PathOnly | NoFollow);
        var expected = FileIdentity(pinned);
        var handle = Open(AtCwd, ProcPath(pinned), 0);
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
        if (RenameAt2(Descriptor(container), Path.GetFileName(payload.Path), Descriptor(parent),
                Component(target), NoReplace) != 0)
            throw Failure(target, Marshal.GetLastPInvokeError());
    }

    public void RemoveFile(TransferDirectory parent, string name, TransferIdentity identity)
    {
        using var pinned = Open(Descriptor(parent), Component(name), PathOnly | NoFollow);
        if (FileIdentity(pinned) == identity) _ = UnlinkAt(Descriptor(parent), name, 0);
    }

    public void RemoveDirectory(TransferDirectory parent, TransferDirectory directory)
    {
        VerifyDirectory(parent, directory);
        _ = UnlinkAt(Descriptor(parent), Path.GetFileName(directory.Path), AtRemoveDir);
    }

    private static int Descriptor(TransferDirectory directory) => directory.Handle!.DangerousGetHandle().ToInt32();
    private static string ProcPath(SafeFileHandle handle) => $"/proc/self/fd/{handle.DangerousGetHandle().ToInt32()}";

    private static SafeFileHandle Open(int fd, string name, int flags)
    {
        int result = OpenAt(fd, name, flags | CloseOnExec, OwnerFile);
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

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(int directory, string path, int flags, uint mode);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(SafeFileHandle file, string path, int flags, uint mask, out Stat value);
    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int MkDirAt(int directory, string name, uint mode);
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(int from, string name, int to, string target, uint flags);
    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int UnlinkAt(int parent, string name, int flags);
}
