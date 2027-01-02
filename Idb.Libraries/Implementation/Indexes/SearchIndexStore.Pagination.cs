// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Engine.Queries;
using InterfaceDB.Repositories;

namespace InterfaceDB.Engine.Indexes;

internal sealed partial class SearchIndexStore<TContract> where TContract : class
{
    // Only requested sort layouts incur resident memory or write maintenance.
    private const int MaximumOrders = 8;
    private readonly IOrderedPageIndexFactory _orderFactory;
    private List<Layout>? _orders;
    private Lock? _orderBuilder;
    private long _rowVersion;

    private sealed class Layout(OrderField[] order, int[] slots, PageOrderComparer comparer,
        IOrderedPageIndex index) : IDisposable
    {
        internal OrderField[] Order => order;
        internal IOrderedPageIndex Index => index;
        internal PageOrderComparer Comparer => comparer;
        internal OrderedIndexEntry Entry(string key, SearchScalarRow row)
        {
            if (slots.Length == 0) return new(key, []);
            var values = new object?[slots.Length];
            for (int i = 0; i < values.Length; i++) values[i] = row.Get(slots[i]);
            return new(key, values);
        }

        internal void Publish(string key, bool replacing, SearchScalarRow previous, SearchScalarRow current)
        {
            if (replacing)
            {
                if (slots.Length == 0) return;
                bool same = true;
                foreach (var slot in slots)
                    if (!Equals(current.Get(slot), previous.Get(slot))) { same = false; break; }
                if (same) return;
                Index.Remove(Entry(key, previous));
            }
            Index.Add(Entry(key, current));
        }
        public void Dispose() => Index.Dispose();
    }

    private int[] Slots(OrderField[] order)
    {
        var slots = new int[order.Length];
        for (int i = 0; i < order.Length; i++)
        {
            var field = order[i];
            int slot = 0;
            while (slot < _definitions.Count && _definitions[slot].Path != field.Name) slot++;
            if (slot == _definitions.Count || !_definitions[slot].Accessors[0].Equals(field.Property))
                throw new NotSupportedException("The selected view does not expose this order.");
            slots[i] = slot;
        }
        return slots;
    }

    private Layout? FindOrder(OrderField[] order, bool positional = false)
    {
        if (_orders is not null)
            foreach (var layout in _orders)
                if ((!positional || layout.Index is IPositionalPageIndex) && layout.Order.AsSpan().SequenceEqual(order))
                    return layout;
        return null;
    }

    private void CreateOrder(PageExecution page, OrderField[] fields, bool positional, CancellationToken token)
    {
        // Coalesce concurrent cold builds. Only copying immutable row handles
        // and publishing a current layout require the resident index lock.
        var builder = LazyInitializer.EnsureInitialized(ref _orderBuilder);
        while (!builder.TryEnter(100)) token.ThrowIfCancellationRequested();
        try { BuildOrder(page, fields, positional, token); }
        finally { builder.Exit(); }
    }

    private void BuildOrder(PageExecution page, OrderField[] fields, bool positional, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var slots = Slots(fields);
        if (!_orderFactory.SupportsProtectedInput && slots.Any(s => _definitions[s].Protected))
            throw new NotSupportedException("The ordered index does not accept protected inputs.");
        KeyValuePair<string, SearchScalarRow>[] snapshot;
        long version;
        _lock.EnterReadLock();
        try
        {
            if (FindOrder(fields, positional) is not null) return;
            version = _rowVersion;
            snapshot = new KeyValuePair<string, SearchScalarRow>[_rows.Count];
            _rows.CopyTo(snapshot);
        }
        finally { _lock.ExitReadLock(); }

        var comparer = new PageOrderComparer(fields);
        var index = (positional
            ? (_orderFactory as IPositionalPageIndexFactory)?.CreatePositional(comparer)
            : _orderFactory.Create(comparer)) ?? throw new NotSupportedException("Missing compatible order index.");
        var layout = new Layout(fields, slots, comparer, index);
        try
        {
            foreach (var (key, row) in snapshot)
            {
                token.ThrowIfCancellationRequested();
                index.Add(layout.Entry(key, row));
                page.Built++;
            }
            token.ThrowIfCancellationRequested();
            _lock.EnterWriteLock();
            try
            {
                ThrowIfDisposed();
                if (version != _rowVersion) throw new QueryContinuationException(ContinuationFailure.Stale);
                _orders ??= [];
                // Upgrade an existing layout in place to avoid maintaining a second identical order.
                if (FindOrder(fields) is { } prior)
                {
                    prior.Dispose();
                    _orders.Remove(prior);
                }
                if (_orders.Count == MaximumOrders)
                {
                    // A cold branch must not displace another branch already prepared for this page.
                    var victim = 0;
                    if (page.RequiredLayouts is { } required)
                    {
                        while (victim < _orders.Count && IsRequired(_orders[victim].Order, required)) victim++;
                        if (victim == _orders.Count)
                            throw new QueryBudgetExceededException("Too many simultaneous index orders for one query.");
                    }
                    _orders[victim].Dispose();
                    _orders.RemoveAt(victim);
                }
                _orders.Add(layout);
            }
            finally { _lock.ExitWriteLock(); }
        }
        catch { layout.Dispose(); throw; }
    }

    private static bool IsRequired(OrderField[] order, List<(OrderField[] Fields, bool Ranked)> required)
    {
        foreach (var item in required)
            if (order.AsSpan().SequenceEqual(item.Fields)) return true;
        return false;
    }

    private static bool NeedsRankedOrder(PageExecution page) =>
        page.Delivery.Traversal == PageTraversal.Positional || page.Inputs.UsesRankedOrder ||
        page.Delivery.Traversal == PageTraversal.OrderedSeek && page.Inputs.CanSeekRange;

    private void ClearOrders()
    {
        if (_orders is null) return;
        foreach (var layout in _orders) layout.Dispose();
        _orders = null;
    }

    public bool HasDenseWord(string property, string word, OrderField[] order, int size, int maximum)
    {
        ThrowIfDisposed();
        _lock.EnterReadLock();
        try
        {
            if (_rows.Count < 512) return false;
            var count = Column(property)?.Words?.DocumentCount(word) ?? 0;
            if (count < 4 * size || count > maximum) return false;
            // A cold order has to repay its full build. For an already published order,
            // relatively few probes are needed even at one match in sixteen.
            return FindOrder(order) is null ? 4L * count >= 3L * _rows.Count : 16L * count >= _rows.Count;
        }
        finally { _lock.ExitReadLock(); }
    }

    public bool HasSelectiveAccess(Expression<Func<TContract, bool>> predicate, int limit)
    {
        // For a single substring or suffix the posting estimate itself can scan text.
        // Keep ordinary forward browsing on seek. Retention and combined filters can still
        // use the ordinal access path when they need a complete candidate population.
        if (predicate.Body is MethodCallExpression || !IsSimpleFilter(predicate.Body, predicate.Parameters[0])) return false;
        ThrowIfDisposed();
        _lock.EnterReadLock();
        try
        {
            // Limit the one-off materialization to small, selective postings. Large
            // ranges still use a real seek and do not build a candidate inventory.
            if (_rows.Count < 512) return false;
            var plan = BuildPlan(predicate.Body);
            return plan.Kind != SearchQueryPlanKind.FullScan && plan.EstimatedCount <= Math.Min(limit, _rows.Count / 16);
        }
        finally { _lock.ExitReadLock(); }
    }

    private IReadOnlyList<IndexHit> ScalarPage(MultiIndexQuery<TContract> query, CancellationToken token,
        IReadOnlySet<string>? visible)
    {
        var page = query.Execution!;
        var predicate = query.Filter is null ? null : new RowFilter(_definitions, query.Filter).Compile();
        ThrowIfDisposed();
        if (page.Inputs.Routes.Length > 0) PrepareInputOrders(page, token);
        if (page.Delivery.Traversal != PageTraversal.RetainedResults) return Traverse(query, predicate, visible, token);

        var rows = new Dictionary<string, SearchScalarRow>(StringComparer.Ordinal);
        _lock.EnterReadLock();
        try
        {
            var narrowed = ConfiguredFilters(page, query.MaximumCandidates, visible, token);
            if (narrowed is null && query.Filter is not null && IsSimpleFilter(query.Filter.Body, query.Filter.Parameters[0]))
                narrowed = EvaluateBoundedCore(query.Filter, Math.Min(query.MaximumCandidates, _rows.Count / 4));
            page.UsedPostings = narrowed is not null;
            var inventory = (IEnumerable<string>?)narrowed ?? visible ?? _rows.Keys;
            foreach (var key in inventory)
            {
                token.ThrowIfCancellationRequested();
                page.Keys++;
                if (!_rows.TryGetValue(key, out var row)) throw new InvalidDataException("Missing scalar index row.");
                if (visible is not null && !visible.Contains(key)) continue;
                page.Rows++;
                if (predicate is not null && !predicate(row)) continue;
                page.CheckBudget(++page.Candidates, query.MaximumCandidates);
                rows.Add(key, row);
            }
        }
        finally { _lock.ExitReadLock(); }
        var hits = new IndexHit[rows.Count];
        var driver = Array.Find(page.Inputs.Routes, r => r.Input.Role == IndexPageRole.Order);
        if (driver is { Access: IndexPageAccess.Positional or IndexPageAccess.OrderedSeek })
        {
            _lock.EnterReadLock();
            try
            {
                var layout = FindOrder(page.Plan.Order, page.Inputs.UsesRankedOrder)
                    ?? throw new QueryContinuationException(ContinuationFailure.Stale);
                driver.Batches++;
                int index = 0;
                foreach (var entry in layout.Index.SeekAfter(null))
                {
                    token.ThrowIfCancellationRequested();
                    page.Keys++;
                    if (rows.ContainsKey(entry.Key)) hits[index++] = new(entry.Key, []);
                }
                if (index != hits.Length) throw new QueryContinuationException(ContinuationFailure.Stale);
            }
            finally { _lock.ExitReadLock(); }
        }
        else
        {
            if (driver is not null) driver.Batches++;
            int index = 0;
            foreach (var key in rows.Keys)
            {
                token.ThrowIfCancellationRequested();
                hits[index++] = new(key, []);
            }
            SortHits(hits, rows, page.Plan.Order);
        }
        return page.Retain(hits, token);
    }

    private IReadOnlyList<IndexHit> Traverse(MultiIndexQuery<TContract> query, Func<SearchScalarRow, bool>? predicate,
        IReadOnlySet<string>? visible, CancellationToken token)
    {
        var page = query.Execution!;
        var traversal = page.Delivery.Traversal;
        var limit = page.Delivery.MaximumItems;
        var order = page.Plan.Order;
        // A query constrained to a single interval of its leading field can share the same
        // ordered layout for eligibility and display. Later seeks still follow the full tuple.
        bool boundedSeek = traversal == PageTraversal.OrderedSeek && page.Inputs.CanSeekRange;
        var rankedOrder = NeedsRankedOrder(page);
        if (page.RequiredLayouts is null) EnsureLayout(page, order, rankedOrder, token);
        _lock.EnterReadLock();
        try
        {
            var layout = FindOrder(order, rankedOrder) ?? throw new QueryContinuationException(ContinuationFailure.Stale);
            var ordered = layout.Index;
            var selected = ConfiguredFilters(page, query.MaximumCandidates, visible, token);
            var mask = selected ?? visible;
            var probes = MatchProbes(query, mask, token);
            int evidence = 0, offsetKeys = 0;
            foreach (var route in page.Inputs.Routes)
                if (route.Input.Role == IndexPageRole.Order || Fused(route, page)) route.Batches++;

            var delivered = new List<IndexHit>(Math.Min(limit, _rows.Count));
            int skip = page.Start;
            int target = -1;
            var previous = page.After;
            IEnumerable<OrderedIndexEntry> walk;
            switch (traversal)
            {
                case PageTraversal.Positional:
                    // Only complete ordered ranges permit positional navigation. Never seek by raw rank
                    // when an additional filter, mask or implementation restriction can remove a row.
                    if (ordered is not IPositionalPageIndex ranks || mask is not null || !page.Inputs.CanPosition)
                        throw new NotSupportedException("The index cannot select by rank in the required view.");
                    var (start, count) = MatchingRange(ranks);
                    if (page.Start >= count) return [];
                    target = Math.Min(limit, count - page.Start);
                    walk = ranks.ReadFrom(start + page.Start).Take(target);
                    skip = 0;
                    page.HasMore = page.Start + target < count;
                    break;

                case PageTraversal.SparseCheckpoints:
                    if (page.Checkpoints is null)
                    {
                        // Build anchors over eligible matches, never over the raw number of index keys.
                        var anchors = new List<OrderedIndexEntry>();
                        int matches = 0;
                        foreach (var entry in ordered.SeekAfter(null))
                        {
                            if (!Accepted(entry)) continue;
                            page.CheckBudget(++matches, query.MaximumCandidates);
                            if (matches % page.Delivery.CheckpointStride == 0) anchors.Add(entry);
                            if (matches > page.Start && delivered.Count < limit)
                                delivered.Add(OrderedHit(entry.Key, query.Clauses, evidence));
                        }
                        page.Checkpoints = new(anchors.ToArray(), matches);
                        page.HasMore = matches > page.Start + delivered.Count;
                        page.HasPrevious = page.Start > 0 && delivered.Count > 0;
                        return delivered;
                    }
                    if (page.Start >= page.Checkpoints.Matches) return [];
                    int anchor = page.Start / page.Delivery.CheckpointStride;
                    previous = anchor == 0 ? null : page.Checkpoints.Boundaries[anchor - 1];
                    walk = ordered.SeekAfter(previous);
                    skip %= page.Delivery.CheckpointStride;
                    target = Math.Min(limit, page.Checkpoints.Matches - page.Start);
                    page.HasMore = page.Start + target < page.Checkpoints.Matches;
                    break;

                case PageTraversal.Offset:
                    page.CheckBudget(page.Start, query.MaximumCandidates);
                    walk = ordered.SeekAfter(null);
                    break;

                case PageTraversal.OrderedSeek:
                    if (boundedSeek && previous is null && ordered is IPositionalPageIndex intervals)
                    {
                        var range = MatchingRange(intervals);
                        walk = intervals.ReadFrom(range.Start).Take(range.Count);
                        break;
                    }
                    walk = page.Backwards
                        ? ordered is IReverseOrderedPageIndex reverse && previous is not null
                            ? reverse.SeekBefore(previous)
                            : throw new NotSupportedException("The current order does not support reverse seek.")
                        : ordered.SeekAfter(previous);
                    break;

                default: throw new NotSupportedException("Unsupported scalar traversal.");
            }
            foreach (var entry in walk)
            {
                // A continuation boundary was already inside this same interval. Once we pass
                // the far side there are no more eligible rows, including in reverse traversal.
                if (boundedSeek && page.After is not null && !WithinRange(entry)) break;
                if (!Accepted(entry))
                {
                    if (traversal == PageTraversal.Positional)
                        throw new InvalidDataException("The positional index returned a row outside its matching range.");
                    continue;
                }
                if (skip > 0)
                {
                    skip--;
                    page.Skipped++;
                    continue;
                }
                if (delivered.Count == limit) { page.HasMore = true; break; }
                delivered.Add(OrderedHit(entry.Key, query.Clauses, evidence));
                page.First ??= entry;
                page.Boundary = entry;
                if (delivered.Count == target) break;
            }
            if (target >= 0 && target != delivered.Count)
                throw new InvalidDataException("The ordered index omitted matching rows.");
            if (traversal == PageTraversal.OrderedSeek)
            {
                page.HasPrevious = page.After is not null && ordered is IReverseOrderedPageIndex && delivered.Count > 0;
                if (page.Backwards)
                {
                    delivered.Reverse();
                    (page.HasPrevious, page.HasMore) = (page.HasMore, page.HasPrevious);
                    (page.First, page.Boundary) = (page.Boundary, page.First);
                }
            }
            else page.HasPrevious = page.Start > 0 && delivered.Count > 0;
            return delivered;

            (int Start, int Count) MatchingRange(IPositionalPageIndex index)
            {
                int start = 0, end = index.Count;
                foreach (var input in page.Inputs.Bounds)
                {
                    var slice = Slice(index, order[0], input);
                    start = Math.Max(start, slice.Start);
                    end = Math.Min(end, slice.End);
                }
                return (start, Math.Max(0, end - start));
            }

            bool WithinRange(OrderedIndexEntry entry)
            {
                foreach (var input in page.Inputs.Bounds)
                    if (Interval(entry, input, order[0]) != 0) return false;
                return true;
            }

            bool Accepted(OrderedIndexEntry entry)
            {
                token.ThrowIfCancellationRequested();
                page.Keys++;
                if (traversal == PageTraversal.Offset) page.CheckBudget(++offsetKeys, query.MaximumCandidates);
                if (previous is not null && (page.Backwards
                    ? layout.Comparer.Compare(entry, previous) >= 0
                    : layout.Comparer.Compare(entry, previous) <= 0))
                    throw new InvalidDataException("Invalid ordered index traversal.");
                previous = entry;
                if (mask is not null && !mask.Contains(entry.Key)) return false;
                if (!_rows.TryGetValue(entry.Key, out var row)) throw new InvalidDataException("Missing order row.");
                page.Rows++;
                if (predicate is not null && !predicate(row)) return false;
                if (probes is not null)
                {
                    evidence = 0;
                    for (int i = 0; i < probes.Length; i++) if (probes[i](entry.Key)) evidence |= 1 << i;
                    if (!page.Plan.Includes(evidence)) return false;
                }
                page.Candidates++;
                return true;
            }
        }
        finally { _lock.ExitReadLock(); }
    }

    private void SortHits(IndexHit[] hits, Dictionary<string, SearchScalarRow> rows, OrderField[] order)
    {
        var slots = Slots(order);
        Array.Sort(hits, (a, b) =>
        {
            for (int i = 0; i < slots.Length; i++)
            {
                int slot = slots[i];
                int comparison = PageOrderComparer.CompareValue(rows[a.Key].Get(slot), rows[b.Key].Get(slot), order[i]);
                if (comparison != 0) return comparison;
            }
            return string.CompareOrdinal(a.Key, b.Key);
        });
    }
}
