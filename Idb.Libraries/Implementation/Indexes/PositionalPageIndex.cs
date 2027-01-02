// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Indexes;

// An AVL tree with subtree sizes. Each mutation maintains both height and cardinality along
// the changed path. Stores pay for these counters only after requesting a positional layout.
internal sealed class PositionalPageIndex(IComparer<OrderedIndexEntry> comparer)
    : IPositionalPageIndex, IReverseOrderedPageIndex
{
    private sealed class Node(OrderedIndexEntry item)
    {
        internal OrderedIndexEntry Item = item;
        internal Node? Left, Right;
        internal int Height = 1, Size = 1;

        internal void Refresh()
        {
            Height = 1 + Math.Max(Left?.Height ?? 0, Right?.Height ?? 0);
            Size = 1 + (Left?.Size ?? 0) + (Right?.Size ?? 0);
        }

        private int Tilt => (Left?.Height ?? 0) - (Right?.Height ?? 0);

        internal Node Balance()
        {
            Refresh();
            if (Tilt > 1)
            {
                if (Left!.Tilt < 0) Left = Left.RotateLeft();
                return RotateRight();
            }
            if (Tilt < -1)
            {
                if (Right!.Tilt > 0) Right = Right.RotateRight();
                return RotateLeft();
            }
            return this;
        }

        private Node RotateLeft()
        {
            var pivot = Right!;
            Right = pivot.Left;
            pivot.Left = this;
            Refresh();
            pivot.Refresh();
            return pivot;
        }

        private Node RotateRight()
        {
            var pivot = Left!;
            Left = pivot.Right;
            pivot.Right = this;
            Refresh();
            pivot.Refresh();
            return pivot;
        }
    }

    private Node? _root;
    public int Count => _root?.Size ?? 0;
    public void Add(OrderedIndexEntry entry) => _root = Insert(_root, entry);
    public void Remove(OrderedIndexEntry entry) => _root = Delete(_root, entry);
    public void Dispose() => _root = null;

    private Node Insert(Node? node, OrderedIndexEntry item)
    {
        if (node is null) return new(item);
        int comparison = comparer.Compare(item, node.Item);
        if (comparison == 0) throw new InvalidDataException("A duplicate order key was published.");
        if (comparison < 0) node.Left = Insert(node.Left, item);
        else node.Right = Insert(node.Right, item);
        return node.Balance();
    }

    private Node? Delete(Node? node, OrderedIndexEntry item)
    {
        if (node is null) throw new InvalidDataException("An order key is missing.");
        int comparison = comparer.Compare(item, node.Item);
        if (comparison < 0) node.Left = Delete(node.Left, item);
        else if (comparison > 0) node.Right = Delete(node.Right, item);
        else
        {
            if (node.Left is null) return node.Right;
            if (node.Right is null) return node.Left;
            var successor = node.Right;
            while (successor.Left is not null) successor = successor.Left;
            node.Item = successor.Item;
            node.Right = Delete(node.Right, successor.Item);
        }
        return node.Balance();
    }

    public int LowerBound(Func<OrderedIndexEntry, int> compare)
    {
        int rank = 0;
        for (var node = _root; node is not null;)
        {
            if (compare(node.Item) < 0)
            {
                rank += (node.Left?.Size ?? 0) + 1;
                node = node.Right;
            }
            else node = node.Left;
        }
        return rank;
    }

    public IEnumerable<OrderedIndexEntry> SeekAfter(OrderedIndexEntry? exclusive) =>
        ReadFrom(exclusive is null ? 0 : LowerBound(entry => comparer.Compare(entry, exclusive) <= 0 ? -1 : 1));

    public IEnumerable<OrderedIndexEntry> SeekBefore(OrderedIndexEntry exclusive) =>
        Walk(Count - LowerBound(entry => comparer.Compare(entry, exclusive)), backwards: true);

    public IEnumerable<OrderedIndexEntry> ReadFrom(int position) => Walk(position, backwards: false);

    private IEnumerable<OrderedIndexEntry> Walk(int skip, bool backwards)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        if (_root is null || skip >= _root.Size) yield break;
        var path = new Stack<Node>(_root.Height);
        var node = _root;
        while (true)
        {
            while (node is not null)
            {
                var first = backwards ? node.Right : node.Left;
                var before = first?.Size ?? 0;
                if (skip > before)
                {
                    skip -= before + 1;
                    node = backwards ? node.Left : node.Right;
                }
                else
                {
                    path.Push(node);
                    if (before == skip) { skip = 0; break; }
                    node = first;
                }
            }
            if (!path.TryPop(out var current)) yield break;
            yield return current.Item;
            node = backwards ? current.Left : current.Right;
        }
    }
}
