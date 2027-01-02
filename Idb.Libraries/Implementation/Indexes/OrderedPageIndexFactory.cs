// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Repositories;

namespace InterfaceDB.Engine.Indexes;

public sealed class OrderedPageIndexFactory : IOrderedPageIndexFactory, IPositionalPageIndexFactory
{
    internal static readonly OrderedPageIndexFactory Instance = new();
    public bool SupportsProtectedInput => true;

    public IOrderedPageIndex Create(IComparer<OrderedIndexEntry> comparer) => new Tree(comparer);

    public IPositionalPageIndex CreatePositional(IComparer<OrderedIndexEntry> comparer) => new PositionalPageIndex(comparer);

    private sealed class Tree(IComparer<OrderedIndexEntry> comparer) : IOrderedPageIndex, IReverseOrderedPageIndex
    {
        private readonly SortedSet<OrderedIndexEntry> _entries = new(comparer);
        public void Add(OrderedIndexEntry entry)
        {
            if (!_entries.Add(entry)) throw new InvalidDataException("A duplicate order key was published.");
        }
        public void Remove(OrderedIndexEntry entry)
        {
            if (!_entries.Remove(entry)) throw new InvalidDataException("An order key is missing.");
        }
        public IEnumerable<OrderedIndexEntry> SeekAfter(OrderedIndexEntry? exclusive)
        {
            if (exclusive is null) return _entries;
            var upper = _entries.Max;
            if (upper is null || comparer.Compare(exclusive, upper) >= 0) return [];
            // TreeSubSet descends from the lower bound. Never ask for the subset count,
            // which would walk the entire remaining suffix just to fetch one page.
            return SkipBoundary(_entries.GetViewBetween(exclusive, upper), exclusive);
        }
        public IEnumerable<OrderedIndexEntry> SeekBefore(OrderedIndexEntry exclusive)
        {
            var lower = _entries.Min;
            if (lower is null || comparer.Compare(lower, exclusive) >= 0) yield break;
            foreach (var item in _entries.GetViewBetween(lower, exclusive).Reverse())
                if (comparer.Compare(item, exclusive) < 0) yield return item;
        }
        private IEnumerable<OrderedIndexEntry> SkipBoundary(IEnumerable<OrderedIndexEntry> slice, OrderedIndexEntry boundary)
        {
            foreach (var key in slice)
                if (comparer.Compare(key, boundary) > 0) yield return key;
        }
        public void Dispose() => _entries.Clear();
    }
}

internal sealed class PageOrderComparer(OrderField[] fields) : IComparer<OrderedIndexEntry>
{
    public int Compare(OrderedIndexEntry? x, OrderedIndexEntry? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        for (int i = 0; i < fields.Length; i++)
        {
            var order = CompareValue(x.Values[i], y.Values[i], fields[i]);
            if (order != 0) return order;
        }
        return string.CompareOrdinal(x.Key, y.Key);
    }

    internal static int CompareValue(object? a, object? b, OrderField field)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a is null) return field.NullsLast ? 1 : -1;
        if (b is null) return field.NullsLast ? -1 : 1;
        var order = a is string left ? string.CompareOrdinal(left, (string)b) : ((IComparable)a).CompareTo(b);
        return field.Descending ? -Math.Sign(order) : order;
    }
}
