// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Tools.Designer.Architecture;

/// <summary>Arrange related declarations in local clusters. Bounded sweeps over free grid cells
/// shorten the wires without allowing overlap or requiring an acyclic graph.</summary>
internal sealed class DependencyGrid
{
    internal readonly record struct Cell(int X, int Y);
    private readonly record struct Neighbor(int Id, int Direction);
    private readonly List<Neighbor>[] _adjacent;
    private readonly Cell[] _positions;
    private readonly int[] _occupants;
    public int Columns { get; }
    public int Rows { get; }
    public Cell this[int id] => _positions[id];

    public DependencyGrid(int size, IEnumerable<(int From, int To)> links)
    {
        Columns = Math.Clamp((int)Math.Round(Math.Sqrt(size * .43)), Math.Min(3, size), size);
        Rows = (size + Columns - 1) / Columns;
        _positions = new Cell[size];
        _occupants = Enumerable.Repeat(-1, Columns * Rows).ToArray();
        _adjacent = Enumerable.Range(0, size).Select(_ => new List<Neighbor>()).ToArray();
        foreach (var (from, to) in links)
        {
            _adjacent[from].Add(new(to, 1));
            _adjacent[to].Add(new(from, -1));
        }

        // Keep separate inheritance trees and isolated implementations close at the start.
        var order = Enumerable.Range(0, size).OrderByDescending(i => _adjacent[i].Count).ToArray();
        var components = Components(order);
        var next = 0;
        foreach (var component in components.OrderByDescending(c => c.Count))
        {
            foreach (var i in component)
            {
                var x = next % Columns;
                var y = next / Columns;
                Place(i, new(y % 2 == 0 ? x : Columns - 1 - x, y));
                next++;
            }
        }
        for (int step = 0; step < 9; step++)
        {
            bool changed = false;
            foreach (var id in order)
                if (_adjacent[id].Count > 0) changed |= Improve(id);
            if (!changed) break;
        }
    }

    private IEnumerable<List<int>> Components(int[] order)
    {
        var visited = new bool[order.Length];
        foreach (var start in order)
        {
            if (visited[start]) continue;
            visited[start] = true;
            var group = new List<int> { start };
            for (int i = 0; i < group.Count; i++)
            {
                foreach (var other in _adjacent[group[i]].OrderBy(e => e.Direction).ThenByDescending(e => _adjacent[e.Id].Count))
                {
                    if (visited[other.Id]) continue;
                    visited[other.Id] = true;
                    group.Add(other.Id);
                }
            }
            yield return group;
        }
    }

    private void Place(int id, Cell point)
    {
        _occupants[point.X + point.Y * Columns] = id;
        if (id >= 0) _positions[id] = point;
    }

    private bool Improve(int id)
    {
        var old = _positions[id];
        var target = old;
        int sumX = 0, sumY = 0;
        foreach (var neighbor in _adjacent[id])
        {
            var p = _positions[neighbor.Id];
            sumX += p.X - neighbor.Direction;
            sumY += p.Y;
        }
        int best = 0;
        int count = _adjacent[id].Count;
        Search(new((sumX + count / 2) / count, (sumY + count / 2) / count));
        Search(old);
        if (target == old) return false;
        Place(_occupants[target.X + target.Y * Columns], old);
        Place(id, target);
        return true;

        void Search(Cell center)
        {
            for (int x = Math.Max(0, center.X - 1); x <= Math.Min(Columns - 1, center.X + 1); x++)
            for (int y = Math.Max(0, center.Y - 2); y <= Math.Min(Rows - 1, center.Y + 2); y++)
            {
                int other = _occupants[x + y * Columns];
                if (other == id) continue;
                var cell = new Cell(x, y);
                int delta = CostChange(id, old, cell, other);
                if (other >= 0) delta += CostChange(other, cell, old, id);
                if (delta >= best) continue;
                best = delta;
                target = cell;
            }
        }
    }

    private int CostChange(int id, Cell current, Cell candidate, int swap)
    {
        var delta = 0;
        foreach (var edge in _adjacent[id])
        {
            var neighbor = _positions[edge.Id];
            if (edge.Id == swap && id > swap) continue;
            delta += Cost(candidate, edge.Id == swap ? current : neighbor, edge.Direction)
                     - Cost(current, neighbor, edge.Direction);
        }
        return delta;
    }

    private static int Cost(Cell point, Cell neighbor, int direction)
    {
        int dx = (neighbor.X - point.X) * direction;
        int dy = Math.Abs(neighbor.Y - point.Y);
        int horizontal = dx switch
        {
            1 => 0, 0 => 43, -1 => 57, _ => 65 * (Math.Abs(dx) - 1) + (dx < 0 ? 57 : 0)
        };
        return horizontal + dy * 13;
    }
}
