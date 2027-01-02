// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;

namespace InterfaceDB.Networking.Routing.Groups;

/// <summary>Sweep the predicted horizontal extents, then test closest approach in two
/// dimensions over the same time window. Connected components share a decision maker.</summary>
internal sealed class InteractionGrouper(GroupingOptions options) : IInteractionGrouper
{
    private readonly record struct Motion(string Id, double X, double Y, double Dx, double Dy)
    {
        public double Left => Math.Min(X, X + Dx);
        public double Right => Math.Max(X, X + Dx);
    }

    public IEnumerable<ImmutableArray<string>> Partition(ImmutableArray<InteractionMember> members)
    {
        var horizon = options.PredictionHorizon.TotalSeconds;
        var radius = options.InteractionRadius;
        var tracks = members.Select(m => new Motion(m.Id, m.X, m.Y, m.VelocityX * horizon, m.VelocityY * horizon))
            .OrderBy(m => m.Left).ThenBy(m => m.Id, StringComparer.Ordinal).ToArray();
        var parent = Enumerable.Range(0, tracks.Length).ToArray();

        int Root(int index)
        {
            while (parent[index] != index)
            {
                parent[index] = parent[parent[index]];
                index = parent[index];
            }
            return index;
        }

        for (var i = 0; i < tracks.Length; ++i)
        {
            var a = tracks[i];
            if (!double.IsFinite(a.X + a.Dx) || !double.IsFinite(a.Y + a.Dy))
                throw new ArgumentException("Positions and predicted positions must be finite.", nameof(members));
            for (var j = i + 1; j < tracks.Length && tracks[j].Left <= a.Right + radius; ++j)
            {
                var first = Root(i);
                var second = Root(j);
                if (first != second && WithinRadius(a, tracks[j], radius)) parent[second] = first;
            }
        }

        return Enumerable.Range(0, tracks.Length).GroupBy(Root)
            .Select(group => group.Select(index => tracks[index].Id).Order(StringComparer.Ordinal).ToImmutableArray())
            .OrderBy(group => group[0], StringComparer.Ordinal);
    }

    private static bool WithinRadius(Motion a, Motion b, double radius)
    {
        var x = a.X - b.X;
        var y = a.Y - b.Y;
        var dx = a.Dx - b.Dx;
        var dy = a.Dy - b.Dy;
        var squared = dx * dx + dy * dy;
        var t = squared == 0 ? 0 : Math.Clamp(-(x * dx + y * dy) / squared, 0, 1);
        return double.Hypot(x + t * dx, y + t * dy) <= radius;
    }
}
