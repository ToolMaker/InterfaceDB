// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.InteropServices;
using InterfaceDB.Engine.Storage.Files.Contracts;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.Files;

public sealed partial class DurableFileSystem : IDirectFileSystem
{
    // Direct I/O changes the route to the device. It does not guarantee stable storage.
    // Reopen the same file object. Never resolve the user-provided file name a second time.
    public IDirectFileWriter? TryOpenDirectWriter(SafeFileHandle file, string directory)
    {
        ArgumentNullException.ThrowIfNull(file);
        var volume = InspectVolume(directory);
        if (OperatingSystem.IsWindows() && volume == StoreFileSystem.Ntfs)
        {
            if (!GetFileInformationByHandleEx(file, 16, out StorageInfo info, 28) ||
                !Supports(info.Logical) || !Supports(info.Physical) || !Supports(info.Performance)) return null;
            // A share conflict leaves the original handle and its sharing mode intact.
            const uint readWrite = 0xc0000000, noBuffering = 0x20000000;
            var target = ReOpenFile(file, readWrite, FileShare.Read, noBuffering);
            if (!target.IsInvalid) return new AlignedWriter(target);
            target.Dispose();
            return null;
        }

        if (!OperatingSystem.IsLinux() || volume is not (StoreFileSystem.Ext4 or StoreFileSystem.Xfs)
            || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64)
            || Environment.SystemPageSize != AlignedWriter.Page) return null;
        bool retained = false;
        try
        {
            file.DangerousAddRef(ref retained);
            // Linux O_CLOEXEC | O_DIRECT | O_WRONLY. Open only through the retained descriptor.
            // Linux arm64 and x64 assign different values to O_DIRECT.
            int direct = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x10000 : 0x4000;
            int fd = Open("/proc/self/fd/" + file.DangerousGetHandle().ToInt64().ToString(
                System.Globalization.CultureInfo.InvariantCulture), 0x80000 | direct | 1);
            if (fd < 0) return null;
            var target = new SafeFileHandle(fd, ownsHandle: true);
            try
            {
                // statx(AT_EMPTY_PATH, STATX_DIOALIGN). The alignment result is optional.
                // On these mounts an accepted O_DIRECT open supports page-size multiples
                // on older kernels, too. Reject an explicit incompatibility.
                if (Statx(target, "", 0x1000, 0x2000, out var attributes) == 0 &&
                    (attributes.Mask & 0x2000) != 0 &&
                    (!Supports(attributes.Memory) || !Supports(attributes.Offset)))
                {
                    target.Dispose();
                    return null;
                }
                return new AlignedWriter(target);
            }
            catch (EntryPointNotFoundException) { target.Dispose(); return null; }
            catch { target.Dispose(); throw; }
        }
        finally { if (retained) file.DangerousRelease(); }

        static bool Supports(uint bytes) => bytes != 0 && AlignedWriter.Page % bytes == 0;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxAlignment
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(152)] public uint Memory;
        [FieldOffset(156)] public uint Offset;
    }

    [StructLayout(LayoutKind.Explicit, Size = 28)]
    private struct StorageInfo
    {
        [FieldOffset(0)] public uint Logical;
        [FieldOffset(4)] public uint Physical;
        [FieldOffset(8)] public uint Performance;
    }

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(SafeFileHandle descriptor, string path, int flags, uint mask,
        out StatxAlignment result);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeFileHandle ReOpenFile(SafeFileHandle source, uint access, FileShare share, uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
        out StorageInfo storage, int size);

    private sealed class AlignedWriter(SafeFileHandle handle) : IDirectFileWriter
    {
        internal const int Page = 4096;
        private const int Window = 64 * 1024;
        private byte[]? _buffer;
        private int _first;
        public SafeFileHandle Handle { get; } = handle;
        public int Alignment => Page;

        // One bounded, reusable aligned staging area per active append handle.
        // The engine has already taken its append gate before calling Write.
        public void Write(ReadOnlySpan<byte> bytes, long offset)
        {
            if (offset < 0 || ((offset | (uint)bytes.Length) & (Page - 1)) != 0)
                throw new ArgumentException("Direct writes require whole aligned pages.");
            if (_buffer is null)
            {
                _buffer = GC.AllocateUninitializedArray<byte>(Window + Page - 1, pinned: true);
                _first = (int)(-Marshal.UnsafeAddrOfPinnedArrayElement(_buffer, 0).ToInt64() & (Page - 1));
            }
            while (!bytes.IsEmpty)
            {
                int length = Math.Min(bytes.Length, Window);
                var part = _buffer.AsSpan(_first, length);
                bytes[..length].CopyTo(part);
                RandomAccess.Write(Handle, part, offset);
                bytes = bytes[length..];
                offset += length;
            }
        }

        public void Dispose()
        {
            Handle.Dispose();
            _buffer = null;
        }
    }
}
