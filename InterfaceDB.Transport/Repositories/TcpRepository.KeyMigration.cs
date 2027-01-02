// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Networking.Tcp.Repositories;

public sealed partial class TcpRepository<TContract> : IEncryptionKeyMigration<TContract>
    where TContract : class, IStoredContract<TContract>
{
    /// <summary>Rewraps one approved remote partition under the ordinary exclusive, authorized TCP lease.
    /// Never reserves logical revisions or modifies the host clock. Rerun after reconciling an interrupted operation.</summary>
    public async ValueTask<EncryptionRotationResult> MigrateKeysAsync(
        IKeyProvider? previousKeys = null, EncryptionKeyMigrationChecks? checks = null,
        CancellationToken cancellationToken = default)
    {
        if (_options.RecordProjection is not null)
            throw new NotSupportedException("The trusted host owns storage key migration for record access.");
        if (_options.ScopedKeys is null)
            throw new InvalidOperationException("Configure scoped encryption before migrating repository keys.");
        const EncodedStoreCapabilities required = EncodedStoreCapabilities.Read | EncodedStoreCapabilities.Write
            | EncodedStoreCapabilities.Enumerate | EncodedStoreCapabilities.DurableCommits;
        if ((_options.Connection.RequiredCapabilities & required) != required)
            throw new UnauthorizedAccessException("Key migration requires read, enumeration and durable write access.");
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!await _gate.WaitAsync(_options.AdmissionTimeout, cancellationToken).ConfigureAwait(false))
            throw new TimeoutException("Timed out waiting to migrate repository keys.");
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await using var session = await ConnectAsync(cancellationToken).ConfigureAwait(false);
            var encryption = await BindEncryptionAsync(session.ScopeIdentity, cancellationToken).ConfigureAwait(false);
            var options = _options with { Connection = _options.Connection with { Limits = session.Limits } };
            options.Validate();
            var snapshot = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var floor = await RemoteEnvelopeRepository<TContract>.ReadSnapshotAsync(options, session, snapshot, cancellationToken)
                .ConfigureAwait(false);
            var migration = new StorageKeyMigration<TContract>(options.Contract, "tcp-repository-v1:" + options.Connection.StoreAlias,
                encryption, previousKeys, Math.Min(options.StoragePolicy.MaximumStoredObjectBytes,
                    session.Limits.MaximumPayloadBytes), floor ?? 0, options.StoragePolicy.StringCompression);

            // Consume the approved bounded snapshot once. Subsequent reads are real reads from
            // the same lease, including confirmation of each durable write.
            async ValueTask<byte[]> ReadAsync(string key, CancellationToken token)
            {
                if (snapshot.Remove(key, out var original)) return original;
                return await session.GetAsync(key, token).ConfigureAwait(false)
                    ?? throw new InvalidDataException("A record disappeared during key migration.");
            }
            async ValueTask CheckAccount(CancellationToken token)
            {
                if (checks?.ValidateAccessAsync is { } validate) await validate(token).ConfigureAwait(false);
                // Detect a local account switch while the original authenticated session remains open.
                if (_tokens is not null) await _tokens.GetAccessTokenAsync(token).ConfigureAwait(false);
                else if (_options.Connection.AccountSession is { } account &&
                    await account.GetCurrentAccountAsync(token).ConfigureAwait(false) != CurrentAccount)
                    throw new UnauthorizedAccessException("The application account has changed or signed out.");
            }
            var result = await migration.RunAsync(snapshot.Keys.ToArray(), ReadAsync,
                (key, _, bytes, token) => session.PutAsync(key, bytes, token), cancellationToken,
                new(CheckAccount, checks?.ValidateMetadata),
                options.MaximumSnapshotBytes - (floor.HasValue ? 16 : 0)).ConfigureAwait(false);
            await session.CompleteAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally { _gate.Release(); }
    }
}
