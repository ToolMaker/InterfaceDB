// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Bandwidth;

namespace InterfaceDB.Networking.P2P;

/// <summary>All IDs identify nodes registered by the host. Peers must volunteer explicitly.</summary>
public enum RelayRole { None, Infrastructure, Peer }

/// <summary>Capacity available for forwarding after reserving local traffic, in kilobits per second.
/// Supplying a region is optional unless the application requires a fresh region.</summary>
public sealed record NetworkNode(string Id)
{
    public string? Region { get; init; }
    public DateTimeOffset? RegionObservedAt { get; init; }
    public RelayRole Relay { get; init; }
    public long SpareUploadKbps { get; init; }
    public long SpareDownloadKbps { get; init; }

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Id);
        if (!Enum.IsDefined(Relay)) throw new ArgumentOutOfRangeException(nameof(Relay));
        ArgumentOutOfRangeException.ThrowIfNegative(SpareUploadKbps);
        ArgumentOutOfRangeException.ThrowIfNegative(SpareDownloadKbps);
        if (Region is not null) ArgumentException.ThrowIfNullOrWhiteSpace(Region);
    }
}

/// <summary>One independently scheduled subscription. Empty AllowedRelays permits direct traffic only.
/// A null list permits discovery among the registered infrastructure and eligible peers.</summary>
public sealed record RouteRequest(NetworkFlow Flow)
{
    public string Policy { get; init; } = RoutingPolicies.Application;
    public long RequiredKbps { get; init; } = 1;
    public bool AllowPeers { get; init; }
    /// <summary>Require a forwarding hub. A missing hub leaves the flow unavailable.
    /// This avoids falling back to a separate direct upload for every subscriber.</summary>
    public bool RequireRelay { get; init; }
    /// <summary>Promise one common upload to each first hub for the same source, stream and
    /// rate. Enable only for identical payloads delivered with publication fan-out.</summary>
    public bool SharedPublication { get; init; }
    /// <summary>Keep at least one independent, tested path when relying on a volunteer relay.</summary>
    public bool RequirePeerFallback { get; init; } = true;
    public bool RequireRegion { get; init; }
    public TimeSpan? TargetRtt { get; init; }
    public ImmutableHashSet<string>? AllowedRelays { get; init; }
    public int? Priority { get; init; }

    internal bool EquivalentTo(RouteRequest other)
    {
        if (this == other) return true;
        // ImmutableHashSet equality is reference-based. Rebuilding a subscription from
        // the same list must not tear down a live route or its reservations.
        return AllowedRelays is { } a && other.AllowedRelays is { } b &&
            (this with { AllowedRelays = b }) == other && a.SetEquals(b);
    }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Flow);
        ArgumentException.ThrowIfNullOrWhiteSpace(Policy);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(RequiredKbps);
        if (TargetRtt <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(TargetRtt));
        if (RequireRelay && AllowedRelays is { Count: 0 })
            throw new ArgumentException("A relay-only subscription cannot forbid all relays.", nameof(AllowedRelays));
        if (AllowedRelays is not null)
            foreach (var id in AllowedRelays) ArgumentException.ThrowIfNullOrWhiteSpace(id);
    }
}

public enum RouteAvailability { Untracked, MissingParticipant, AdmissionRequired, Unvalidated, Active }

/// <summary>GetRoute remains the delivery decision. PendingNodes identifies missing or
/// inadmissible endpoints without disclosing location or identity-provider claims.</summary>
public sealed record RoutingStatus(RouteValidation? Active, RouteValidation? Fallback,
    int ConsecutiveImprovements, bool? MeetsTarget, RouteAvailability Availability,
    ImmutableArray<string> PendingNodes);

/// <summary>One topology per DI container. Supply only authorised nodes and streams.</summary>
public interface INetworkTopology
{
    void Register(NetworkNode node, IRouteParticipant participant);
    bool RemoveNode(string nodeId);
    void Track(RouteRequest request);
    bool Untrack(NetworkFlow flow);
}

/// <summary>Refresh explicitly, or await RunAsync for a cancellable monitoring loop.</summary>
public interface IRouteController
{
    ValueTask RefreshAsync(NetworkFlow flow, CancellationToken cancellationToken = default);
    Task RefreshAllAsync(CancellationToken cancellationToken = default);
    Task RunAsync(CancellationToken cancellationToken);
    RoutingStatus Inspect(NetworkFlow flow);
    bool ReportFailure(NetworkFlow flow, long version);
}

public interface IRoutePolicy
{
    string Name { get; }
    int DefaultPriority => 0;
    /// <summary>Lower scores win. Return positive infinity to reject an otherwise usable route.</summary>
    double Score(RouteRequest request, PathMeasurement measurement);
}

/// <summary>Decides if a node can participate in this particular workload.</summary>
public interface INodeAdmissionPolicy
{
    /// <summary>Perform a fast, side-effect-free check on trusted local metadata. Never call
    /// the identity provider or perform network I/O from this method.</summary>
    bool Allows(NetworkNode node, RouteRequest request, DateTimeOffset now);
}

/// <summary>Optional host-provided snapshot of measured, approved links for one request.
/// Read from a local cache. Do not perform network operations in this method.</summary>
public interface ILinkObservationSource
{
    IEnumerable<LinkObservation> Read(RouteRequest request);
}

public interface IPathDiscovery
{
    /// <summary>Return candidate relay IDs in preference order. The controller enforces
    /// eligibility, bounded probing, loop checks and end-to-end validation.</summary>
    IEnumerable<ImmutableArray<string>> Discover(RouteRequest request, NetworkNode source,
        NetworkNode destination, IReadOnlyList<NetworkNode> relays);
}

public interface IRelayBandwidthMonitor : IRelayTrafficSink
{
    /// <summary>Use the node's spare rates as absolute ceilings. Forwarding starts at zero.
    /// A new registration supersedes all previous reports for the same ID.</summary>
    RelaySession RegisterMeasured(NetworkNode node, IRouteParticipant participant, RelayBandwidthOptions? options = null);
}
