// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using InterfaceDB.Networking.Routing;

namespace InterfaceDB.Networking.P2P;

/// <summary>Suggest a relay path from the host's directed link measurements. Sum RTTs only
/// to order exploration. End-to-end RTT, queueing, capacity and cost decide the winner.</summary>
internal static class MeasuredPath
{
    public static ImmutableArray<string> Find(RouteRequest request, IReadOnlyList<NetworkNode> relays,
        IEnumerable<LinkObservation> observations, DateTimeOffset now)
    {
        var from = request.Flow.Source;
        var to = request.Flow.Destination;
        var allowed = relays.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var graph = new Dictionary<string, List<LinkObservation>>(StringComparer.Ordinal);
        foreach (var link in observations)
        {
            // Direct is already a mandatory candidate. Never route through an endpoint.
            if (link.ValidUntil <= now || !link.Path.Usable(request.RequiredKbps) ||
                link.Source == link.Destination || link.Source == from && link.Destination == to ||
                link.Source != from && !allowed.Contains(link.Source) ||
                link.Destination != to && !allowed.Contains(link.Destination)) continue;
            if (!graph.TryGetValue(link.Source, out var edges)) graph[link.Source] = edges = [];
            edges.Add(link);
        }

        var costs = new Dictionary<string, double>(StringComparer.Ordinal) { [from] = 0 };
        var previous = new Dictionary<string, string>(StringComparer.Ordinal);
        var queue = new PriorityQueue<string, double>();
        queue.Enqueue(from, 0);
        while (queue.TryDequeue(out var node, out var cost))
        {
            if (cost > costs[node]) continue;
            if (node == to)
            {
                var path = new List<string>();
                while ((node = previous[node]) != from)
                {
                    if (path.Count == PathRules.MaximumRelays) return [];
                    path.Add(node);
                }
                path.Reverse();
                return [.. path];
            }
            if (!graph.TryGetValue(node, out var edges)) continue;
            foreach (var link in edges)
            {
                var next = link.Destination;
                var proposed = cost + link.Path.RoundTripTime.TotalMilliseconds;
                if (costs.TryGetValue(next, out var best) && best <= proposed) continue;
                previous[next] = node;
                costs[next] = proposed;
                queue.Enqueue(next, proposed);
            }
        }
        return [];
    }
}
