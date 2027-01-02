// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.Files.Transfers;

// A transfer owns directory handles until publication or cleanup. Names below each
// handle are validated components. Only a no-reparse parent lookup may
// combine those components in a single native operation.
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

internal enum AnchorAccess { Create, Verify, Commit }

// A file witness needs stronger guarantees than a portable transfer.
internal interface IAnchorFileSystem
{
    // Null requests the standard component-by-component directory walk.
    TransferDirectory? OpenAnchorParent(TransferDirectory volume, string[] components) => null;

    // Null means contention. Never substitute a path-based open.
    SafeFileHandle? TryOpenAnchor(TransferDirectory parent, string name, AnchorAccess access);
}

internal static class TransferFileSystem
{
    public static ITransferFileSystem Current { get; } =
        OperatingSystem.IsWindows() ? new WindowsTransferFileSystem() :
        OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid() && SupportsLinux(RuntimeInformation.ProcessArchitecture)
            ? new LinuxTransferFileSystem() :
        OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.X64
            ? new MacTransferFileSystem() :
        new PortableTransferFileSystem();

    // Only these Linux ABIs have verified open flags in the native adapter.
    internal static bool SupportsLinux(Architecture architecture) =>
        architecture is Architecture.X64 or Architecture.X86 or Architecture.Arm64 or Architecture.Arm;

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
