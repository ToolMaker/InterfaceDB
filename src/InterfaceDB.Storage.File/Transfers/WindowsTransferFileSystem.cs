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

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class WindowsTransferFileSystem : ITransferFileSystem, IAnchorFileSystem
{
    private const uint Delete = 0x10000, ReadAttributes = 0x80, Traverse = 0x20, Synchronize = 0x100000;
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    private const uint DirectoryFile = 1, WriteThrough = 2, Synchronous = 0x20, NonDirectory = 0x40;
    private const uint ReparsePoint = 0x200000, BackupSemantics = 0x2000000;
    private const uint Open = 1, Create = 2, OpenIf = 3;
    private const int RenameInformation = 10, DispositionInformation = 13;

    internal static long AvailableBytes(string path)
    {
        if (!GetDiskFreeSpaceEx(path, out var available, 0, 0)) throw Failure(path, Marshal.GetLastPInvokeError());
        return checked((long)available);
    }

    public TransferDirectory OpenDirectory(TransferDirectory? parent, string name, bool create, bool exclusive, bool privateContainer = false)
    {
        // Only the volume or UNC share root is opened by absolute name. Retain each
        // ancestor without FILE_SHARE_DELETE and resolve each child against its handle.
        var access = ReadAttributes | Traverse | Synchronize | (exclusive ? Delete : 0);
        var path = parent is null ? name : Path.Combine(parent.Path, Component(name));
        SafeFileHandle handle;
        if (parent is null)
        {
            if (!Path.IsPathFullyQualified(path) || Path.GetPathRoot(path) != path
                || path.StartsWith(@"\\.\", StringComparison.Ordinal))
                throw InvalidEntry(path);
            handle = OpenRoot(path, access, FileShare.ReadWrite, 0, 3, BackupSemantics | ReparsePoint, 0);
            if (handle.IsInvalid) throw Failure(name, Marshal.GetLastPInvokeError());
        }
        else
        {
            handle = OpenChild(parent, name, access, FileShare.ReadWrite,
                exclusive ? Create : create ? OpenIf : Open, DirectoryFile, privateDirectory: privateContainer);
        }
        try { return new(path, handle, Identity(handle, directory: true), path, canDelete: exclusive); }
        catch { handle.Dispose(); throw; }
    }

    public void VerifyDirectory(TransferDirectory? parent, TransferDirectory directory)
    {
        if (Identity(directory.Handle!, directory: true) != directory.Identity) throw InvalidEntry(directory.Path);
    }

    public SafeFileHandle OpenFile(TransferDirectory parent, string name, bool create, bool writeThrough)
    {
        var handle = OpenChild(parent, name, GenericRead | (create ? GenericWrite : 0),
            create ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete,
            create ? Create : Open, (create ? NonDirectory : 0) | (writeThrough ? WriteThrough : 0));
        try { _ = FileIdentity(handle); return handle; }
        catch { handle.Dispose(); throw; }
    }

    // The path has already been split and validated as ordinary components.
    // Windows can reject reparses anywhere below the pinned volume in the
    // same kernel lookup. Keep the parent handle open without delete sharing.
    public TransferDirectory OpenAnchorParent(TransferDirectory volume, string[] components)
    {
        var name = string.Join(Path.DirectorySeparatorChar, components);
        var path = Path.Combine(volume.Path, name);
        var handle = OpenRelative(volume, name, ReadAttributes | Traverse, FileShare.ReadWrite,
            Open, DirectoryFile, privateDirectory: false, noReparse: true);
        try { return new(path, handle, Identity(handle, directory: true), path); }
        catch { handle.Dispose(); throw; }
    }

    public SafeFileHandle? TryOpenAnchor(TransferDirectory parent, string name, AnchorAccess access)
    {
        var write = access != AnchorAccess.Verify;
        try
        {
            return OpenChild(parent, name, GenericRead | (write ? GenericWrite : 0),
                write ? FileShare.None : FileShare.Read, access == AnchorAccess.Create ? Create : Open,
                NonDirectory | (write ? WriteThrough : 0));
        }
        catch (IOException error) when (error.InnerException is Win32Exception { NativeErrorCode: 32 })
        {
            return null; // ERROR_SHARING_VIOLATION
        }
    }

    public TransferIdentity FileIdentity(SafeFileHandle handle) => Identity(handle, directory: false);

    public void Publish(TransferDirectory container, TransferDirectory payload, TransferDirectory parent, string target)
    {
        Component(target);
        var name = System.Text.Encoding.Unicode.GetBytes(target);
        // FILE_RENAME_INFORMATION: no replace, aligned HANDLE, ULONG byte count, WCHAR[].
        int nameOffset = IntPtr.Size * 2 + 4;
        int size = checked(nameOffset + name.Length + sizeof(char));
        var info = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteIntPtr(info, 0);
            Marshal.WriteIntPtr(info, IntPtr.Size, parent.Handle!.DangerousGetHandle());
            Marshal.WriteInt32(info, IntPtr.Size * 2, name.Length);
            Marshal.Copy(name, 0, info + nameOffset, name.Length);
            Marshal.WriteInt16(info, nameOffset + name.Length, 0);
            int status = SetInfo(payload.Handle!, out _, info, size, RenameInformation);
            GC.KeepAlive(parent);
            if (status < 0) throw Failure(target, ErrorCode(status));
        }
        finally { Marshal.FreeHGlobal(info); }
    }

    public void RemoveFile(TransferDirectory parent, string name, TransferIdentity identity)
    {
        using var handle = OpenChild(parent, name, ReadAttributes | Delete,
            FileShare.ReadWrite, Open, NonDirectory);
        if (FileIdentity(handle) == identity) DeleteByHandle(handle);
    }

    public void RemoveDirectory(TransferDirectory parent, TransferDirectory directory)
    {
        VerifyDirectory(parent, directory);
        if (directory.CanDelete)
        {
            DeleteByHandle(directory.Handle!);
            return;
        }
        // A re-opened directory may only have traverse rights. Close our
        // non-delete-sharing reference and recheck the identity on a delete handle.
        directory.Dispose();
        using var handle = OpenChild(parent, Path.GetFileName(directory.Path),
            Delete | ReadAttributes, FileShare.ReadWrite, Open, DirectoryFile);
        if (Identity(handle, directory: true) == directory.Identity) DeleteByHandle(handle);
    }

    private static void DeleteByHandle(SafeFileHandle handle)
    {
        // Never recurse if any unknown entries remain.
        var info = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.WriteByte(info, 1);
            _ = SetInfo(handle, out _, info, 1, DispositionInformation);
        }
        finally { Marshal.FreeHGlobal(info); }
    }

    private static TransferIdentity Identity(SafeFileHandle handle, bool directory)
    {
        if (!GetInformation(handle, out var info)) throw Failure("pinned entry", Marshal.GetLastPInvokeError());
        if (GetFileType(handle) != 1 || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
            || info.Attributes.HasFlag(FileAttributes.Directory) != directory || !directory && info.Links != 1)
            throw InvalidEntry("pinned entry");
        return new(info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow, info.Created.ToLong());
    }

    private static SafeFileHandle OpenChild(
        TransferDirectory parent, string name, uint access, FileShare share, uint creation, uint options,
        bool privateDirectory = false) =>
        OpenRelative(parent, Component(name), access, share, creation, options, privateDirectory, noReparse: false);

    private static SafeFileHandle OpenRelative(
        TransferDirectory parent, string name, uint access, FileShare share, uint creation, uint options,
        bool privateDirectory, bool noReparse)
    {
        var length = checked((ushort)(name.Length * sizeof(char)));
        var buffer = Marshal.StringToHGlobalUni(name);
        var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        nint descriptor = 0;
        try
        {
            Marshal.StructureToPtr(new UnicodeString(length, length, buffer), unicode, false);
            if (privateDirectory)
            {
                // Create the container with a protected DACL. ACL inheritance from
                // a shared drop directory must not open a verification race.
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                var sid = identity.User?.Value ?? throw new UnauthorizedAccessException("Missing Windows user SID.");
                if (!ConvertDescriptor($"D:P(A;OICI;FA;;;{sid})(A;OICI;FA;;;SY)", 1, out descriptor, out _))
                    throw Failure(name, Marshal.GetLastPInvokeError());
            }
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent.Handle!.DangerousGetHandle(),
                ObjectName = unicode,
                SecurityDescriptor = descriptor,
                Attributes = 0x40u | (noReparse ? 0x1000u : 0) // OBJ_CASE_INSENSITIVE | OBJ_DONT_REPARSE
            };
            var status = CreateFile(out var handle, access | Synchronize, ref attributes, out _, 0,
                FileAttributes.Normal, share, creation, options | Synchronous | ReparsePoint, 0, 0);
            GC.KeepAlive(parent);
            if (status < 0)
            {
                handle?.Dispose();
                throw Failure(name, ErrorCode(status));
            }
            return handle;
        }
        finally
        {
            if (descriptor != 0) _ = LocalFree(descriptor);
            Marshal.FreeHGlobal(unicode);
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static Exception Failure(string name, int error) => error switch
    {
        2 or 3 => new FileNotFoundException("Backup entry does not exist.", name),
        267 or 1920 or 4392 or 4393 or 4395 => InvalidEntry(name),
        _ => new IOException($"Filesystem operation failed for '{name}'.", new Win32Exception(error))
    };

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct UnicodeString(ushort Length, ushort MaximumLength, nint Buffer);
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public nint RootDirectory, ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor, SecurityQualityOfService;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { public nint Status, Information; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Time
    {
        public uint Low, High;
        public readonly long ToLong() => ((long)High << 32) | Low;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public FileAttributes Attributes;
        public Time Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW",
        CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertDescriptor(string security, uint revision, out nint descriptor, out uint length);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, nint total, nint free);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenRoot(string path, uint access, FileShare share,
        nint attributes, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    private static extern bool GetInformation(SafeFileHandle handle, out FileInformation information);
    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("ntdll.dll", EntryPoint = "NtCreateFile")]
    private static extern int CreateFile(out SafeFileHandle file, uint access, ref ObjectAttributes attributes,
        out IoStatus status, nint size, FileAttributes flags, FileShare share, uint disposition,
        uint options, nint ea, uint eaLength);
    [DllImport("ntdll.dll", EntryPoint = "NtSetInformationFile")]
    private static extern int SetInfo(SafeFileHandle file, out IoStatus status, nint buffer, int length, int infoClass);
    [DllImport("ntdll.dll", EntryPoint = "RtlNtStatusToDosError")]
    private static extern int ErrorCode(int status);
}
