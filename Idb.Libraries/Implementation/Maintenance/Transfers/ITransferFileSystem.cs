using Microsoft.Win32.SafeHandles;

namespace Idb.Libraries.Implementation.Maintenance.Transfers;

// A transfer owns directory handles until publication or cleanup. Names below each
// handle are single components, never untrusted paths passed to a native operation.
internal readonly record struct TransferIdentity(ulong Volume, ulong File, long Created = 0);

internal sealed class TransferDirectory(
    string path, SafeFileHandle? handle, TransferIdentity identity, string accessPath, bool canDelete = false) : IDisposable
{
    public string Path { get; } = path;
    public SafeFileHandle? Handle { get; } = handle;
    public TransferIdentity Identity { get; } = identity;
    public string AccessPath { get; } = accessPath;
    public bool CanDelete { get; } = canDelete;
    public void Dispose() => Handle?.Dispose();
}

internal interface ITransferFileSystem
{
    TransferDirectory OpenDirectory(TransferDirectory? parent, string name, bool create, bool exclusive, bool privateContainer = false);
    void VerifyDirectory(TransferDirectory? parent, TransferDirectory directory);
    SafeFileHandle OpenFile(TransferDirectory parent, string name, bool create, bool writeThrough);
    TransferIdentity FileIdentity(SafeFileHandle handle);
    void Publish(TransferDirectory container, TransferDirectory payload, TransferDirectory parent, string target);
    void RemoveFile(TransferDirectory parent, string name, TransferIdentity identity);
    void RemoveDirectory(TransferDirectory parent, TransferDirectory directory);
}

internal static class TransferFileSystem
{
    public static ITransferFileSystem Current { get; } =
        OperatingSystem.IsWindows() ? new WindowsTransferFileSystem() :
        OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid() ? new LinuxTransferFileSystem() :
        new PortableTransferFileSystem();

    public static string Component(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".."
            || name.IndexOfAny(['/', '\\', '\0']) >= 0
            || OperatingSystem.IsWindows() && (name.Contains(':') || name.EndsWith('.') || name.EndsWith(' ')))
            throw new InvalidDataException("Invalid backup path component.");
        return name;
    }

    public static InvalidDataException InvalidEntry(string name) =>
        new($"Backup entry '{name}' must be an ordinary, unlinked file or directory with its original identity.");
}
