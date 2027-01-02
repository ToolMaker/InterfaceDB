// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Routing;

namespace InterfaceDB.Networking.P2P;

internal readonly record struct ReservedRates(long Upload, long Download);

/// <summary>Only the active route reserves bandwidth. Charge each outgoing copy, and
/// share ingress only when the application promises a single publication at the first hub.</summary>
internal sealed class RelayCapacity
{
    private readonly record struct Ingress(string Source, string Stream, long Rate);

    private static Ingress? Shared(FlowState flow, bool firstHop) =>
        firstHop && flow.Request.SharedPublication
            ? new(flow.Request.Flow.Source, flow.Request.Flow.Stream, flow.Request.RequiredKbps)
            : null;

    private sealed class Usage
    {
        private readonly Dictionary<Ingress, int> _copies = [];
        public long Upload { get; private set; }
        public long Download { get; private set; }

        // Calculate the remaining budget for a new or revalidated path without mutating live usage.
        public long Remaining(NetworkNode node, FlowState flow, bool firstHop, bool replacing)
        {
            var demand = flow.Request.RequiredKbps;
            var up = node.SpareUploadKbps - Upload;
            var down = node.SpareDownloadKbps - Download;
            var next = Shared(flow, firstHop);
            if (replacing)
            {
                var old = Shared(flow, flow.Active!.Route.NextHop == node.Id);
                if (old == next) return Math.Min(up, down);
                if (old is null || _copies[old.Value] == 1) down += demand;
            }
            else up -= demand;
            if (next is null || !_copies.ContainsKey(next.Value)) down -= demand;
            return Math.Min(up, down);
        }

        public void Add(FlowState flow, bool firstHop)
        {
            var demand = flow.Request.RequiredKbps;
            Upload += demand;
            if (Shared(flow, firstHop) is { } key)
            {
                _copies[key] = _copies.GetValueOrDefault(key) + 1;
                if (_copies[key] > 1) return;
            }
            Download += demand;
        }

        public void Remove(FlowState flow, bool firstHop)
        {
            var demand = flow.Request.RequiredKbps;
            Upload -= demand;
            if (Shared(flow, firstHop) is { } key)
            {
                if (--_copies[key] > 0) return;
                _copies.Remove(key);
            }
            Download -= demand;
        }
    }

    private sealed class Reservations
    {
        public readonly HashSet<FlowState> Users = [];
        public readonly Usage Rates = new();
    }

    private readonly Dictionary<string, Reservations> _allocations = new(StringComparer.Ordinal);

    public ReservedRates Reserved(string id) => _allocations.TryGetValue(id, out var state)
        ? new(state.Rates.Upload, state.Rates.Download) : default;

    public void Release(FlowState flow)
    {
        if (flow.Active is not { } active) return;
        foreach (var id in Relays(active.Route))
        {
            var allocation = _allocations[id];
            allocation.Users.Remove(flow);
            allocation.Rates.Remove(flow, active.Route.NextHop == id);
            if (allocation.Users.Count == 0) _allocations.Remove(id);
        }
        flow.Active = null;
    }

    public void Assign(FlowState flow, RouteValidation selected)
    {
        Release(flow);
        foreach (var id in Relays(selected.Route))
        {
            if (!_allocations.TryGetValue(id, out var allocation)) _allocations[id] = allocation = new();
            allocation.Users.Add(flow);
            allocation.Rates.Add(flow, selected.Route.NextHop == id);
        }
        flow.Active = selected;
    }

    public long Remaining(NetworkNode node, FlowState flow, bool firstHop) =>
        _allocations.TryGetValue(node.Id, out var state)
            ? state.Rates.Remaining(node, flow, firstHop, state.Users.Contains(flow))
            : Math.Min(node.SpareUploadKbps, node.SpareDownloadKbps) - flow.Request.RequiredKbps;

    public bool Fits(NetworkNode node, FlowState flow, bool mayPreempt, bool firstHop = true)
    {
        if (Remaining(node, flow, firstHop) >= 0) return true;
        if (!mayPreempt || !_allocations.TryGetValue(node.Id, out var state)) return false;
        var kept = new Usage();
        if (kept.Remaining(node, flow, firstHop, false) < 0) return false;
        kept.Add(flow, firstHop);
        foreach (var other in state.Users)
        {
            if (other == flow || other.Priority < flow.Priority) continue;
            var first = other.Active!.Route.NextHop == node.Id;
            if (kept.Remaining(node, other, first, false) < 0) return false;
            kept.Add(other, first);
        }
        return true;
    }

    // Standbys are tested but not reserved. Check the combined cost before switching
    // a whole publication. No flow or reservation changes if the last leg would fail.
    public bool CanPromote(IReadOnlySet<FlowState> moving, IReadOnlyDictionary<string, RegisteredNode> nodes)
    {
        var forecast = new Dictionary<string, Usage>(StringComparer.Ordinal);
        foreach (var flow in moving)
        {
            var route = flow.Fallback!.Route;
            foreach (var id in Relays(route))
            {
                if (!forecast.TryGetValue(id, out var usage))
                {
                    forecast[id] = usage = new();
                    if (_allocations.TryGetValue(id, out var existing))
                        foreach (var other in existing.Users)
                            if (!moving.Contains(other)) usage.Add(other, other.Active!.Route.NextHop == id);
                }
                var first = route.NextHop == id;
                if (usage.Remaining(nodes[id].Node, flow, first, false) < 0) return false;
                usage.Add(flow, first);
            }
        }
        return true;
    }

    public IEnumerable<FlowState> Expired(string id, DateTimeOffset now) =>
        _allocations.TryGetValue(id, out var state)
            ? state.Users.Where(s => s.Active!.ValidUntil <= now).ToArray() : [];

    public IEnumerable<FlowState> Excess(NetworkNode node, FlowState? incoming = null, bool firstHop = true)
    {
        if (!_allocations.TryGetValue(node.Id, out var state)) yield break;
        if (incoming is null
            ? state.Rates.Upload <= node.SpareUploadKbps && state.Rates.Download <= node.SpareDownloadKbps
            : Remaining(node, incoming, firstHop) >= 0) yield break;

        var kept = new Usage();
        if (incoming is not null) kept.Add(incoming, firstHop);
        foreach (var flow in state.Users.OrderByDescending(f => f.Priority))
        {
            if (flow == incoming) continue;
            var first = flow.Active!.Route.NextHop == node.Id;
            if (kept.Remaining(node, flow, first, false) < 0) yield return flow;
            else kept.Add(flow, first);
        }
    }

    internal static ReadOnlySpan<string> Relays(NetworkRoute route) =>
        route.Nodes.AsSpan(1, route.Nodes.Length - 2);
}
