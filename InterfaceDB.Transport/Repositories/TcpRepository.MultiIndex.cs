// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Repositories;

namespace InterfaceDB.Networking.Tcp.Repositories;

public sealed partial class TcpRepository<TContract> : IMultiIndexSource<TContract>, ISearchContext<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private readonly SearchIndexServices _searchServices;
    SearchIndexServices ISearchContext<TContract>.SearchServices => _searchServices;
    string ISearchContext<TContract>.PageLocation => "TCP / authorized client snapshot";
    // The endpoint fingerprint binds the whole authenticated view. Quotas must
    // also aggregate one principal across aliases and one store across accounts.
    string ISearchContext<TContract>.PagePrincipal
    {
        get
        {
            var actor = CurrentAccount;
            return QueryFingerprint.Hash(actor.Authority, actor.Subject);
        }
    }
    string ISearchContext<TContract>.PageStore => QueryFingerprint.Hash(_options.Connection.Host,
        _options.Connection.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _options.Connection.TargetHost, _options.Connection.StoreAlias);
    void ISearchContext<TContract>.ValidateSearch(MultiIndexQuery<TContract> query, PageBinding<TContract>? binding,
        Type? resultType)
    {
        ValidateView(query, binding);
        Engine.Indexes.QueryAccess<TContract>.Search(_searchServices, query, binding, resultType, ReadVisibility);
    }

    void ISearchContext<TContract>.ValidateRead(Type? row) => RequireRead(row);

    private Func<string, bool>? ReadVisibility =>
        _searchServices.Access is IPropertyAccessPolicy && SearchFields is { } fields ? fields.IsVisible : null;

    private void RequireRead(Type? row = null)
    {
        if (_searchServices.Access is IPropertyAccessPolicy)
            Engine.Indexes.QueryAccess<TContract>.Read(_searchServices, row, ReadVisibility);
    }

    void ISearchContext<TContract>.ValidateReadPath(string path, Type? row)
    {
        if (SearchFields is { } fields && !fields.IsVisible(path)) throw AuthorizedSearchPage<TContract>.Hidden();
        Engine.Indexes.QueryAccess<TContract>.ReadPath(_searchServices, path, row);
    }

    void ISearchContext<TContract>.ValidateJoin(string path)
    {
        if (SearchFields is { } fields && !fields.IsVisible(path)) throw AuthorizedSearchPage<TContract>.Hidden();
        Engine.Indexes.QueryAccess<TContract>.Join(_searchServices, path);
    }

    private ITcpSearchFields? SearchFields => _options.RecordProjection is null ? null :
        _options.RecordProjection as ITcpSearchFields ??
        throw new NotSupportedException("The record view does not declare visible search fields.");

    private void ValidateView(MultiIndexQuery<TContract> query, PageBinding<TContract>? binding = null)
    {
        if (SearchFields is { } fields)
        {
            AuthorizedSearchPage<TContract>.RequireVisible(query, fields.IsVisible);
            if (binding is not null)
                foreach (var order in binding.Order)
                    if (!fields.IsVisible(order.Name)) throw AuthorizedSearchPage<TContract>.Hidden();
        }
    }

    void ISearchContext<TContract>.ValidateFilter<TRow>(System.Linq.Expressions.Expression<Func<TRow, bool>> predicate)
        => ValidatePredicate(predicate);

    private void ValidatePredicate<TRow>(System.Linq.Expressions.Expression<Func<TRow, bool>> predicate,
        bool stream = false) where TRow : TContract
    {
        if (predicate.Body is System.Linq.Expressions.ConstantExpression) return;
        if (SearchFields is { } fields)
            AuthorizedSearchPage<TContract>.RequireFilterVisible(predicate, fields.IsVisible);
        if (!stream) Engine.Indexes.QueryAccess<TContract>.Filter(_searchServices, predicate);
    }

    public IAsyncMultiIndexEnumerable<TContract> SearchIndexesAsync(MultiIndexQuery<TContract> query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        if (query.Plan is null) ValidateView(query);
        var retained = RepositorySearchIndex<TContract>.CanRetain(_options, _serializer);
        // A direct search with retained indexes needs only the changes and final hits.
        // Otherwise try to narrow the snapshot before transferring and embedding rows.
        var narrow = query.Filter is not null && (query.Execution is not null || !retained) && CanSendSearch();
        return query.AsStream(narrow
            ? "TCP may narrow by the required scalar filter. Search branches and ranking stay on the client."
            : retained
            ? "Client search. Refresh eligible plain indexes from the authorized change feed or use a bounded snapshot."
            : "Client search over a bounded authorized snapshot. One transfer per visible record, no search literals sent.",
            ReadSearchPageAsync(query, narrow, cancellationToken));
    }

    private async IAsyncEnumerable<IMultiIndexResult<TContract>> ReadSearchPageAsync(MultiIndexQuery<TContract> query,
        bool tryNarrow, [EnumeratorCancellation] CancellationToken token)
    {
        if (query.Plan is null) Engine.Indexes.QueryAccess<TContract>.Search(_searchServices, query, visible: ReadVisibility);
        // Freeze captured locals at enumeration so the server and local recheck
        // use the same values even if the caller changes them during the transfer.
        if (tryNarrow) query = query.BindFilter();
        var page = new AuthorizedSearchPage<TContract>(query, _searchServices);
        // Use one application lease. The existing snapshot, revision and scope
        // checks run before the first result or any match evidence escapes.
        // A trusted endpoint can narrow by scalar eligibility. Search text and
        // coordinates never go on the wire. Opaque sessions keep the original snapshot path.
        var narrow = tryNarrow ? PrepareSearch(query.Filter!, authorized: true) : null;
        int? filteredCount = null;
        var prepare = new ReadPlan(async (lease, ct) =>
        {
            if (narrow is not null)
            {
                var prepared = await narrow.Prepare(lease, ct).ConfigureAwait(false);
                if (prepared.Matches is not null)
                {
                    if (query.Execution is { } execution)
                        execution.Location = "TCP / server eligibility and client selection";
                    else if (query.Plan is null && _options.RecordProjection is null)
                        filteredCount = prepared.Matches.PendingSearchPage?.Records?.Length ?? prepared.Matches.Payloads.Count;
                    return prepared;
                }
            }
            return new PreparedSource(lease, Page: page);
        }, narrow?.Attach);
        var result = await WithRepositoryAsync(repository => page.Execution is { ReplanAfterRepair: true }
                ? ValueTask.FromResult<IReadOnlyList<IMultiIndexResult<TContract>>>([])
                : page.ReadAsync(repository.QueryManyAsync(static _ => true, token), token, filteredCount), token,
            prepare,
            Access.UnindexedSnapshot).ConfigureAwait(false);
        foreach (var row in result)
        {
            token.ThrowIfCancellationRequested();
            yield return row;
        }
    }
}
