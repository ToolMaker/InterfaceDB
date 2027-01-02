// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Repositories;

public static partial class MultiIndexExtensions
{
    public static IAsyncMultiIndexEnumerable<T> SearchIndexesAsync<T>(this IRepository<T> repository,
        MultiIndexQuery<T> query, CancellationToken cancellationToken = default) where T : class, IStoredContract<T>
        => Execute(repository, query, cancellationToken);

    public static IAsyncMultiIndexEnumerable<T> SearchIndexesAsync<T>(this IIndexManager<T> manager,
        MultiIndexQuery<T> query, CancellationToken cancellationToken = default) where T : class, IStoredContract<T>
        => Execute(manager, query, cancellationToken);

    private static IAsyncMultiIndexEnumerable<T> Execute<T>(object source, MultiIndexQuery<T> query, CancellationToken token)
        where T : class, IStoredContract<T>
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(query);
        token.ThrowIfCancellationRequested();
        query.Validate();
        return source is IMultiIndexSource<T> indexes ? indexes.SearchIndexesAsync(query, token)
            : throw new NotSupportedException("This repository does not expose multi-index search.");
    }

    /// <summary>Consume one page once. All groups reference the same rows and objects.</summary>
    public static async ValueTask<MultiIndexGroups<T>> ToGroupsAsync<T>(this IAsyncMultiIndexEnumerable<T> results,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(results);
        cancellationToken.ThrowIfCancellationRequested();
        var combined = new CombinedPage<T>();
        List<IMultiIndexResult<T>> exact = [], text = [], vector = [];
        int? vectorClause = null, lastRank = null;
        bool multipleClauses = false, needsSort = false;
        await foreach (var row in results.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var matches = row.Matches;
            SearchIndexMode modes = 0;
            for (int i = 0; i < matches.Count; i++)
            {
                var hit = matches[i];
                modes |= hit.Mode;
                if (hit.Mode != SearchIndexMode.Vector || multipleClauses) continue;
                vectorClause ??= hit.Clause;
                multipleClauses = vectorClause != hit.Clause;
                needsSort |= Nullable.Compare(lastRank, hit.NativeRank) > 0;
                lastRank = hit.NativeRank;
            }
            combined.Append(row, modes);
            if ((modes & SearchIndexMode.Exact) != 0) exact.Add(row);
            if ((modes & SearchIndexMode.FullText) != 0) text.Add(row);
            if ((modes & SearchIndexMode.Vector) != 0) vector.Add(row);
        }
        // Preserve nearest-first order in the vector view of a single vector clause.
        // The combined view keeps its own overall order.
        if (needsSort && !multipleClauses)
            vector.Sort(static (a, b) => Nullable.Compare(VectorRank(a), VectorRank(b)));
        return new(combined, exact.AsReadOnly(), text.AsReadOnly(), vector.AsReadOnly());

        static int? VectorRank(IMultiIndexResult<T> row)
        {
            var matches = row.Matches;
            for (int i = 0; i < matches.Count; i++)
                if (matches[i].Mode == SearchIndexMode.Vector) return matches[i].NativeRank;
            return null;
        }
    }
}
