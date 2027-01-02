// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.ComponentModel;
using System.Runtime.InteropServices;
using InterfaceDB.Engine.Storage.Files.Contracts;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.Files;

public sealed partial class DurableFileSystem : IDurableFileSystem
{
    public static DurableFileSystem Instance { get; } = new();

    StoreFileSystem IDurableFileSystem.InspectVolume(string directoryPath) => InspectVolume(directoryPath);

    private DurableFileSystem()
    {
    }

    internal static bool IsApple => OperatingSystem.IsMacOS() || OperatingSystem.IsIOS()
        || OperatingSystem.IsMacCatalyst() || OperatingSystem.IsTvOS();

    public string DirectoryFlushStrategy => IsApple
        ? "Apple file F_FULLFSYNC + fsync(directory), power-loss behavior unqualified"
        : OperatingSystem.IsWindows()
            ? "Windows file FlushFileBuffers + MoveFileEx(MOVEFILE_WRITE_THROUGH) publication"
            : HasDirectorySync ? "POSIX fsync(directory)" : "File flush only, directory flush unsupported";

    private static bool HasDirectorySync => OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()
        || OperatingSystem.IsFreeBSD() || IsApple;

    public void FlushFile(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (handle.IsInvalid) throw new ArgumentException("An open file handle is required.", nameof(handle));
        if (OperatingSystem.IsWindows())
        {
            // The general .NET helper tolerates access denied for read-only
            // handles. A commit has to observe the result of the actual barrier.
            if (!FlushFileBuffers(handle))
                throw new IOException("FlushFileBuffers failed.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        else if (IsApple) FlushApple(handle, FullSync);
        else if (HasDirectorySync)
        {
            // We only flush writable store files. EINVAL and EROFS are failures here.
            while (SyncFile(handle) != 0)
                CheckInterrupted("fsync", Marshal.GetLastPInvokeError());
        }
        else RandomAccess.FlushToDisk(handle);
    }

    // Use the same strict operation on every Darwin target. A successful ordinary
    // fsync cannot substitute for an unsupported or unsuccessful F_FULLFSYNC.
    internal static void FlushApple(SafeFileHandle file, Func<SafeFileHandle, int, int> sync)
    {
        const int fullSync = 51;
        while (sync(file, fullSync) is var error && error != 0)
            CheckInterrupted("F_FULLFSYNC", error);
    }

    private static int FullSync(SafeFileHandle handle, int command)
        => Fcntl(handle, command) == 0 ? 0 : Marshal.GetLastPInvokeError();

    private static void CheckInterrupted(string operation, int error)
    {
        const int interrupted = 4;
        if (error != interrupted) throw new IOException($"{operation} failed.", new Win32Exception(error));
    }

    // No media profile is qualified for data-only synchronization in production.
    public void FlushData(SafeFileHandle handle) => FlushFile(handle);

    public CommitCapabilities GetCommitCapabilities(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        return CommitCapabilities.None;
    }

    public void FlushDirectory(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        if (!HasDirectorySync) return;

        // A terminating slash requires a directory, without depending on the
        // target CPU's numerical O_DIRECTORY value.
        var path = Path.EndsInDirectorySeparator(directoryPath) ? directoryPath : directoryPath + "/";
        int descriptor;
        while ((descriptor = Open(path, 0)) < 0)
            CheckInterrupted($"open directory '{directoryPath}'", Marshal.GetLastPInvokeError());
        try
        {
            while (Fsync(descriptor) != 0)
                CheckInterrupted($"fsync directory '{directoryPath}'", Marshal.GetLastPInvokeError());
        }
        finally { _ = Close(descriptor); }
    }

    public void PublishFile(string temporaryPath, string finalPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(temporaryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(finalPath);
        if (OperatingSystem.IsWindows())
        {
            var error = WindowsFilePublication.Move(temporaryPath, finalPath, replace: false, Thread.Sleep);
            if (error != 0)
            {
                throw new IOException(
                    $"Unable to durably publish '{temporaryPath}' as '{finalPath}'.",
                    new Win32Exception(error));
            }

            return;
        }

        File.Move(temporaryPath, finalPath, overwrite: false);
        FlushDirectory(Path.GetDirectoryName(Path.GetFullPath(finalPath))!);
    }

    public void ReplaceFile(string temporaryPath, string finalPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(temporaryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(finalPath);
        if (OperatingSystem.IsWindows())
        {
            var error = WindowsFilePublication.Move(temporaryPath, finalPath, replace: true, Thread.Sleep);
            if (error != 0)
            {
                throw new IOException(
                    $"Unable to durably replace '{finalPath}' with '{temporaryPath}'.",
                    new Win32Exception(error));
            }

            return;
        }

        File.Move(temporaryPath, finalPath, overwrite: true);
        FlushDirectory(Path.GetDirectoryName(Path.GetFullPath(finalPath))!);
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(SafeFileHandle file);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int Fcntl(SafeFileHandle file, int command);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int SyncFile(SafeFileHandle file);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open(string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int descriptor);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int descriptor);
}
