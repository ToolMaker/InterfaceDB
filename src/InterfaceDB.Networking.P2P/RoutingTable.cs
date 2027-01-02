// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Frozen;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Bandwidth;

namespace InterfaceDB.Networking.P2P;

/// <summary>Commits route changes atomically at the sender's next GetRoute call.
/// Staging, probes and discovery run outside the lock.</summary>
internal sealed partial class RoutingTable(RoutingOptions options, TimeProvider clock,
    INodeAdmissionPolicy admission, IEnumerable<IRoutePolicy> policies) : INetworkManager, INetworkTopology, IRouteStore, IRelayBandwidthMonitor
{
    private readonly FrozenDictionary<string, IRoutePolicy> _policies =
        policies.ToFrozenDictionary(policy => policy.Name, StringComparer.Ordinal);
    private readonly Dictionary<string, RegisteredNode> _nodes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _relays = new(StringComparer.Ordinal);
    private readonly Dictionary<NetworkFlow, FlowState> _flows = [];
    private readonly RelayCapacity _capacity = new();
    private readonly Lock _gate = new();
    private long _interruption;

    public void Register(NetworkNode node, IRouteParticipant participant) => RegisterCore(node, participant, null);

    private void RegisterCore(NetworkNode node, IRouteParticipant participant, RelayMeter? meter)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(participant);
        node.Validate();
        lock (_gate)
        {
            _nodes.TryGetValue(node.Id, out var old);
            if (old?.Node == node && ReferenceEquals(old.Participant, participant) && old.Meter == meter) return;
            var reset = old is not null && (old.Meter != meter || old.Node.Relay != node.Relay ||
                node.SpareUploadKbps == 0 || node.SpareDownloadKbps == 0);
            _nodes[node.Id] = new(node, participant, meter)
            {
                LastInterruption = reset ? ++_interruption : old?.LastInterruption ?? 0
            };
            if (node.Relay == RelayRole.None) _relays.Remove(node.Id);
            else _relays.Add(node.Id);
            if (old is null) return;
            if (!ReferenceEquals(old.Participant, participant)) Withdraw(node.Id);
            else
            {
                Rebalance(node);
                if (node.Relay != old.Node.Relay || node.Region != old.Node.Region ||
                    node.RegionObservedAt != old.Node.RegionObservedAt)
                    foreach (var flow in _flows.Values) CheckCurrent(flow);
            }
        }
    }

    public bool RemoveNode(string nodeId)
    {
        lock (_gate)
        {
            if (!_nodes.Remove(nodeId)) return false;
            _relays.Remove(nodeId);
            Withdraw(nodeId);
            return true;
        }
    }

    private void Withdraw(string id)
    {
        foreach (var flow in _flows.Values)
        {
            if (flow.Fallback?.Route.Nodes.Contains(id) == true) flow.Fallback = null;
            if (flow.Challenger?.Nodes.Contains(id) == true) flow.ResetChallenge();
            if (flow.Active?.Route.Nodes.Contains(id) == true) Failover(flow);
            else CheckCurrent(flow);
        }
    }

    public void Track(RouteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        if (request.AllowedRelays is { } allowed)
            request = request with { AllowedRelays = allowed.WithComparer(StringComparer.Ordinal) };
        if (!_policies.TryGetValue(request.Policy, out var policy))
            throw new ArgumentException("Register a route policy with this name first.", nameof(request));
        lock (_gate)
        {
            if (_flows.TryGetValue(request.Flow, out var old))
            {
                if (old.Request.EquivalentTo(request)) return;
                _capacity.Release(old);
            }
            _flows[request.Flow] = new(request, policy);
        }
    }

    public bool Untrack(NetworkFlow flow)
    {
        lock (_gate)
        {
            if (!_flows.Remove(flow, out var state)) return false;
            _capacity.Release(state);
            return true;
        }
    }

    public NetworkRoute? GetRoute(NetworkFlow flow)
    {
        lock (_gate)
        {
            if (!_flows.TryGetValue(flow, out var state)) return null;
            CheckCurrent(state);
            return state.Active?.Route;
        }
    }

    public RoutingStatus Inspect(NetworkFlow flow)
    {
        lock (_gate)
        {
            if (!_flows.TryGetValue(flow, out var state))
                return new(null, null, 0, null, RouteAvailability.Untracked, []);
            CheckCurrent(state);
            if (state.Active is { } active)
                return new(active, state.Fallback, state.Wins, state.Request.TargetRtt is { } target
                    ? active.Measurement.RoundTripTime <= target : null, RouteAvailability.Active, []);

            string[] endpoints = [flow.Source, flow.Destination];
            if (endpoints.Any(id => !_nodes.ContainsKey(id)))
                return new(null, null, 0, null, RouteAvailability.MissingParticipant,
                    [.. endpoints.Where(id => !_nodes.ContainsKey(id))]);
            var now = clock.GetUtcNow();
            var denied = endpoints.Where(id => !admission.Allows(_nodes[id].Node, state.Request, now)).ToArray();
            return new(null, null, 0, null, denied.Length > 0
                ? RouteAvailability.AdmissionRequired : RouteAvailability.Unvalidated, [.. denied]);
        }
    }

    private bool Eligible(FlowState flow, NetworkRoute route, DateTimeOffset now, bool mayPreempt = false)
    {
        foreach (var id in route.Nodes)
        {
            if (!_nodes.TryGetValue(id, out var entry) || !admission.Allows(entry.Node, flow.Request, now))
                return false;
            if (id != route.Flow.Source && id != route.Flow.Destination &&
                (!entry.Fresh(now) || !PathRules.CanRelay(entry.Node, flow.Request) ||
                 !_capacity.Fits(entry.Node, flow, mayPreempt, route.NextHop == id)))
                return false;
        }
        return true;
    }

    // A relay can fail and recover between two reads of a standby or a pending switch.
    // Remember the interruption without walking every subscription for each report.
    private bool Interrupted(FlowState state, NetworkRoute route)
    {
        if (state.ValidatedThrough == _interruption) return false;
        foreach (var id in RelayCapacity.Relays(route))
            if (!_nodes.TryGetValue(id, out var node) || node.LastInterruption > state.ValidatedThrough) return true;
        return false;
    }

    private void CheckCurrent(FlowState state)
    {
        var now = clock.GetUtcNow();
        if (state.Challenger is { } pending && Interrupted(state, pending)) state.ResetChallenge();
        if (state.Fallback is { } standby && (standby.ValidUntil <= now || Interrupted(state, standby.Route) ||
            !Eligible(state, standby.Route, now) || NeedsBackup(state, standby.Route)))
            state.Fallback = null;
        if (state.Active is { } primary && (primary.ValidUntil <= now || !Eligible(state, primary.Route, now) ||
            state.Fallback is null && NeedsBackup(state, primary.Route)))
            Failover(state);
    }

    private bool NeedsBackup(FlowState state, NetworkRoute route)
    {
        if (state.Request.RequirePeerFallback)
            foreach (var id in RelayCapacity.Relays(route))
                if (_nodes[id].Node.Relay == RelayRole.Peer) return true;
        return false;
    }

    public bool ReportFailure(NetworkFlow flow, long version)
    {
        lock (_gate)
        {
            if (!_flows.TryGetValue(flow, out var state) || state.Active?.Route.Version != version) return false;
            Failover(state);
            return true;
        }
    }

    private void Failover(FlowState state)
    {
        _capacity.Release(state);
        var now = clock.GetUtcNow();
        if (state.Fallback is { } backup && backup.ValidUntil > now && !Interrupted(state, backup.Route) &&
            Eligible(state, backup.Route, now) && !NeedsBackup(state, backup.Route))
            _capacity.Assign(state, backup);
        ClearStandby(state);
    }

    private static void ClearStandby(FlowState state)
    {
        state.Fallback = null;
        state.ResetChallenge();
        state.Generation++;
    }

    public NetworkFlow[] Flows(bool? background)
    {
        lock (_gate)
        {
            var flows = _flows.Values.Where(state => background == null || (state.Priority <= 0) == background)
                .OrderByDescending(state => state.Priority).ToArray();
            foreach (var state in flows) CheckCurrent(state);
            return flows.Select(state => state.Request.Flow).ToArray();
        }
    }

    public RefreshPlan? Begin(NetworkFlow flow)
    {
        lock (_gate)
        {
            if (!_flows.TryGetValue(flow, out var state) || state.Refreshing) return null;
            CheckCurrent(state);
            var now = clock.GetUtcNow();
            if (!_nodes.TryGetValue(flow.Source, out var a) || !_nodes.TryGetValue(flow.Destination, out var b)
                || !admission.Allows(a.Node, state.Request, now) || !admission.Allows(b.Node, state.Request, now))
                return null;
            var nodes = new Dictionary<string, RegisteredNode>(StringComparer.Ordinal)
            { [flow.Source] = a, [flow.Destination] = b };
            IEnumerable<string> candidates = state.Request.AllowedRelays is { } allowed ? allowed : _relays;
            foreach (var id in candidates)
            {
                if (!_nodes.TryGetValue(id, out var relay) || !relay.Fresh(now) ||
                    !PathRules.CanRelay(relay.Node, state.Request) ||
                    !admission.Allows(relay.Node, state.Request, now)) continue;
                if (!_capacity.Fits(relay.Node, state, mayPreempt: true))
                {
                    // A single-flow refresh might run without the regular sweep.
                    foreach (var expired in _capacity.Expired(id, now)) CheckCurrent(expired);
                    if (!_capacity.Fits(relay.Node, state, mayPreempt: true)) continue;
                }
                nodes[id] = relay;
            }
            state.Refreshing = true;
            return new(state, state.Generation, state.Cursor++, nodes, state.Active?.Route,
                state.Fallback?.Route, state.Challenger);
        }
    }

    public void End(RefreshPlan plan)
    {
        lock (_gate) plan.Owner.Refreshing = false;
    }

    public void Commit(RefreshPlan plan, IReadOnlyList<RouteValidation> readings)
    {
        lock (_gate)
        {
            var state = plan.Owner;
            if (!_flows.TryGetValue(state.Request.Flow, out var current) || current != state ||
                plan.Generation != state.Generation) return;
            var now = clock.GetUtcNow();
            bool Unchanged(NetworkRoute route) =>
                route.Nodes.All(id => _nodes.TryGetValue(id, out var live) && plan.Nodes.TryGetValue(id, out var before) &&
                    ReferenceEquals(before.Registration, live.Registration) &&
                    (id == route.Flow.Source || id == route.Flow.Destination ||
                     before.LastInterruption == live.LastInterruption));
            if (plan.Active != null && !Unchanged(plan.Active)) return;
            var candidates = readings.Where(x => x.ValidUntil > now && Unchanged(x.Route) &&
                    Eligible(state, x.Route, now, mayPreempt: true))
                .OrderBy(x => x.Score).ThenBy(x => x.Route.Nodes.Length)
                .ThenByDescending(x => RemainingCapacity(state, x.Route)).ToArray();
            bool CanBackUp(NetworkRoute primary, RouteValidation other) =>
                Independent(primary, other.Route) && !NeedsBackup(state, other.Route) && Eligible(state, other.Route, now);
            var valid = candidates.Where(x => !NeedsBackup(state, x.Route) ||
                candidates.Any(other => CanBackUp(x.Route, other))).ToArray();
            if (valid.Length == 0)
            {
                _capacity.Release(state);
                state.ResetChallenge();
                state.Fallback = null;
                return;
            }

            var winner = Choose(state, valid);
            state.ValidatedThrough = _interruption;
            var displaced = new HashSet<FlowState>();
            foreach (var id in RelayCapacity.Relays(winner.Route))
                displaced.UnionWith(_capacity.Excess(_nodes[id].Node, state, winner.Route.NextHop == id));
            foreach (var other in displaced) _capacity.Release(other);
            _capacity.Assign(state, winner);
            foreach (var other in displaced) Failover(other);
            state.Fallback = valid.FirstOrDefault(x => x != winner && CanBackUp(winner.Route, x));
            CheckCurrent(state);
        }
    }

    private long RemainingCapacity(FlowState state, NetworkRoute route)
    {
        var remaining = long.MaxValue;
        foreach (var id in RelayCapacity.Relays(route))
            remaining = Math.Min(remaining, _capacity.Remaining(_nodes[id].Node, state, route.NextHop == id));
        return remaining;
    }

    private RouteValidation Choose(FlowState state, RouteValidation[] valid)
    {
        var best = valid[0];
        var active = valid.FirstOrDefault(v => v.Route.Version == state.Active?.Route.Version);
        // A failed active path needs an immediate tested replacement. A healthy one gets hysteresis.
        if (active is null || best.Score >= active.Score ||
            best.Score > active.Score * (1 - options.MinimumImprovementFraction))
        {
            state.ResetChallenge();
            return active ?? best;
        }
        state.Wins = state.Challenger?.Version == best.Route.Version ? state.Wins + 1 : 1;
        state.Challenger = best.Route;
        if (state.Wins < options.RequiredImprovements) return active;
        state.ResetChallenge();
        return best;
    }

    private static bool Independent(NetworkRoute a, NetworkRoute b)
    {
        foreach (var id in RelayCapacity.Relays(a))
            if (b.Nodes.Contains(id)) return false;
        return true;
    }
}
