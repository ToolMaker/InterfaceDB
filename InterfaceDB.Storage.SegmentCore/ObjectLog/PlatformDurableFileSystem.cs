using InterfaceDB.Engine.Storage.Files;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;

/// <summary>Preserves the SegmentCore API for existing applications and file system implementations.</summary>
public sealed class PlatformDurableFileSystem : IDurableFileSystem
{
    public static PlatformDurableFileSystem Instance { get; } = new();

    private PlatformDurableFileSystem() { }

    public string DirectoryFlushStrategy => DurableFileSystem.Instance.DirectoryFlushStrategy;
    public void FlushFile(SafeFileHandle handle) => DurableFileSystem.Instance.FlushFile(handle);
    public void FlushDirectory(string directoryPath) => DurableFileSystem.Instance.FlushDirectory(directoryPath);
    public void PublishFile(string temporaryPath, string finalPath)
        => DurableFileSystem.Instance.PublishFile(temporaryPath, finalPath);
    public void ReplaceFile(string temporaryPath, string finalPath)
        => DurableFileSystem.Instance.ReplaceFile(temporaryPath, finalPath);
}
