// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories;

namespace InterfaceDB.Engine.Indexes;

internal sealed partial class SearchIndexStore<TContract> where TContract : class
{
    private static bool Fused(IndexRoute route, PageExecution page) =>
        route.Input.Role == IndexPageRole.Filter && page.Inputs.CanSeekRange &&
        page.Delivery.Traversal is PageTraversal.Positional or PageTraversal.OrderedSeek;

    private static OrderField[] InputOrder(IndexRoute route) =>
        [new(route.Input.Property.Name, route.Input.Property, Descending: false, NullsLast: false)];

    private void EnsureLayout(PageExecution page, OrderField[] order, bool ranked, CancellationToken token)
    {
        _lock.EnterReadLock();
        try { if (FindOrder(order, ranked) is not null) return; }
        finally { _lock.ExitReadLock(); }
        CreateOrder(page, order, ranked, token);
    }

    private void PrepareInputOrders(PageExecution page, CancellationToken token)
    {
        // Branches may share the same physical order. A positional layout also supports seek.
        List<(OrderField[] Fields, bool Ranked)>? layouts = null;
        foreach (var route in page.Inputs.Routes)
        {
            if (route.Access is not (IndexPageAccess.Positional or IndexPageAccess.OrderedSeek) ||
                Fused(route, page)) continue;
            if (route.Input.Mode == SearchIndexMode.FullText &&
                page.Delivery.Traversal != PageTraversal.RetainedResults) continue;
            var order = route.Input.Role == IndexPageRole.Order ? page.Plan.Order :
                route.Input.Mode == SearchIndexMode.FullText ? [] : InputOrder(route);
            Include(order, route.Access == IndexPageAccess.Positional);
        }
        if (layouts is null) return;
        if (page.Delivery.Traversal != PageTraversal.RetainedResults)
            Include(page.Plan.Order, NeedsRankedOrder(page));
        page.RequiredLayouts = layouts;
        foreach (var layout in layouts) EnsureLayout(page, layout.Fields, layout.Ranked, token);

        void Include(OrderField[] order, bool ranked)
        {
            layouts ??= [];
            int i = 0;
            while (i < layouts.Count && !layouts[i].Fields.AsSpan().SequenceEqual(order)) i++;
            if (i < layouts.Count)
            {
                if (ranked) layouts[i] = (order, true);
                return;
            }
            if (layouts.Count == MaximumOrders)
                throw new QueryBudgetExceededException("Too many simultaneous index orders for one query.");
            layouts.Add((order, ranked));
        }
    }

    // Negative, zero and positive denote the entries before, in and after the matching interval.
    // The direction of the index is independent of which end contains nulls.
    private static int Interval(OrderedIndexEntry entry, IndexInput input, OrderField field)
    {
        var value = entry.Values[0];
        if (value is null) return field.NullsLast ? 1 : -1;
        var compare = value is string s
            ? string.CompareOrdinal(s, (string)input.Value!) : ((IComparable)value).CompareTo(input.Value);
        int side = input.Comparison switch
        {
            SearchComparisonOperator.Equal => Math.Sign(compare),
            SearchComparisonOperator.LessThan => compare < 0 ? 0 : 1,
            SearchComparisonOperator.LessThanOrEqual => compare <= 0 ? 0 : 1,
            SearchComparisonOperator.GreaterThan => compare > 0 ? 0 : -1,
            SearchComparisonOperator.GreaterThanOrEqual => compare >= 0 ? 0 : -1,
            SearchComparisonOperator.StartsWith =>
                ((string)value).StartsWith((string)input.Value!, StringComparison.Ordinal) ? 0 : Math.Sign(compare),
            _ => throw new NotSupportedException("The input is not a contiguous ordered range.")
        };
        return field.Descending ? -side : side;
    }

    private static (int Start, int End) Slice(IPositionalPageIndex index, OrderField field, IndexInput input)
    {
        int start = index.LowerBound(entry => Interval(entry, input, field));
        int end = index.LowerBound(entry => Interval(entry, input, field) <= 0 ? -1 : 1);
        if (start < 0 || end < start || end > index.Count)
            throw new InvalidDataException("An index returned inconsistent rank boundaries.");
        return (start, end);
    }

    // The owner holds the read lock. Recheck the complete eligibility predicate afterwards.
    // Never truncate a single logical input to the caller's display size.
    private HashSet<string>? ConfiguredFilters(PageExecution page, int maximum, IReadOnlySet<string>? visible,
        CancellationToken token)
    {
        HashSet<string>? selected = null;
        foreach (var route in page.Inputs.Routes)
        {
            if (route.Input.Role != IndexPageRole.Filter || Fused(route, page)) continue;
            selected = ReadInput(route, page, maximum, selected ?? visible, token);
            if (selected.Count == 0) break;
        }
        return selected;
    }

    private HashSet<string> ReadInput(IndexRoute route, PageExecution page, int maximum, IReadOnlySet<string>? allowed,
        CancellationToken token)
    {
        var input = route.Input;
        var index = _indexes[input.Property.Name];
        var keys = new HashSet<string>(StringComparer.Ordinal);
        token.ThrowIfCancellationRequested();

        void Accept(string key)
        {
            token.ThrowIfCancellationRequested();
            page.Keys++;
            if (allowed is not null && !allowed.Contains(key)) return;
            if (!keys.Add(key)) throw new InvalidDataException("The index supplied a duplicate candidate.");
            page.CheckBudget(keys.Count, maximum);
        }

        if (route.Access == IndexPageAccess.Native)
        {
            if (index is not IPagedPropertyIndex paged || input.Comparison is not { } op ||
                !paged.CanPage(op) || !index.TryNormalizeValue(SearchScalarValues.NormalizeValue(input.Value)!, out var needle))
                throw new NotSupportedException("The index does not support its advertised cursor.");
            using var cursor = paged.OpenCursor(op, needle, token)
                ?? throw new InvalidDataException("The index supplied no cursor.");
            long seen = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var batch = cursor.Read(route.BatchSize, token);
                if (batch is null || batch.Count > route.BatchSize || (seen += batch.Count) > _rows.Count)
                    throw new InvalidDataException("The scalar cursor exceeded its declared bounds.");
                if (batch.Count == 0) break;
                route.Batches++;
                foreach (var key in batch)
                {
                    if (key is null || !_rows.TryGetValue(key, out _))
                        throw new InvalidDataException("The scalar cursor returned an invalid key.");
                    Accept(key);
                }
            }
        }
        else if (route.Access == IndexPageAccess.RetainedResults)
        {
            route.Batches++;
            // An unsupported comparison can still be evaluated on the original indexed scalar rows.
            var access = input.Comparison is { } comparison
                ? TryCreateConditionAccessPath(input.Property.Name, comparison, input.Value) : null;
            var posted = access?.EstimatedCount <= maximum ? access.ToPlan().Execute() : null;
            if (posted is not null)
            {
                foreach (var key in posted) Accept(key);
            }
            else
            {
                foreach (var key in (IEnumerable<string>?)allowed ?? _rows.Keys) Accept(key);
            }
        }
        else
        {
            var order = InputOrder(route);
            bool positional = route.Access == IndexPageAccess.Positional;
            var layout = FindOrder(order, positional) ?? throw new QueryContinuationException(ContinuationFailure.Stale);
            route.Batches++;
            if (positional)
            {
                var ranked = (IPositionalPageIndex)layout.Index;
                var (start, end) = Slice(ranked, order[0], input);
                foreach (var entry in ranked.ReadFrom(start).Take(end - start))
                {
                    if (Interval(entry, input, order[0]) != 0) throw new InvalidDataException("Invalid index range.");
                    Accept(entry.Key);
                }
            }
            else
            {
                var boundary = input.Comparison is SearchComparisonOperator.LessThan or SearchComparisonOperator.LessThanOrEqual
                    ? null : new OrderedIndexEntry("", [input.Value]);
                foreach (var entry in layout.Index.SeekAfter(boundary))
                {
                    token.ThrowIfCancellationRequested();
                    int side = Interval(entry, input, order[0]);
                    if (side > 0) break;
                    if (side == 0) Accept(entry.Key);
                }
            }
        }

        if (input.Role == IndexPageRole.Match ||
            route.Access == IndexPageAccess.Native && input.Comparison == SearchComparisonOperator.Equal)
        {
            if (!index.TryNormalizeValue(SearchScalarValues.NormalizeValue(input.Value)!, out var exact))
                throw new ArgumentException("Incompatible exact query value.");
            var posted = index.BorrowExact(exact);
            if (posted is null ? keys.Count > 0 : keys.Any(k => !posted.Contains(k)) ||
                posted.Any(k => (allowed is null || allowed.Contains(k)) && !keys.Contains(k)))
                throw new InvalidDataException("The exact cursor disagrees with the current posting.");
        }
        return keys;
    }
}
