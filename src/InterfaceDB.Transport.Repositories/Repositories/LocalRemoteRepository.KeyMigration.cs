// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Networking.Tcp.Managed;

/// <summary>Each physical copy has its own migration. No distributed commit is implied.</summary>
public enum RepositoryKeyMigrationTarget { LocalCache, RemoteStore }

public interface IManagedKeyMigration
{
    ValueTask<EncryptionRotationResult> MigrateKeysAsync(RepositoryKeyMigrationTarget target,
        IKeyProvider? previousKeys = null, CancellationToken cancellationToken = default);
}

public sealed partial class LocalRemoteRepository<TContract> : IManagedKeyMigration
    where TContract : class, IStoredContract<TContract>
{
    internal Func<string, RepositoryKeyMigrationTarget, IKeyProvider?, CancellationToken,
        ValueTask<EncryptionRotationResult>>? MigrateApprovedKeys { get; init; }

    /// <summary>Perform maintenance before initialization. The cache uses its last activated generation
    /// even when the server has advanced. Key migration never advances version receipts or sync cursors.</summary>
    public async ValueTask<EncryptionRotationResult> MigrateKeysAsync(RepositoryKeyMigrationTarget target,
        IKeyProvider? previousKeys = null, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(target)) throw new ArgumentOutOfRangeException(nameof(target));
        if (_remote is null || MigrateApprovedKeys is null)
            throw new NotSupportedException("The repository has no managed key migration adapter.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_lease is not null || _worker is not null || _fault is not null)
                throw new InvalidOperationException("Close the live repository and migrate keys before initializing a fresh one.");

            CompatibilityManifest selected;
            try { selected = await _remote.DiscoverAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested
                && target == RepositoryKeyMigrationTarget.LocalCache && _unavailable(error)
                && _remote.LastApprovedManifest is not null)
            {
                selected = _remote.LastApprovedManifest!;
            }
            await _remote.ValidateAccessAsync(true, cancellationToken).ConfigureAwait(false);
            if (!_plans.Any(plan => plan.Manifest == selected))
                throw new RepositoryUpgradeRequiredException(selected.ContractVersion);
            var version = target == RepositoryKeyMigrationTarget.RemoteStore ? selected.ContractVersion
                : await PreviousVersionAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("There is no activated local cache to migrate.");
            return await MigrateApprovedKeys(version, target, previousKeys, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
