// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Repositories;

/// <summary>Unpaged cardinality operations share selection with pages but never allocate a window or token.</summary>
internal static class MarkerQueries<T> where T : class, IStoredContract<T>
{
    internal static bool IsSearch(LambdaExpression? predicate) => predicate is not null && PageBinding<T>.HasMarker(predicate.Body);

    internal static IAsyncEnumerable<TItem> Stream<TItem>(IRepository<T> repository,
        Expression<Func<TItem, bool>> predicate, CancellationToken token, int take = 10_000)
        where TItem : class, T
    {
        token.ThrowIfCancellationRequested();
        return Read(repository, predicate, take, token);
    }

    private static async IAsyncEnumerable<TItem> Read<TItem>(IRepository<T> repository,
        Expression<Func<TItem, bool>> predicate, int take, [EnumeratorCancellation] CancellationToken token)
        where TItem : class, T
    {
        var search = new PageBinding<T>(null, ImplementationQuery<T, TItem>.Map(predicate), null, null, direct: true);
        var context = repository as ISearchContext<T>;
        var services = context?.SearchServices ?? SearchIndexServices.Default;
        bool simple = typeof(TItem) == typeof(T) && search.Query.Clauses.Length == 1;
        if (!simple) context?.ValidateSearch(search.Query, search, typeof(TItem));
        var plan = simple ? null :
            search.Plan(services, typeof(TItem), false, "Direct", PageConsistency.Automatic, true, out _);
        int limit = Math.Min(take, search.Query.MaximumCandidates);
        var query = search.Query with
        {
            Limit = limit,
            DirectPlan = plan
        };
        if (repository is not IMultiIndexSource<T> source || context is null)
            throw new NotSupportedException("This repository cannot execute search markers.");
        var rows = source.SearchIndexesAsync(query, token);
        await foreach (var row in rows.WithCancellation(token).ConfigureAwait(false))
            yield return ImplementationQuery<T, TItem>.Item(row.Entity);
    }

    internal static async ValueTask<TItem?> FirstAsync<TItem>(IRepository<T> repository,
        Expression<Func<TItem, bool>> predicate, CancellationToken token) where TItem : class, T
    {
        await foreach (var row in Stream(repository, predicate, token, 1).ConfigureAwait(false)) return row;
        return null;
    }

    internal static async ValueTask<TItem?> SingleOrDefaultAsync<TItem>(IRepository<T> repository,
        Expression<Func<TItem, bool>> predicate, CancellationToken token, Func<Exception>? multiple)
        where TItem : class, T
    {
        await using var cursor = Stream(repository, predicate, token, 2).GetAsyncEnumerator(token);
        if (!await cursor.MoveNextAsync().ConfigureAwait(false)) return null;
        var result = cursor.Current;
        if (await cursor.MoveNextAsync().ConfigureAwait(false))
            throw multiple?.Invoke() ?? RepositoryQueryCardinalityException.MultipleMatches();
        return result;
    }

    internal static async ValueTask<TItem> SingleAsync<TItem>(IRepository<T> repository,
        Expression<Func<TItem, bool>> predicate, CancellationToken token, Func<Exception>? none, Func<Exception>? multiple)
        where TItem : class, T =>
        await SingleOrDefaultAsync(repository, predicate, token, multiple).ConfigureAwait(false)
            ?? throw none?.Invoke() ?? RepositoryQueryCardinalityException.NoMatches();
}
