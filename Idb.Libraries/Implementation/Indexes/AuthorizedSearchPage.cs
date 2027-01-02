// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Queries;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;

namespace InterfaceDB.Engine.Indexes;

// Composition can reuse the endpoint's registered providers without knowing
// concrete repository types. Visibility still belongs to the endpoint.
internal interface ISearchContext<T> where T : class
{
    SearchIndexServices SearchServices { get; }
    string PageLocation => "Embedded indexes";
    string? PagePrincipal => null;
    string? PageStore => null;
    bool HasSelectiveAccess(System.Linq.Expressions.Expression<Func<T, bool>> predicate, int limit) => false;
    bool HasDenseWord(string property, string word, OrderField[] order, int size, int maximum) => false;
    void ValidateRead(Type? row = null) => QueryAccess<T>.Read(SearchServices, row);
    void ValidateReadPath(string path, Type? row = null) => QueryAccess<T>.ReadPath(SearchServices, path, row);
    void ValidateJoin(string path) => QueryAccess<T>.Join(SearchServices, path);
    void ValidateSearch(MultiIndexQuery<T> query, PageBinding<T>? binding = null, Type? resultType = null)
        => QueryAccess<T>.Search(SearchServices, query, binding, resultType);
    void ValidateFilter<TRow>(System.Linq.Expressions.Expression<Func<TRow, bool>> predicate) where TRow : T
        => QueryAccess<T>.Filter(SearchServices, predicate);
}

// A dedicated local cache can attest which physical IDs belong to the
// current application view, excluding deletion receipts before top-K.
internal interface IVisibleIndexPageSource<T> where T : class, IStoredContract<T>
{
    IAsyncEnumerable<IMultiIndexResult<T>>? TryReadPage(MultiIndexQuery<T> query,
        IReadOnlySet<string> visible, int inventoryCount, Func<bool> isCurrent, CancellationToken token);
}

// One bounded page of an already authorized lease or reconciled application
// view. The retained path supplies physical hits first. The fallback sees only
// the same records and properties the application could read in that view.
internal sealed class AuthorizedSearchPage<T> where T : class, IStoredContract<T>
{
    private readonly MultiIndexQuery<T> _request;
    private readonly SearchIndexServices _services;
    internal SearchIndexDefinition[] Definitions { get; }
    internal PageExecution? Execution => _request.Execution;
    internal int? CandidateLimit => Execution is null ? null : _request.MaximumCandidates;
    internal Type ResultType => _request.Plan?.Shape.ResultType ?? typeof(T);
    internal IReadOnlyList<IndexHit>? Hits { get; private set; }

    internal AuthorizedSearchPage(MultiIndexQuery<T> request, SearchIndexServices services)
    {
        _request = request;
        _services = services;
        Definitions = request.Plan?.Projection ?? SearchProjection.For(request, IndexedFilter<T, T>.ReferencedMembers(request.Filter));
    }

    internal static void RequireVisible(MultiIndexQuery<T> request, Func<string, bool> visible)
    {
        foreach (var clause in request.Clauses)
            if (!visible(clause.Property)) throw Hidden();
        if (request.Plan is { } plan)
        {
            foreach (var name in plan.Properties)
                if (!visible(name)) throw Hidden();
        }
        else if (request.Filter is { } filter) RequireFilterVisible(filter, visible);
    }

    internal static void RequireFilterVisible<TRow>(System.Linq.Expressions.Expression<Func<TRow, bool>> filter,
        Func<string, bool> visible) where TRow : T
    {
        foreach (var path in IndexedFilter<T, TRow>.ReferencedPaths(filter))
            if (!visible(path)) throw Hidden();
    }

    internal static UnauthorizedAccessException Hidden() =>
        new("Search requires a property outside the approved record view.");

    internal void Select(IRankedSearchIndex<T> indexes, CancellationToken token)
        => Hits = indexes.Select(_request, _services.Ranker, token);

    // A scalar kept only for the recheck has no physical index operations.
    // Use the built-in empty slot instead of requiring a plug-in to accept None.
    private sealed class SnapshotProperties(IPropertyIndexFactory indexes, IPropertyIndexFactory empty)
        : IPropertyIndexFactory
    {
        public IPropertyIndex Create(Type valueType, IndexFeatures features)
            => (features == IndexFeatures.None ? empty : indexes).Create(valueType, features);
    }

    private SearchIndexServices PrepareSnapshotFields()
    {
        // A narrowed, one-use snapshot already has a physical candidate set.
        // Keep every scalar for the normal RowFilter recheck. Only the result
        // clauses need postings. Never trim shared plans or retained indexes.
        for (int i = 0; i < Definitions.Length; i++)
        {
            var field = Definitions[i];
            if (field.StoreProjection || field.Protected || field.Encoded) continue;
            var mode = _request.Clauses.Any(c => c.Property == field.Path && c.Mode == SearchIndexMode.Exact)
                ? SearchIndexMode.Exact : SearchIndexMode.Default;
            if (field.Mode != mode) Definitions[i] = field with { Mode = mode };
        }
        var empty = SearchIndexServices.Default.Properties;
        if (ReferenceEquals(_services.Properties, empty)) return _services;
        // A registered property factory can also supply the ordered/vector providers.
        return _services with
        {
            Properties = new SnapshotProperties(_services.Properties, empty),
            Ordered = _services.OrderedFactory,
            Vectors = _services.VectorFactory
        };
    }

    internal async ValueTask<IReadOnlyList<IMultiIndexResult<T>>> ReadAsync(
        IAsyncEnumerable<T> visible, CancellationToken token, int? filteredCount = null)
    {
        token.ThrowIfCancellationRequested();
        bool transient = filteredCount.HasValue && Hits is null && _request.Plan is null;
        var services = transient ? PrepareSnapshotFields() : _services;
        int capacity = Math.Min(filteredCount.GetValueOrDefault(), _request.MaximumCandidates);
        var rows = new Dictionary<string, T>(capacity, StringComparer.Ordinal);
        using var projected = Hits is null
            ? services.Create<T>(SearchQueryPlannerOptions.MetadataOnly, Definitions) : null;
        if (projected is not null) _ = projected.Describe(_request, _services.Ranker is not null);
        var terms = transient ? projected!.PrepareSnapshotWords(_request, token) : null;
        using (projected?.BeginBulkLoad())
        {
            await foreach (var entity in visible.WithCancellation(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (ResultType != typeof(T) && !ResultType.IsInstanceOfType(ContractInstance<T>.Implementation(entity))) continue;
                if (_request.Execution is { } execution)
                {
                    execution.CheckBudget(rows.Count + 1, _request.MaximumCandidates);
                    execution.Hydrated++;
                }
                if (rows.Count >= _request.MaximumCandidates)
                    throw new InvalidOperationException("The authorized snapshot exceeds MaximumCandidates.");
                var key = entity.Envelope?.EnvelopeCacheKey;
                if (string.IsNullOrEmpty(key) || !rows.TryAdd(key, entity))
                    throw new InvalidDataException("A multi-index result must have a distinct physical identity.");
                projected?.UpsertProjected(key, entity, token);
            }
        }
        if (projected is not null)
        {
            Hits = projected.Select(_request, _services.Ranker, token, snapshotTerms: terms);
            Execution?.BindRevisions(key => rows[key].Envelope!.RevisionTimestampUtcMicroseconds);
        }
        var hits = Hits!;
        if (projected is null && hits.Count != rows.Count)
            throw new InvalidDataException("The authorized search page changed.");
        var results = new IMultiIndexResult<T>[hits.Count];
        for (int i = 0; i < hits.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var hit = hits[i];
            if (!rows.TryGetValue(hit.Key, out var entity))
                throw new InvalidDataException("A multi-index result is missing from the authorized page.");
            results[i] = new IndexResult<T>(entity, hit.Matches, hit.Rank, hit.Score);
        }
        return results;
    }
}

internal static class SearchProjection
{
    internal static SearchIndexDefinition[] For<T>(MultiIndexQuery<T> request, IReadOnlySet<string> required) where T : class
    {
        var selected = new List<SearchIndexDefinition>();
        foreach (var field in SearchIndexDiscovery.Discover(typeof(T)))
        {
            var mode = required.Contains(field.Accessors[0].Name) ? field.Mode & SearchIndexMode.All : 0;
            foreach (var clause in request.Clauses)
                if (clause.Property == field.Path) mode |= clause.Mode;
            if (mode != 0) selected.Add(field with { Mode = mode });
        }
        return selected.ToArray();
    }
}
