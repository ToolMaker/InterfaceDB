// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Repositories;

internal static partial class PageSession<T> where T : class, IStoredContract<T>
{
    private static async ValueTask<IReadOnlyList<IMultiIndexResult<T>>> SelectAsync(IRepository<T> repository,
        MultiIndexQuery<T> query, SearchIndexServices services, ISearchContext<T>? context, CancellationToken token)
    {
        var execution = query.Execution!;
        if (repository is IPageViewSource { HasOrderedView: false } && query.Clauses.Length > 0)
            throw new NotSupportedException("The chosen cache cannot provide a consistent indexed view.");
        if (repository is IMultiIndexSource<T> source && context is not null &&
            (repository is IPageViewSource { HasOrderedView: true } ||
             repository is not IPageViewSource && (query.Clauses.Length != 0 || execution.Plan.Properties.Length != 0)))
        {
            var result = new List<IMultiIndexResult<T>>();
            await foreach (var row in source.SearchIndexesAsync(query, token).WithCancellation(token).ConfigureAwait(false))
            {
                if (result.Count >= execution.Delivery.MaximumItems) throw new InvalidDataException("Invalid page length.");
                result.Add(row);
            }
            execution.Hydrated = Math.Max(execution.Hydrated, result.Count);
            return result;
        }

        // Reconciled and projected repositories own their application identities and access rules.
        // Run selection once over that bounded view, never over a union of independently limited peers.
        if (context is null && query.Clauses.Length != 0)
            throw new NotSupportedException("This provider does not expose an authorized search context.");
        var stream = repository.QueryManyAsync(query.Filter ?? (static _ => true), token);
        if (query.Clauses.Length != 0 || execution.Plan.Order.Length != 0)
            return await new AuthorizedSearchPage<T>(query, services).ReadAsync(stream, token).ConfigureAwait(false);

        var items = new Dictionary<string, T>(StringComparer.Ordinal);
        await foreach (var item in stream.WithCancellation(token).ConfigureAwait(false))
        {
            if (execution.Plan.Shape.ResultType != typeof(T) &&
                !execution.Plan.Shape.ResultType.IsInstanceOfType(Envelopes.ContractInstance<T>.Implementation(item))) continue;
            execution.CheckBudget(++execution.Candidates, query.MaximumCandidates);
            if (item.Envelope is not { } envelope || !items.TryAdd(envelope.EnvelopeCacheKey, item))
                throw new InvalidDataException("An application result has no unique record identity.");
        }
        execution.Keys = execution.Rows = execution.Hydrated = items.Count;
        var selected = execution.Retain(items.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => new IndexHit(p.Key, [], revision: p.Value.Envelope!.RevisionTimestampUtcMicroseconds)).ToArray(), token);
        return selected.Select(hit => (IMultiIndexResult<T>)new IndexResult<T>(items[hit.Key], [], null, null)).ToArray();
    }

    private static async ValueTask<IReadOnlyList<IMultiIndexResult<T>>> ResumeAsync(IRepository<T> repository,
        PageWindow window, PageExecution execution, CancellationToken token)
    {
        void ValidateView()
        {
            if (window.View is { } view && (repository is not IPageViewSource source || source.CurrentView() != view))
                throw new QueryContinuationException(ContinuationFailure.Stale);
        }
        ValidateView();
        execution.Precision = window.Precision;
        execution.Location = execution.Plan.Shape.Location + " / authorized record reads";
        var (start, count) = execution.Slice(window.Results.Length, window.PageEnds);
        if (count == 0) return [];
        var rows = new IMultiIndexResult<T>[count];
        void Accept(int position, T? item)
        {
            var hit = window.Results[start + position];
            if (item?.Envelope is not { } envelope || envelope.EnvelopeCacheKey != hit.Key ||
                hit.Revision > 0 && hit.Revision != envelope.RevisionTimestampUtcMicroseconds)
                throw new QueryContinuationException(ContinuationFailure.Stale);
            rows[position] = new IndexResult<T>(item, hit.Matches, hit.Rank, hit.Score);
        }

        if (repository is IRecordBatchReader<T> batch)
        {
            for (int offset = 0; offset < count;)
            {
                token.ThrowIfCancellationRequested();
                var keys = new string[Math.Min(1024, count - offset)];
                for (int i = 0; i < keys.Length; i++) keys[i] = window.Results[start + offset + i].Key;
                var items = await batch.GetByRecordIdsAsync(keys, token).ConfigureAwait(false);
                if (items.Count != keys.Length) throw new QueryContinuationException(ContinuationFailure.Stale);
                for (int i = 0; i < keys.Length; i++) Accept(offset + i, items[i]);
                offset += keys.Length;
            }
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                Accept(i, await repository.QueryFirstByStorageKeyAsync(window.Results[start + i].Key, token).ConfigureAwait(false));
            }
        }
        ValidateView();
        execution.Hydrated = execution.Keys = execution.Rows = count;
        return rows;
    }
}
