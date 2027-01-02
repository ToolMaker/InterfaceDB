// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Bandwidth;

namespace InterfaceDB.Networking.P2P;

/// <summary>Short synchronous operations. The controller never holds table locks across I/O.</summary>
internal interface IRouteStore
{
    RoutingStatus Inspect(NetworkFlow flow);
    bool ReportFailure(NetworkFlow flow, long version);
    NetworkFlow[] Flows(bool? background);
    RefreshPlan? Begin(NetworkFlow flow);
    void Commit(RefreshPlan plan, IReadOnlyList<RouteValidation> readings);
    void End(RefreshPlan plan);
}

internal sealed record RegisteredNode(NetworkNode Node, IRouteParticipant Participant, RelayMeter? Meter = null)
{
    // A change in the amount of available bandwidth need not invalidate a pending test.
    // Changing the registration or losing connectivity does.
    public object Registration { get; } = new();
    public long LastInterruption { get; init; }
    public bool Fresh(DateTimeOffset now) => Meter is null || Meter.Fresh(now);
}

/// <summary>Mutated only under the route table lock. A worker retains the original entry and
/// generation across I/O so a late result cannot reinstate a withdrawn route or membership.</summary>
internal sealed class FlowState(RouteRequest request, IRoutePolicy policy)
{
    public RouteRequest Request { get; } = request;
    public IRoutePolicy Policy { get; } = policy;
    public int Priority { get; } = request.Priority ?? policy.DefaultPriority;
    public RouteValidation? Active { get; set; }
    public RouteValidation? Fallback { get; set; }
    public NetworkRoute? Challenger { get; set; }
    public int Wins { get; set; }
    public long Generation { get; set; }
    public long ValidatedThrough { get; set; }
    public long Cursor { get; set; }
    public bool Refreshing { get; set; }

    public void ResetChallenge()
    {
        Challenger = null;
        Wins = 0;
    }
}

internal sealed record RefreshPlan(FlowState Owner, long Generation, long Cursor,
    IReadOnlyDictionary<string, RegisteredNode> Nodes,
    NetworkRoute? Active, NetworkRoute? Fallback, NetworkRoute? Challenger);
