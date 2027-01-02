// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.Files;

public sealed partial class DurableFileSystem
{
    /// <summary>Describe the mount containing this directory. This is a diagnostic, never proof of durability.</summary>
    public static StoreFileSystem InspectVolume(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        try
        {
            var directory = Path.GetFullPath(directoryPath);
            if (!Directory.Exists(directory)) return StoreFileSystem.Unknown;
            if (OperatingSystem.IsWindows()) return WindowsVolume(directory);
            // On Unix DriveInfo issues statfs at this path. A child mount, symlink or
            // container bind can be entirely unrelated to the root file system.
            var drive = new DriveInfo(directory);
            return Describe(drive.DriveType, drive.DriveFormat);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or EntryPointNotFoundException or DllNotFoundException)
        {
            return StoreFileSystem.Unknown;
        }
    }

    internal static StoreFileSystem Describe(DriveType type, string format)
    {
        if (type == DriveType.Network) return StoreFileSystem.Network;
        if (type == DriveType.Removable) return StoreFileSystem.Removable;
        if (type == DriveType.Ram) return StoreFileSystem.Memory;
        if (type != DriveType.Fixed) return StoreFileSystem.Unknown;
        return format.ToUpperInvariant() switch
        {
            "NTFS" => StoreFileSystem.Ntfs,
            "REFS" => StoreFileSystem.Refs,
            "FAT" or "FAT32" or "MSDOS" or "VFAT" => StoreFileSystem.Fat,
            "EXFAT" => StoreFileSystem.ExFat,
            "EXT4" => StoreFileSystem.Ext4,
            "XFS" => StoreFileSystem.Xfs,
            "BTRFS" => StoreFileSystem.Btrfs,
            "ZFS" => StoreFileSystem.Zfs,
            "APFS" => StoreFileSystem.Apfs,
            "HFS" or "HFS+" => StoreFileSystem.Hfs,
            "F2FS" => StoreFileSystem.F2fs,
            "OVERLAY" or "OVERLAYFS" => StoreFileSystem.Overlay,
            "NFS" or "NFS4" or "SMB" or "SMB2" or "CIFS" or "9P" or "V9FS" => StoreFileSystem.Network,
            "TMPFS" or "RAMFS" => StoreFileSystem.Memory,
            _ => StoreFileSystem.Unknown
        };
    }

    private static StoreFileSystem WindowsVolume(string directory)
    {
        // Resolve a mounted folder or junction using its directory handle, not C:\.
        const uint openExisting = 3, backupSemantics = 0x02000000;
        using var handle = CreateFileW(directory, 0, FileShare.ReadWrite | FileShare.Delete,
            0, openExisting, backupSemantics, 0);
        if (handle.IsInvalid) return StoreFileSystem.Unknown;
        var path = new StringBuilder(512);
        var length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, 0);
        if (length >= path.Capacity && length <= 32_768)
        {
            path.EnsureCapacity((int)length + 1);
            length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, 0);
        }
        if (length == 0 || length >= path.Capacity) return StoreFileSystem.Unknown;
        var resolved = path.ToString();
        if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return StoreFileSystem.Network;
        var root = new StringBuilder(path.Capacity + 2);
        if (!GetVolumePathNameW(resolved, root, (uint)root.Capacity)) return StoreFileSystem.Unknown;
        var type = GetDriveTypeW(root.ToString());
        if (type != DriveType.Fixed) return Describe(type, "");
        var format = new StringBuilder(64);
        return GetVolumeInformationByHandleW(handle, null, 0, out _, out _, out _, format, (uint)format.Capacity)
            ? Describe(type, format.ToString()) : StoreFileSystem.Unknown;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, nint attributes,
        uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint size, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetVolumePathNameW(string path, StringBuilder volume, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern DriveType GetDriveTypeW(string root);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, StringBuilder? volumeName,
        uint nameSize, out uint serial, out uint maxComponent, out uint flags, StringBuilder format, uint formatSize);
}
