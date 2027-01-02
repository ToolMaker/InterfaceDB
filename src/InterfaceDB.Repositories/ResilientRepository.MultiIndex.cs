// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories.Envelopes;

namespace InterfaceDB.Repositories.Resilient;

public sealed partial class ResilientRepository<TContract> : IMultiIndexSource<TContract>, ISearchContext<TContract>
    where TContract : class, IStoredContract<TContract>
{
    string ISearchContext<TContract>.PageLocation => "Reconciled application snapshot";
    SearchIndexServices ISearchContext<TContract>.SearchServices =>
        (_preferred as ISearchContext<TContract>)?.SearchServices ??
        (_peer as ISearchContext<TContract>)?.SearchServices ?? SearchIndexServices.Default;
    void ISearchContext<TContract>.ValidateSearch(MultiIndexQuery<TContract> query, PageBinding<TContract>? binding,
        Type? resultType)
    {
        (_preferred as ISearchContext<TContract>)?.ValidateSearch(query, binding, resultType);
        (_peer as ISearchContext<TContract>)?.ValidateSearch(query, binding, resultType);
    }

    void ISearchContext<TContract>.ValidateRead(Type? row)
    {
        (_preferred as ISearchContext<TContract>)?.ValidateRead(row);
        (_peer as ISearchContext<TContract>)?.ValidateRead(row);
    }

    void ISearchContext<TContract>.ValidateReadPath(string path, Type? row)
    {
        (_preferred as ISearchContext<TContract>)?.ValidateReadPath(path, row);
        (_peer as ISearchContext<TContract>)?.ValidateReadPath(path, row);
    }

    void ISearchContext<TContract>.ValidateJoin(string path)
    {
        (_preferred as ISearchContext<TContract>)?.ValidateJoin(path);
        (_peer as ISearchContext<TContract>)?.ValidateJoin(path);
    }

    void ISearchContext<TContract>.ValidateFilter<TRow>(System.Linq.Expressions.Expression<Func<TRow, bool>> predicate)
        => ValidatePredicate(predicate);

    private void ValidatePredicate<TRow>(System.Linq.Expressions.Expression<Func<TRow, bool>> predicate) where TRow : TContract
    {
        SearchIndexMetadata.ValidateFilter<TContract, TRow>(predicate);
        (_preferred as ISearchContext<TContract>)?.ValidateFilter(predicate);
        (_peer as ISearchContext<TContract>)?.ValidateFilter(predicate);
    }

    // Enabled by the first multi-index request on this composition. The
    // inventory and this set share the same publication fence and owner.
    private bool _trackSearchKeys;
    private HashSet<string>? _visibleSearchKeys;
    private bool _trackPageReferences;
    private Dictionary<string, (string Logical, long Revision)>? _pageReferences;
    private sealed class CompositionSearch(MultiIndexQuery<TContract> query)
    {
        internal MultiIndexQuery<TContract> Query => query;
        internal List<IMultiIndexResult<TContract>>? Results { get; set; }
    }

    private void PublishLocalInventory(Dictionary<string, TContract> items)
    {
        var keys = new Dictionary<string, string>(items.Count, StringComparer.Ordinal);
        HashSet<string>? live = _trackSearchKeys ? new(items.Count, StringComparer.Ordinal) : null;
        Dictionary<string, (string, long)>? references = _trackPageReferences ? new(items.Count, StringComparer.Ordinal) : null;
        foreach (var (key, entity) in items)
        {
            var id = entity.Envelope!.EnvelopeCacheKey;
            keys.Add(key, id);
            if (live is null) continue;
            var metadata = ReadMetadata(entity);
            if (metadata.IsTombstone) continue;
            live.Add(id);
            references?.Add(id, (key, metadata.RevisionTimestampUtcMicroseconds));
        }
        _localKeys = keys;
        _visibleSearchKeys = live;
        _pageReferences = references;
    }

    private async ValueTask<bool> TryReadIndexedPageAsync(CompositionSearch search, CancellationToken token)
    {
        if (!_compositionCacheUsable || !HasCurrentLocalInventory || _localKeys is not { Count: > 0 }
            || _preferred is not IVisibleIndexPageSource<TContract> source) return false;
        RepositoryDataAvailability.RequireComplete(_preferred);
        // Older inventories have only logical IDs. Verify one full inventory
        // once to establish the visible physical keys without tombstones.
        if (_visibleSearchKeys is null || _trackPageReferences && _pageReferences is null)
            _ = await CompositionSnapshotAsync(_preferred, true, token).ConfigureAwait(false);
        if (!HasCurrentLocalInventory || _visibleSearchKeys is not { } visible || _localKeys is not { } keys) return false;
        var candidates = source.TryReadPage(search.Query, visible, keys.Count, () => HasCurrentLocalInventory, token);
        if (candidates is null) return false;
        var results = new List<IMultiIndexResult<TContract>>();
        await foreach (var hit in candidates.WithCancellation(token).ConfigureAwait(false))
        {
            var item = hit.Entity;
            var key = GetRequiredStorageKey(item);
            var metadata = ReadMetadata(item);
            if (item.Envelope is not { RevisionTimestampUtcMicroseconds: > 0 } envelope || metadata.IsTombstone
                || !keys.TryGetValue(key, out var physical) || envelope.EnvelopeCacheKey != physical
                || !metadata.BelongsToCache(CompositionOptions!.CacheScope, _compositionIdentity))
                throw new InvalidDataException("Invalid synchronized search candidate.");
            var result = ToApplicationResult(item, key, metadata.RevisionTimestampUtcMicroseconds, takeOwnership: true);
            results.Add(new IndexResult<TContract>(result, hit.Matches, hit.Rank, hit.Score));
        }
        if (!HasCurrentLocalInventory)
            throw new InvalidOperationException("The synchronized view changed while reading the page. Retry the query.");
        if (search.Query.Execution is { } work)
        {
            // Retain only the reconciled application identity and revision. The
            // physical cache key must not escape or be used after reconnection.
            work.Location = "Reconciled local indexes";
            work.View = null;
            if (work.NeedsWindow && work.Selected is { } selected)
                for (int i = 0; i < selected.Length; i++)
                {
                    if (_pageReferences is null || !_pageReferences.TryGetValue(selected[i].Key, out var entry))
                        throw new InvalidDataException("Missing application revision for a synchronized search hit.");
                    selected[i].BindApplicationIdentity(entry.Logical, entry.Revision);
                }
        }
        search.Results = results;
        return true;
    }

    public IAsyncMultiIndexEnumerable<TContract> SearchIndexesAsync(MultiIndexQuery<TContract> query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        // A synchronized remote projection also restricts the local version,
        // including an offline one.
        var preferred = _preferred as ISearchContext<TContract>;
        var peer = _peer as ISearchContext<TContract>;
        var services = preferred?.SearchServices ?? peer?.SearchServices ?? SearchIndexServices.Default;
        return query.AsStream("One authorized view after synchronization. Apply required filters before nearest selection.",
            ReadPageAsync(query, services, cancellationToken));
    }

    private async IAsyncEnumerable<IMultiIndexResult<TContract>> ReadPageAsync(MultiIndexQuery<TContract> query,
        SearchIndexServices services, [EnumeratorCancellation] CancellationToken token)
    {
        if (query.Plan is null) ((ISearchContext<TContract>)this).ValidateSearch(query);
        // Reconcile revisions, pending edits and tombstones before any limit,
        // rank or group is computed. A remote top-K cannot safely be merged
        // with a local top-K that still contains a newer offline change.
        IReadOnlyList<IMultiIndexResult<TContract>> result;
        if (CompositionOptions is not null)
        {
            var search = new CompositionSearch(query);
            var rows = await ReadCompositionAsync<TContract>(static _ => true, token, search: search).ConfigureAwait(false);
            result = search.Results ?? await new AuthorizedSearchPage<TContract>(query, services)
                .ReadAsync(rows.ToAsyncEnumerable(), token).ConfigureAwait(false);
        }
        else
            result = await new AuthorizedSearchPage<TContract>(query, services)
                .ReadAsync(QueryManyAsync(static _ => true, token), token).ConfigureAwait(false);
        foreach (var row in result)
        {
            token.ThrowIfCancellationRequested();
            yield return row;
        }
    }
}
