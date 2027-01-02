// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Indexes;

/// <summary>Optional capability for an ordered factory. Request rank maintenance only for a layout that uses it.</summary>
public interface IPositionalPageIndexFactory
{
    IPositionalPageIndex CreatePositional(IComparer<OrderedIndexEntry> comparer);
}

/// <summary>Rows in the complete order. LowerBound locates the first nonnegative comparison.
/// ReadFrom uses a zero-based rank. Implement both without walking the preceding rows.</summary>
public interface IPositionalPageIndex : IOrderedPageIndex
{
    int Count { get; }
    int LowerBound(Func<OrderedIndexEntry, int> compare);
    IEnumerable<OrderedIndexEntry> ReadFrom(int position);
}

/// <summary>Optional reverse navigation in descending traversal order, excluding the boundary.</summary>
public interface IReverseOrderedPageIndex
{
    IEnumerable<OrderedIndexEntry> SeekBefore(OrderedIndexEntry exclusive);
}
