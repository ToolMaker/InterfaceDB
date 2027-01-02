// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Serialization;

namespace InterfaceDB.Engine.Indexes;

public sealed partial class SearchIndexManager<TContract> where TContract : class, IStoredContract<TContract>
{
    private readonly record struct Correction(string Key, Type? Implementation, PreparedIndexMutation Values);

    ValueTask<bool> IRelationshipIndexProvider<TContract>.RepairRelationshipAsync(IReadOnlyCollection<string> keys,
        long stamp, int attempt, CancellationToken token)
        => RepairAsync(keys, stamp, IndexRecoveryKind.Relationship, token, attempt);

    // A partial batch, an inaccessible view and a confirmed deletion are different outcomes.
    // Re-read only suspect physical keys, never the whole store. No mutation until all checks pass.
    private async ValueTask<bool> RepairAsync(IReadOnlyCollection<string> keys, long stamp, IndexRecoveryKind kind,
        CancellationToken token, int attempt = 1)
    {
        token.ThrowIfCancellationRequested();
        if (keys.Count == 0 || !CanRepair(stamp) || !IndexRecovery.TryBegin(_indexFactory, kind, attempt)) return false;
        var access = _envelopeRepository as IRepositoryAccessGuard;
        access?.BeforeIndexedRead();
        var generation = Volatile.Read(ref _mutationGeneration);
        var corrections = new List<Correction>(keys.Count);
        foreach (var key in keys)
        {
            token.ThrowIfCancellationRequested();
            var envelope = await _envelopeRepository.GetPhysicalAsync(key, token).ConfigureAwait(false);
            if (envelope is null)
            {
                if (_envelopeRepository is not IPhysicalEnvelopeLookup lookup ||
                    await lookup.ExistsPhysicalAsync(key, token).ConfigureAwait(false)) return false;
                corrections.Add(new(key, null, PreparedIndexMutation.Delete));
                continue;
            }
            if (envelope.EnvelopeCacheKey != key || !StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var row)
                || row is null) throw new InvalidDataException("Cannot verify the indexed record.");
            // An incomplete batch from a live store cannot be treated as a delete.
            if (kind != IndexRecoveryKind.Relationship)
            {
                if (!CanRepair(stamp) || generation != Volatile.Read(ref _mutationGeneration)) return false;
                throw new InvalidDataException("An indexed read omitted an existing committed record.");
            }
            var implementation = ContractInstance<TContract>.Implementation(row);
            corrections.Add(new(key, implementation.GetType(), PrepareUpsert(key, row, implementation, null, token)));
        }
        access?.BeforeIndexedRead();
        token.ThrowIfCancellationRequested();
        return PublishRepair(corrections, generation, stamp, kind);
    }

    // A compiled predicate may be stricter than its index. Only repair an actual
    // difference from an isolated committed row. Unsaved cache edits never qualify.
    private bool RepairChangedValue<TImplementation>(string key, TContract row, long stamp,
        Expression<Func<TImplementation, bool>> expression, CancellationToken token)
        where TImplementation : class, TContract
    {
        if (!CanRepair(stamp)) return false;
        var generation = Volatile.Read(ref _mutationGeneration);
        var implementation = ContractInstance<TContract>.Implementation(row);
        var type = implementation.GetType();
        if (_runtimeTypesByPhysicalKey.TryGetValue(key, out var prior) && prior == type)
        {
            bool contract = typeof(TImplementation) == typeof(TContract);
            IRuntimeSearchIndexStore? source = contract ? _searchIndexes : _runtimeSearchIndexes.GetValueOrDefault(type);
            if (source is null || source.MatchesCurrentValues(key, contract ? row : implementation,
                    IndexedFilter<TContract, TImplementation>.ReferencedPaths(expression))) return false;
        }
        if (!IndexRecovery.TryBegin(_indexFactory, IndexRecoveryKind.Scalar)) return false;
        (_envelopeRepository as IRepositoryAccessGuard)?.BeforeIndexedRead();
        token.ThrowIfCancellationRequested();
        var values = PrepareUpsert(key, row, implementation, null, token);
        return PublishRepair([new(key, type, values)], generation, stamp, IndexRecoveryKind.Scalar);
    }

    private bool CanRepair(long stamp)
        => stamp >= 0 && _publication is not null && _publication.Capture() == stamp && CanUseIndexes &&
            _envelopeRepository is ICachedEnvelopeSource<TContract> { IsolatesCachedReads: true };

    private bool PublishRepair(IReadOnlyList<Correction> items, long generation, long stamp, IndexRecoveryKind kind)
    {
        lock (_indexMutationGate)
        {
            if (_disposed != 0 || _bufferIndexMutations != 0 || !CanUseIndexes || _mutationGeneration != generation ||
                !_publication!.TryBeginRepair(stamp, out var repair)) return false;
            try
            {
                _mutationGeneration++;
                foreach (var item in items)
                {
                    if (item.Implementation is null) ApplyDelete(item.Key);
                    else ApplyPrepared(item.Key, item.Implementation, item.Values);
                    repair.InvalidateDerived(item.Key);
                }
            }
            catch (Exception error) { InvalidateIndexes(error); }
            finally { repair.Complete(); }
            if (!CanUseIndexes) return false;
        }
        IndexRecovery.Recovered(kind, items.Count);
        return true;
    }
}
