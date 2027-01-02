// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Groups;

namespace InterfaceDB.Networking.DynamicServers;

internal interface IServerDirectory
{
    PublishedNetwork Current { get; }
    void Publish(PublishedNetwork network);
    void Withdraw(Func<PreparedRoute, bool> where);
}

/// <summary>Readers see one committed generation. While a handover is committing, a change
/// in the state authority's tick closes the old directory before it can issue more routes.</summary>
internal sealed class ServerDirectory(TimeProvider clock, IGroupHandover handover) :
    IServerDirectory, INetworkManager, IPublicationPlanner
{
    private readonly Lock _gate = new();
    private PublishedNetwork _current = PublishedNetwork.Empty;
    public PublishedNetwork Current => Volatile.Read(ref _current);

    public void Publish(PublishedNetwork network)
    {
        lock (_gate) Volatile.Write(ref _current, network);
    }

    public void Withdraw(Func<PreparedRoute, bool> where)
    {
        lock (_gate)
        {
            if (!_current.Routes.Values.Any(where)) return;
            var remaining = _current.Routes.Where(p => !where(p.Value)).ToDictionary();
            Volatile.Write(ref _current, _current with { Routes = remaining });
        }
    }

    public NetworkRoute? GetRoute(NetworkFlow flow)
    {
        ArgumentNullException.ThrowIfNull(flow);
        var published = Current;
        return published.Routes.TryGetValue(flow, out var active) && active.ValidUntil > clock.GetUtcNow() &&
            handover.Current.Tick == published.Allocation.Groups.Tick ? active.Route : null;
    }

    public PublicationPlan PlanSingleUpload(string source, string stream, IEnumerable<string> subscribers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(stream);
        ArgumentNullException.ThrowIfNull(subscribers);
        var targets = subscribers.Distinct(StringComparer.Ordinal).Select(id => new NetworkFlow(source, id, stream)).ToArray();
        PublicationPlan Defer() => new([], false, [.. targets]);
        if (targets.Length == 0) return Defer();
        var published = Current;
        var now = clock.GetUtcNow();
        PreparedRoute? first = null;
        var headers = new List<PublicationTarget>(targets.Length);
        foreach (var flow in targets)
        {
            if (!published.Routes.TryGetValue(flow, out var active) || active.ValidUntil <= now) return Defer();
            first ??= active;
            if (!active.Stream.SharedPublication || active.Stream.RequiredKbps != first.Stream.RequiredKbps)
                throw new ArgumentException("Use shared subscriptions with one common rate.", nameof(subscribers));
            if (active.Lease != first.Lease || active.Route.NextHop != first.Route.NextHop) return Defer();
            headers.Add(new(flow, active.Route.Version));
        }
        if (handover.Current.Tick != published.Allocation.Groups.Tick) return Defer();
        return new([new(first!.Route.NextHop, [.. headers])], false, []);
    }
}
