// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Tools.Designer.Architecture;

internal sealed record PlacedNode(MapNode Node, int Index, int X, int Y, string Label);
internal sealed record PlacedArrow(MapArrow Arrow, int Start, int End, string Curve, string Tip, int MidX, int MidY);

/// <summary>Stable dependency lanes for a folder or project. Place callers toward the left
/// and group neighbours vertically. A cycle has no special ordering requirements.</summary>
internal sealed record ArchitectureLayout(int Width, int Height, int CardWidth, int CardHeight, PlacedNode[] Nodes, PlacedArrow[] Arrows)
{
    private const int Padding = 21;
    public PlacedArrow[] Counts { get; init; } = [];

    public static ArchitectureLayout Arrange(ArchitectureNavigation view)
    {
        var nodes = view.MapNodes;
        if (nodes.Length == 0) return new(0, 0, 0, 0, [], []);
        bool detailed = view.NamespaceMap && nodes.Length <= 24;
        var width = detailed ? 222 : 180;
        var height = detailed ? 70 : 34;
        var column = width + (detailed ? 76 : 44);
        var row = height + (detailed ? 20 : 9);
        var indexes = nodes.Select((n, i) => (n.Key, i)).ToDictionary(e => e.Key, e => e.i);
        var arrows = view.Arrows.Where(a => a.From.Key != a.To.Key).ToArray();
        var grid = new DependencyGrid(nodes.Length, arrows.Select(a => (indexes[a.From.Key], indexes[a.To.Key])));
        var placements = new PlacedNode[nodes.Length];
        var prefix = view.Projects || view.NamespaceMap && !detailed ? CommonPrefix(nodes) : "";
        var names = nodes.Select(n => n.Name).ToHashSet(StringComparer.Ordinal);
        var duplicates = nodes.GroupBy(n => n.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        for (int i = 0; i < nodes.Length; i++)
        {
            var name = nodes[i].Name;
            var shortName = name.StartsWith(prefix, StringComparison.Ordinal) && !names.Contains(name[prefix.Length..])
                ? name[prefix.Length..] : name;
            if (duplicates.Contains(name) && nodes[i].Type is { } type)
                shortName += " · " + type.ProjectName.Split('.').Last();
            int x = Padding + column * grid[i].X;
            int y = Padding + row * grid[i].Y;
            placements[i] = new(nodes[i], i, x, y, shortName);
        }
        var pairs = arrows.Select(a => (a.From.Key, a.To.Key)).ToHashSet();
        var curves = arrows.Select(a => Connect(a, placements[indexes[a.From.Key]], placements[indexes[a.To.Key]],
            width, height, row, pairs.Contains((a.To.Key, a.From.Key)))).ToArray();
        var counts = new List<PlacedArrow>();
        if (detailed)
        {
            // Prefer the busiest links. Keep labels out of cards and leave room for other arrows.
            foreach (var curve in curves.OrderByDescending(c => c.Arrow.Connections.Length))
            {
                if (placements[curve.Start].X == placements[curve.End].X) continue;
                if (placements.Any(p => curve.MidX >= p.X - 22 && curve.MidX <= p.X + width + 22 &&
                    curve.MidY >= p.Y - 14 && curve.MidY <= p.Y + height + 14)) continue;
                if (counts.Any(c => Math.Abs(curve.MidX - c.MidX) < 43 && Math.Abs(curve.MidY - c.MidY) < 26)) continue;
                counts.Add(curve);
            }
        }
        return new(Padding * 2 + (grid.Columns - 1) * column + width,
            Padding * 2 + (grid.Rows - 1) * row + height, width, height, placements, curves) { Counts = [.. counts] };
    }

    private static string CommonPrefix(MapNode[] nodes)
    {
        var common = nodes.Where(n => n.Name.Contains('.')).GroupBy(n => n.Name.Split('.')[0])
            .OrderByDescending(g => g.Count()).FirstOrDefault();
        return common != null && common.Count() > nodes.Length / 2 ? common.Key + "." : "";
    }

    private static PlacedArrow Connect(MapArrow arrow, PlacedNode a, PlacedNode b, int width, int height, int row, bool reciprocal)
    {
        var same = a.X == b.X;
        int direction = a.X <= b.X ? 1 : -1;
        if (same) direction = a.Y < b.Y ? 1 : -1;
        int startX = a.X + (direction > 0 ? width : 0);
        int endX = b.X + ((direction < 0) != same ? width : 0);
        int offset = reciprocal && !same ? -direction * (height > 40 ? 15 : 6) : 0;
        int startY = a.Y + height / 2 + Math.Clamp((b.Y - a.Y) / row, -8, 8) + offset;
        int endY = b.Y + height / 2 + Math.Clamp((a.Y - b.Y) / row, -8, 8) + offset;
        int bend = same ? 25 : Math.Max(26, Math.Abs(endX - startX) / 2);
        int sign = same ? -direction : direction;
        var curve = $"M{startX} {startY} C{startX + direction * bend} {startY} {endX - sign * bend} {endY} {endX} {endY}";
        var tip = $"M{endX - sign * 7} {endY - 4} L{endX} {endY} L{endX - sign * 7} {endY + 4}";
        return new(arrow, a.Index, b.Index, curve, tip, (startX + endX) / 2, (startY + endY) / 2);
    }
}
