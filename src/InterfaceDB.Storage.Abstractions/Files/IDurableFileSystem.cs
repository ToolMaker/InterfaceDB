using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.Files.Contracts;

/// <summary>Flush and publish operations used by the append-only storage engines.</summary>
public interface IDurableFileSystem
{
    string DirectoryFlushStrategy { get; }

    void FlushFile(SafeFileHandle handle);

    void FlushDirectory(string directoryPath);

    void PublishFile(string temporaryPath, string finalPath);

    void ReplaceFile(string temporaryPath, string finalPath);
}
