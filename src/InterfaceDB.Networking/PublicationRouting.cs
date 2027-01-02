// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;

namespace InterfaceDB.Networking.Routing;

/// <summary>One subscriber's staged path. The transport sends this header with the shared payload.</summary>
public sealed record PublicationTarget(NetworkFlow Flow, long Version);
public sealed record PublicationBranch(string NextHop, ImmutableArray<PublicationTarget> Targets);

/// <summary>Send one copy per branch. Unavailable targets must not be silently sent direct.</summary>
public sealed record PublicationPlan(ImmutableArray<PublicationBranch> Branches, bool DeliverLocally,
    ImmutableArray<NetworkFlow> Unavailable);

/// <summary>Group an identical, explicitly shared publication by next hop. The application
/// supplies authorised subscribers and owns transport, delivery and deduplication.</summary>
public static class PublicationRouting
{
    public static PublicationPlan PlanPublication(this INetworkManager manager, string source, string stream,
        IEnumerable<string> subscribers)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(stream);
        ArgumentNullException.ThrowIfNull(subscribers);
        var plan = new Builder();
        foreach (var destination in subscribers.Distinct(StringComparer.Ordinal))
        {
            var flow = new NetworkFlow(source, destination, stream);
            var route = manager.GetRoute(flow);
            if (route is null || route.Flow != flow) plan.Unavailable.Add(flow);
            else plan.Forward(route.NextHop, new(flow, route.Version));
        }
        return plan.Build();
    }

    /// <summary>At a relay or destination, verify every target against the authenticated
    /// previous hop and the staged version. Never re-resolve an in-flight publication.</summary>
    public static PublicationPlan PlanForwarding(this ForwardingTable table, string previousHop,
        IReadOnlyList<PublicationTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(previousHop);
        ArgumentNullException.ThrowIfNull(targets);
        var plan = new Builder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        NetworkFlow? first = null;
        foreach (var target in targets)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(target.Flow);
            first ??= target.Flow;
            if (target.Flow.Source != first.Source || target.Flow.Stream != first.Stream ||
                !seen.Add(target.Flow.Destination))
                throw new ArgumentException("Provide distinct subscribers for one publisher and stream.", nameof(targets));
            if (!table.TryForward(target.Flow, target.Version, previousHop, out var next))
                plan.Unavailable.Add(target.Flow);
            else if (next is null) plan.DeliverLocally = true;
            else plan.Forward(next, target);
        }
        return plan.Build();
    }

    private sealed class Builder
    {
        private readonly Dictionary<string, List<PublicationTarget>> _branches = new(StringComparer.Ordinal);
        public readonly List<NetworkFlow> Unavailable = [];
        public bool DeliverLocally;

        public void Forward(string next, PublicationTarget target)
        {
            if (!_branches.TryGetValue(next, out var targets)) _branches[next] = targets = [];
            targets.Add(target);
        }

        public PublicationPlan Build() => new(
            [.. _branches.Select(b => new PublicationBranch(b.Key, [.. b.Value]))], DeliverLocally, [.. Unavailable]);
    }
}
