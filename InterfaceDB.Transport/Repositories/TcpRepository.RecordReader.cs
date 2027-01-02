// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Repositories;

namespace InterfaceDB.Networking.Tcp.Repositories;

/// <summary>Reads a single physical record in the current authenticated scope.</summary>
public interface ITcpRecordReader<TContract> where TContract : class, IStoredContract<TContract>
{
    /// <summary>Use the exact EnvelopeCacheKey returned by a previous read or save.
    /// A missing record returns null. Logical key groups are never expanded.</summary>
    ValueTask<TContract?> GetByRecordIdAsync(string recordId, CancellationToken cancellationToken = default);
}

public sealed partial class TcpRepository<TContract> : ITcpRecordReader<TContract>, IRecordBatchReader<TContract>
    where TContract : class, IStoredContract<TContract>
{
    /// <inheritdoc />
    public ValueTask<TContract?> GetByRecordIdAsync(string recordId, CancellationToken cancellationToken = default)
    {
        ValidateRecordId(recordId);

        // Use the same identity binding, revision validation, decryption and detached
        // materialization as a delta. A single-record view cannot seed a store directory.
        return WithRepositoryAsync(repository => repository.QueryFirstByStorageKeyAsync(recordId, cancellationToken),
            cancellationToken, new ReadPlan((session, token) => PreparePointAsync(session, recordId, token),
                (limits, allowed) => InlinePoint(limits, allowed, recordId)), Access.RecordId);
    }

    private static EncodedStoreRequest? InlinePoint(TransportLimits limits, RepositoryFeatures allowed, string? key)
        => (allowed & RepositoryFeatures.KeyedReads) != 0 && RepositoryKeyDirectory.BatchWidth(limits) >= 2
            && key is not null && TransportValidation.FitsKeyHint(key, limits)
            && RepositoryRevisionStore.ClockKey.Length <= limits.MaximumKeyBytes
            && key != RepositoryRevisionStore.ClockKey && ScopedEncodedStore.IsUnpartitioned(key)
                ? new() { Command = EncodedStoreCommand.GetMany, Keys = [RepositoryRevisionStore.ClockKey, key] }
                : null;

    private async ValueTask<PreparedSource> PreparePointAsync(ITcpRepositoryLease session, string recordId, CancellationToken token)
    {
        var snapshot = new RemoteEnvelopeRepository<TContract>.Snapshot(_options, new(StringComparer.Ordinal));
        if (_options.RecordProjection is null && session.SupportsKeyedReads
            && RepositoryKeyDirectory.BatchWidth(session.Limits) >= 2)
        {
            var keys = session.AttachedRead?.Keys ?? [RepositoryRevisionStore.ClockKey, recordId];
            await RepositoryKeyDirectory.ReadBatchAsync(session, keys,
                snapshot.Add, token).ConfigureAwait(false);
        }
        else
        {
            if (_options.RecordProjection is null &&
                await session.GetAsync(RepositoryRevisionStore.ClockKey, token).ConfigureAwait(false) is { } clock)
                snapshot.Add(new(RepositoryRevisionStore.ClockKey, clock));
            if (await session.GetAsync(recordId, token).ConfigureAwait(false) is { } payload)
                snapshot.Add(new(recordId, payload));
        }
        return new(session, Matches: snapshot);
    }

    private static void ValidateRecordId(string recordId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordId);
        if (recordId == RepositoryRevisionStore.ClockKey || !ScopedEncodedStore.IsUnpartitioned(recordId))
            throw new ArgumentException("A record ID cannot refer to private store metadata.", nameof(recordId));
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<TContract?>> GetByRecordIdsAsync(IReadOnlyList<string> recordIds,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var batch = new RecordIdBatch<TContract>(recordIds, cancellationToken);
        if (batch.Keys.Length == 0) return Array.Empty<TContract?>();
        foreach (var id in batch.Keys) ValidateRecordId(id);
        if (batch.Keys.Length == 1)
        {
            if (await GetByRecordIdAsync(batch.Keys[0], cancellationToken).ConfigureAwait(false) is { } one)
                batch.Accept(one);
            return batch.Complete(cancellationToken);
        }

        // A terminal attached point would release the view before a later window. All
        // frames of a list, including smaller retries, must use one committed view.
        return await WithRepositoryAsync(async repository =>
        {
            // The local facade is over the selected payloads only. This does not query
            // the remote directory or expand logical groups.
            await foreach (var item in repository.QueryManyAsync(static _ => true, cancellationToken).ConfigureAwait(false))
                batch.Accept(item);
            return batch.Complete(cancellationToken);
        }, cancellationToken, new ReadPlan(Prepare), Access.RecordId).ConfigureAwait(false);

        async ValueTask<PreparedSource> Prepare(ITcpRepositoryLease session, CancellationToken token)
        {
            var snapshot = new RemoteEnvelopeRepository<TContract>.Snapshot(_options, new(StringComparer.Ordinal));
            snapshot.ReserveFirstPage(batch.Keys.Length);
            if (_options.RecordProjection is null && session.SupportsKeyedReads)
            {
                var width = RepositoryKeyDirectory.BatchWidth(session.Limits);
                var next = 0;
                var includeClock = true;
                while (next < batch.Keys.Length)
                {
                    token.ThrowIfCancellationRequested();
                    var offset = includeClock ? 1 : 0;
                    var take = Math.Min(batch.Keys.Length - next, width - offset);
                    var keys = new string[take + offset];
                    if (includeClock) keys[0] = RepositoryRevisionStore.ClockKey;
                    Array.Copy(batch.Keys, next, keys, offset, take);
                    await RepositoryKeyDirectory.ReadBatchAsync(session, keys, snapshot.Add, token).ConfigureAwait(false);
                    next += take;
                    includeClock = false;
                }
            }
            else
            {
                // A projected view has its own revision receipts and may not expose a raw clock.
                if (_options.RecordProjection is null &&
                    await session.GetAsync(RepositoryRevisionStore.ClockKey, token).ConfigureAwait(false) is { } clock)
                    snapshot.Add(new(RepositoryRevisionStore.ClockKey, clock));
                foreach (var key in batch.Keys)
                    if (await session.GetAsync(key, token).ConfigureAwait(false) is { } payload)
                        snapshot.Add(new(key, payload));
            }
            return new(session, Matches: snapshot);
        }
    }
}
