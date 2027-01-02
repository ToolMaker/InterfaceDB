// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Serialization;

namespace InterfaceDB.Security.Encryption;

/// <summary>Only the active, flat File generation. No recursive migration of history or other accounts.</summary>
internal sealed class FileKeyMigration<T>(IDbContractConfigDto<T> contract, IObjectSerializer<T> serializer,
    IFileWriteCoordinator coordinator, StoragePolicy policy) : IEncryptionKeyMigration<T> where T : class, IStoredContract<T>
{
    public async ValueTask<EncryptionRotationResult> MigrateKeysAsync(
        IKeyProvider? previousKeys = null, EncryptionKeyMigrationChecks? checks = null,
        CancellationToken cancellationToken = default)
    {
        var migration = new StorageKeyMigration<T>(contract, "file", serializer, previousKeys, policy.NormalizedMaximumStoredObjectBytes,
            compression: policy.StringCompression);
        if (string.IsNullOrWhiteSpace(contract.DataRoot))
            throw new InvalidOperationException("File migration requires a storage root.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(contract.DataRoot));
        var version = contract.ActiveVersion ?? "1.0.0";
        if (!Version.TryParse(version, out _)) throw new InvalidDataException("Invalid File generation.");
        var directory = Path.Combine(root, version);
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException("The active File generation is missing.");
        RejectLink(root);
        RejectLink(directory);
        var extension = contract.FileExtension.NormalizeExtension();
        if (!string.Equals(Path.GetExtension("payload" + extension), extension, StringComparison.Ordinal))
            throw new InvalidDataException("File key migration requires a single payload extension.");
        var protection = RecordProtection<T>.For(contract, "file", policy);
        if (protection is not null && (coordinator as IProtectedFileAccess)?.Anchor != policy.RollbackAnchor)
            throw new NotSupportedException("The File coordinator must enforce the configured rollback anchor.");
        await using var lease = await coordinator.AcquireMigrationScopeAsync(cancellationToken).ConfigureAwait(false);
        CheckInventory(root, directory, extension, cancellationToken);
        await coordinator.DrainPendingWritesAsync(directory, extension, cancellationToken).ConfigureAwait(false);
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase)) continue;
            RejectLink(path);
            paths.Add(Path.GetFileNameWithoutExtension(path), path);
        }

        async ValueTask<byte[]> Read(string key, CancellationToken token)
        {
            var path = paths[key];
            RejectLink(path);
            var bytes = await BoundedStoredPayload.ReadFileAsync(path, policy.NormalizedMaximumStoredObjectBytes, token)
                .ConfigureAwait(false);
            if (protection is not null) await protection.VerifyAsync(key, bytes, token, version).ConfigureAwait(false);
            return bytes;
        }

        async ValueTask Replace(string key, byte[] before, byte[] after, CancellationToken token)
        {
            if (!await coordinator.ReplaceIfUnchangedAsync(paths[key], before, after, token).ConfigureAwait(false))
                throw new InvalidDataException("A File record changed during key migration.");
        }

        return await migration.RunAsync(paths.Keys.ToArray(), Read, Replace, cancellationToken, checks).ConfigureAwait(false);
    }

    // Ordinary File startup also discovers loose, nested and previous-version payloads.
    // Reject mixed layouts before draining anything. Historical edit copies have a
    // dedicated namespace and must retain their original keys.
    private static void CheckInventory(string root, string active, string extension, CancellationToken token)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var folder))
        {
            RejectLink(folder);
            foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
            {
                token.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Key migration cannot follow a storage link.");
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (folder == root && Path.GetFileName(entry).Equals(RetainedHistoryNamespace.DirectoryName,
                        StringComparison.OrdinalIgnoreCase)) continue;
                    pending.Push(entry);
                    continue;
                }
                if (folder == active) continue;
                var file = Path.GetFileName(entry);
                if (file.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                    || (file.Contains(extension + ".pending.", StringComparison.OrdinalIgnoreCase)
                        && file.EndsWith(".ready", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Complete the File layout or contract migration before migrating keys.");
            }
        }
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Key migration cannot follow a storage link.");
    }
}
