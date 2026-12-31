using System.ComponentModel;
using System.Runtime.InteropServices;
using InterfaceDB.Engine.Storage.Files.Contracts;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.Files;

public sealed class DurableFileSystem : IDurableFileSystem
{
    private const int OpenReadOnly = 0;
    private const int OpenDirectoryLinux = 0x10000;

    public static DurableFileSystem Instance { get; } = new();

    private DurableFileSystem()
    {
    }

    public string DirectoryFlushStrategy => OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()
        ? "POSIX fsync(directory)"
        : OperatingSystem.IsWindows()
            ? "Windows file FlushFileBuffers + MoveFileEx(MOVEFILE_WRITE_THROUGH) publication"
            : OperatingSystem.IsMacOS() || OperatingSystem.IsIOS()
                ? "Apple file fsync + atomic move; directory barrier unqualified"
                : "File flush only; directory flush unsupported by Phase 0";

    public void FlushFile(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        RandomAccess.FlushToDisk(handle);
    }

    public void FlushDirectory(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
        {
            return;
        }

        var descriptor = Open(directoryPath, OpenReadOnly | OpenDirectoryLinux);
        if (descriptor < 0)
        {
            throw new IOException(
                $"Unable to open directory '{directoryPath}' for a durability flush.",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        try
        {
            if (Fsync(descriptor) != 0)
            {
                throw new IOException(
                    $"Unable to flush directory '{directoryPath}' to durable storage.",
                    new Win32Exception(Marshal.GetLastPInvokeError()));
            }
        }
        finally
        {
            _ = Close(descriptor);
        }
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

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open(string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int descriptor);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int descriptor);
}
