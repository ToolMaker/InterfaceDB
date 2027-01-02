// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Routing;

namespace InterfaceDB.Networking.P2P;

internal sealed partial class RoutingTable : IPublicationPlanner
{
    public PublicationPlan PlanSingleUpload(string source, string stream, IEnumerable<string> subscribers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(stream);
        ArgumentNullException.ThrowIfNull(subscribers);
        // Enumerate host input outside the routing lock.
        var targets = subscribers.Distinct(StringComparer.Ordinal)
            .Select(id => new NetworkFlow(source, id, stream)).ToArray();
        PublicationPlan Defer() => new([], false, [.. targets]);
        if (targets.Length == 0) return Defer();

        lock (_gate)
        {
            var states = new FlowState[targets.Length];
            for (var i = 0; i < targets.Length; i++)
            {
                if (!_flows.TryGetValue(targets[i], out var state)) return Defer();
                if (!state.Request.SharedPublication || !state.Request.RequireRelay ||
                    (i > 0 && states[0].Request.RequiredKbps != state.Request.RequiredKbps))
                    throw new ArgumentException("Use shared relay subscriptions with a common rate.", nameof(subscribers));
                CheckCurrent(state);
                if (state.Active is null) return Defer();
                states[i] = state;
            }

            var first = states[0];
            var hub = first.Active!.Route.NextHop;
            if (!states.All(s => s.Active!.Route.NextHop == hub))
            {
                // A common hub must be either the first subscriber's active path or its
                // tested standby. Prefer the choice that changes fewer subscriptions.
                var alternative = first.Fallback?.Route.NextHop;
                if (alternative is not null &&
                    states.Count(s => s.Active!.Route.NextHop == alternative) >
                    states.Count(s => s.Active!.Route.NextHop == hub))
                    (hub, alternative) = (alternative, hub);
                if (!TryConsolidate(states, hub))
                {
                    if (alternative is null || !TryConsolidate(states, alternative)) return Defer();
                    hub = alternative;
                }
            }

            var branch = new PublicationBranch(hub,
                [.. states.Select(s => new PublicationTarget(s.Request.Flow, s.Active!.Route.Version))]);
            return new([branch], false, []);
        }
    }

    private bool TryConsolidate(FlowState[] states, string hub)
    {
        var moving = new HashSet<FlowState>();
        foreach (var state in states)
        {
            if (state.Active!.Route.NextHop == hub) continue;
            if (state.Fallback?.Route.NextHop != hub) return false;
            moving.Add(state);
        }
        if (!_capacity.CanPromote(moving, _nodes)) return false;
        foreach (var state in moving) _capacity.Release(state);
        foreach (var state in moving)
        {
            _capacity.Assign(state, state.Fallback!);
            ClearStandby(state);
        }
        return true;
    }
}
