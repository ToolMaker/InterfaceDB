// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories;

namespace InterfaceDB.Engine.Indexes;

public sealed partial class SearchIndexManager<TContract> : ISearchContext<TContract>, IVisibleIndexPageSource<TContract>, IPageViewSource where TContract : class, IStoredContract<TContract>
{
    SearchIndexServices ISearchContext<TContract>.SearchServices => _indexFactory;

    bool ISearchContext<TContract>.HasSelectiveAccess(
        System.Linq.Expressions.Expression<Func<TContract, bool>> predicate, int limit)
    {
        if (_initializationTask?.IsCompletedSuccessfully != true || !CanUseIndexes) return false;
        (_envelopeRepository as IRepositoryAccessGuard)?.BeforeIndexedRead();
        return _searchIndexes.HasSelectiveAccess(predicate, limit);
    }

    bool ISearchContext<TContract>.HasDenseWord(string property, string word, OrderField[] order, int size, int maximum)
    {
        if (_initializationTask?.IsCompletedSuccessfully != true || !CanUseIndexes ||
            _envelopeRepository is IRepositoryAccessGuard { CanReuseIndexedCandidates: false }) return false;
        (_envelopeRepository as IRepositoryAccessGuard)?.BeforeIndexedRead();
        return _searchIndexes.HasDenseWord(property, word, order, size, maximum);
    }

    bool IPageViewSource.HasOrderedView => _searchIndexes.HasIndexes && CanUseIndexes &&
        _envelopeRepository is not ICachedEnvelopeSource<TContract> { IsolatesCachedReads: false };
    PageView IPageViewSource.CurrentView()
    {
        (_envelopeRepository as IRepositoryAccessGuard)?.BeforeIndexedRead();
        _publication?.EnsureReadable();
        var stamp = _publication?.CapturePage();
        if (!CanUseIndexes || (_publication is not null && stamp is null))
            throw new QueryContinuationException(ContinuationFailure.Stale);
        return new(Volatile.Read(ref _mutationGeneration), stamp);
    }

    IAsyncEnumerable<IMultiIndexResult<TContract>>? IVisibleIndexPageSource<TContract>.TryReadPage(
        MultiIndexQuery<TContract> query, IReadOnlySet<string> visible, int inventoryCount,
        Func<bool> isCurrent, CancellationToken token)
    {
        if (!CanUseIndexes || _initializationTask?.IsCompletedSuccessfully != true
            || _envelopeRepository is not ICachedEnvelopeSource<TContract> { IsolatesCachedReads: true }
            || _envelopeRepository is IRepositoryAccessGuard { CanReuseIndexedCandidates: false }
            || _searchIndexes.IndexedObjectCount != inventoryCount || !isCurrent()) return null;
        return ReadPage(query, token, visible, isCurrent);
    }

    public IAsyncMultiIndexEnumerable<TContract> SearchIndexesAsync(MultiIndexQuery<TContract> query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        // Protected streams may be enumerated later. Delay consulting the index until authorized.
        var plan = query.Plan is null && _indexFactory.Access is not null
            ? "Evaluate authorized index clauses on enumeration."
            : _searchIndexes.Describe(query, _indexFactory.Ranker is not null);
        return query.AsStream(plan, ReadPage(query, cancellationToken));
    }

    private async IAsyncEnumerable<IMultiIndexResult<TContract>> ReadPage(MultiIndexQuery<TContract> query,
        [EnumeratorCancellation] CancellationToken token, IReadOnlySet<string>? visible = null, Func<bool>? isCurrent = null,
        bool allowRecovery = true)
    {
        allowRecovery &= visible is null && isCurrent is null && query.Execution is not { CanReplanAfterRepair: false };
        if (visible is null && query.Plan is null) QueryAccess<TContract>.Search(_indexFactory, query);
        await InitializeAsync(token).ConfigureAwait(false);
        var access = _envelopeRepository as IRepositoryAccessGuard;
        access?.BeforeIndexedRead();
        if (!CanUseIndexes || _envelopeRepository is ICachedEnvelopeSource<TContract> { IsolatesCachedReads: false })
            throw new InvalidOperationException("Multi-index search requires a current, isolated index view.");
        _publication?.EnsureReadable();
        var stamp = _publication?.CapturePage();
        if (_publication is not null && stamp is null)
        {
            // Do not rank or materialize a prefix of a commit before rejecting it.
            if (query.Execution is not null) throw new QueryContinuationException(ContinuationFailure.Stale);
            throw new InvalidOperationException("The index changed while reading the page. Retry the query.");
        }
        var generation = Volatile.Read(ref _mutationGeneration);
        if (query.Execution is { } page) page.View = new(generation, stamp);
        if (query.Execution is { RuntimeFilter: { } predicate } work)
        {
            var type = work.Plan.Shape.ResultType;
            if (!type.IsSealed || predicate.Parameters[0].Type != type)
                throw new NotSupportedException("A runtime index requires an exact implementation type.");
            var eligible = GetRuntimeSearchIndexStore(type).SelectEligible(predicate, query.MaximumCandidates, work, token);
            if (visible is not null) eligible.IntersectWith(visible);
            visible = eligible;
        }
        else if (query.Plan?.Shape.ResultType is { } implementation && implementation != typeof(TContract))
        {
            var allowed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, type) in _runtimeTypesByPhysicalKey)
            {
                token.ThrowIfCancellationRequested();
                if ((visible is null || visible.Contains(key)) && implementation.IsAssignableFrom(type)) allowed.Add(key);
            }
            visible = allowed;
        }
        var hits = _searchIndexes.Select(query, _indexFactory.Ranker, token, visible, isCurrent);
        var rows = new Dictionary<string, TContract>(hits.Count, StringComparer.Ordinal);
        // Pin just this bounded page, then verify the publication boundary before
        // yielding any row. An index read may not mix two committed snapshots.
        await foreach (var envelope in EnvelopeBatchEnumeration.ReadAsync(_envelopeRepository,
            hits.Select(hit => hit.Key), token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (!StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var item) || item is null ||
                !rows.TryAdd(envelope.EnvelopeCacheKey, item))
                throw new InvalidDataException("Missing or duplicate multi-index result.");
            StoredContractEnvelopeAccessor<TContract>.SetEnvelope(item, envelope);
        }
        access?.BeforeIndexedRead();
        bool current = (_publication is null || _publication.IsPageCurrent(stamp, rows)) &&
            generation == Volatile.Read(ref _mutationGeneration) && CanUseIndexes && isCurrent?.Invoke() != false;
        if (!current || hits.Count != rows.Count || hits.Any(h => !rows.ContainsKey(h.Key)))
        {
            if (current && allowRecovery && stamp.HasValue && hits.Count > rows.Count)
            {
                var absent = hits.Where(h => !rows.ContainsKey(h.Key)).Select(h => h.Key).ToArray();
                if (absent.Length == hits.Count - rows.Count &&
                    await RepairAsync(absent, stamp.Value, IndexRecoveryKind.Ranked, token).ConfigureAwait(false))
                {
                    // No row escaped. Select again so the next eligible hit can enter top-k.
                    if (query.Execution is { } execution) execution.ReplanAfterRepair = true;
                    else
                        await foreach (var row in ReadPage(query, token, allowRecovery: false).ConfigureAwait(false))
                            yield return row;
                    yield break;
                }
            }
            if (query.Execution is not null) throw new QueryContinuationException(ContinuationFailure.Stale);
            throw new InvalidOperationException("The index changed while reading the page. Retry the query.");
        }
        foreach (var hit in hits)
        {
            token.ThrowIfCancellationRequested();
            yield return new IndexResult<TContract>(rows[hit.Key], hit.Matches, hit.Rank, hit.Score);
        }
    }
}
