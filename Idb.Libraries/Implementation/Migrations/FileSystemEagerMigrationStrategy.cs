// Copyright (c) 2025-2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Contracts.Migrations;

/// <summary>
/// Eager migration strategy that upgrades legacy payloads during initialisation.
/// </summary>
public sealed class FileSystemEagerMigrationStrategy<TContract> : FileSystemMigrationStrategyBase<TContract>
    where TContract : class, IStoredContract<TContract>
{
    public FileSystemEagerMigrationStrategy(
        IDbContractConfigDto<TContract> contractConfig,
        IObjectSerializer<TContract> serializer,
        IEnumerable<IMigration> migrations,
        MigrationStrategyType strategyType,
        IEnvelopeStorageIdentityFactory<TContract> storageIdentityFactory,
        IEncryptor encryptor,
        IFileWriteCoordinator fileWriteCoordinator,
        StoragePolicy storagePolicy,
        IObjectReader<TContract> reader,
        IObjectWriter<TContract> writer)
        : base(contractConfig, serializer, storageIdentityFactory, migrations, strategyType, encryptor, fileWriteCoordinator, storagePolicy, reader, writer)
    {
        if (strategyType is not (MigrationStrategyType.EagerStrict or MigrationStrategyType.EagerTolerant))
        {
            throw new ArgumentOutOfRangeException(nameof(strategyType), strategyType, "Eager strategy requires EagerStrict or EagerTolerant.");
        }
    }

    public override async IAsyncEnumerable<TContract> OnInitializeAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!DataRootDirectory.Exists)
        {
            yield break;
        }

        var legacyFiles = DataRootDirectory
            .EnumerateDirectories()
            .Where(d => !string.Equals(d.Name, ActiveVersion, StringComparison.OrdinalIgnoreCase))
            .SelectMany(d => d
                .EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                .Where(file => string.Equals(
                    file.Extension,
                    FileExtension,
                    StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (legacyFiles.Count == 0)
        {
            yield break;
        }

        var dop = EffectivePolicy.NormalizedConcurrency;

        if (StrategyType == MigrationStrategyType.EagerStrict)
        {
            var written = new System.Collections.Concurrent.ConcurrentBag<(string NewPath, FileInfo LegacyFile, TContract Saved)>();
            try
            {
                await Parallel.ForEachAsync(legacyFiles, new ParallelOptions { MaxDegreeOfParallelism = dop, CancellationToken = cancellationToken }, async (file, ct) =>
                {
                    var saved = await MigrateFileAsync(file, deleteLegacyOnSuccess: false, ct).ConfigureAwait(false);
                    if (saved?.Envelope?.Location is string path && !string.IsNullOrWhiteSpace(path))
                    {
                        written.Add((path, file, saved));
                    }
                }).ConfigureAwait(false);
            }
            catch
            {
                foreach (var entry in written)
                {
                    if (EffectivePolicy.RollbackAnchor is not null)
                        await RetireMigratedFileAsync(new FileInfo(entry.NewPath), CancellationToken.None).ConfigureAwait(false);
                    else
                    {
                        try { if (File.Exists(entry.NewPath)) File.Delete(entry.NewPath); } catch { }
                    }
                }
                throw;
            }

            foreach (var entry in written)
            {
                if (EffectivePolicy.RollbackAnchor is not null)
                    await RetireMigratedFileAsync(entry.LegacyFile, cancellationToken).ConfigureAwait(false);
                else
                {
                    try { await DeleteLegacyFileAsync(entry.LegacyFile, cancellationToken).ConfigureAwait(false); } catch { }
                }
                yield return entry.Saved;
            }
        }
        else // EagerTolerant
        {
            var results = new System.Collections.Concurrent.ConcurrentBag<TContract>();
            await Parallel.ForEachAsync(legacyFiles, new ParallelOptions { MaxDegreeOfParallelism = dop, CancellationToken = cancellationToken }, async (file, ct) =>
            {
                try
                {
                    var saved = await MigrateFileAsync(file, deleteLegacyOnSuccess: true, ct).ConfigureAwait(false);
                    if (saved is not null)
                    {
                        results.Add(saved);
                    }
                }
                catch (Exception error) when (EffectivePolicy.RollbackAnchor is null
                    || error is not (System.Security.Cryptography.CryptographicException or OperationCanceledException))
                {
                    // tolerant: best-effort; keep legacy on failure
                }
            }).ConfigureAwait(false);

            foreach (var item in results)
            {
                yield return item;
            }
        }
    }
}
