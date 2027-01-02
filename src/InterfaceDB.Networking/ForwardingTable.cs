// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Networking.Routing;

/// <summary>A per-node table for an in-process participant, or for the receiving side of a
/// host-provided control channel. Staging never selects a route. Senders use INetworkManager
/// to obtain the active version. Older versions remain usable for in-flight messages.</summary>
public sealed class ForwardingTable : IRouteParticipant
{
    private readonly string _node;
    private readonly TimeProvider _clock;
    private readonly int _limit;
    private readonly Dictionary<(NetworkFlow, long), Entry> _entries = [];
    private readonly PriorityQueue<(NetworkFlow, long), DateTimeOffset> _expiry = new();
    private readonly Lock _gate = new();

    public ForwardingTable(string nodeId, int capacity = 4096, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _node = nodeId;
        _clock = clock ?? TimeProvider.System;
        _limit = capacity;
    }

    public ValueTask<RouteAcknowledgement> StageAsync(RouteStage stage, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stage);
        cancellationToken.ThrowIfCancellationRequested();
        var route = stage.Route;
        var index = route.Nodes.IndexOf(_node);
        if (index < 0 || stage.Ticket == Guid.Empty || route.Version <= 0)
            throw new ArgumentException("Invalid route stage for this participant.", nameof(stage));
        var key = (route.Flow, route.Version);
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            Prune(now);
            if (stage.RetainUntil <= now) throw new TimeoutException("The route stage has expired.");
            if (_entries.TryGetValue(key, out var prior))
            {
                if (!prior.Route.Nodes.AsSpan().SequenceEqual(route.Nodes.AsSpan()))
                    throw new InvalidOperationException("A route version cannot be rebound.");
                if (stage.RetainUntil > prior.Until) _entries[key] = prior with { Until = stage.RetainUntil };
            }
            else
            {
                if (_entries.Count >= _limit) throw new IOException("The forwarding table is full.");
                _entries.Add(key, new(route, index, stage.RetainUntil));
                _expiry.Enqueue(key, stage.RetainUntil);
            }
        }
        return ValueTask.FromResult(new RouteAcknowledgement(_node, route.Version, stage.Ticket));
    }

    /// <summary>Reject unknown, expired or misdirected traffic. A null next hop on success
    /// means this is the destination. Use a null previous hop only at the source.</summary>
    public bool TryForward(NetworkFlow flow, long version, string? previousHop, out string? nextHop)
    {
        nextHop = null;
        lock (_gate)
        {
            Prune(_clock.GetUtcNow());
            if (!_entries.TryGetValue((flow, version), out var entry)) return false;
            var path = entry.Route.Nodes;
            var i = entry.Index;
            if (previousHop != (i == 0 ? null : path[i - 1])) return false;
            nextHop = i + 1 < path.Length ? path[i + 1] : null;
            return true;
        }
    }

    // Keep only one expiry token per entry even if a healthy route is renewed very frequently.
    private void Prune(DateTimeOffset now)
    {
        while (_expiry.TryPeek(out var key, out var expiry) && expiry <= now)
        {
            _expiry.Dequeue();
            if (_entries[key].Until > now) _expiry.Enqueue(key, _entries[key].Until);
            else _entries.Remove(key);
        }
    }

    private sealed record Entry(NetworkRoute Route, int Index, DateTimeOffset Until);
}
