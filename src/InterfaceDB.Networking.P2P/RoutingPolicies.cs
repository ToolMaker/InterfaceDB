// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using InterfaceDB.Networking.Routing;

namespace InterfaceDB.Networking.P2P;

public static class RoutingPolicies
{
    public const string RealTime = "realtime";
    public const string Application = "application";
    public const string Batch = "batch";
}

internal sealed class RealTimePolicy : IRoutePolicy
{
    public string Name => RoutingPolicies.RealTime;
    public int DefaultPriority => 100;
    public double Score(RouteRequest request, PathMeasurement measurement) =>
        measurement.RoundTripTime.TotalMilliseconds + 2 * measurement.Jitter.TotalMilliseconds + 1000 * measurement.Loss;
}

internal sealed class ApplicationPolicy : IRoutePolicy
{
    public string Name => RoutingPolicies.Application;
    public int DefaultPriority => 50;
    public double Score(RouteRequest request, PathMeasurement measurement) =>
        measurement.RoundTripTime.TotalMilliseconds + measurement.Jitter.TotalMilliseconds +
        500 * measurement.Loss + measurement.Cost;
}

internal sealed class BatchPolicy : IRoutePolicy
{
    public string Name => RoutingPolicies.Batch;
    public double Score(RouteRequest request, PathMeasurement measurement) =>
        measurement.Cost + (double)request.RequiredKbps / measurement.CapacityKbps + measurement.Loss;
}

internal sealed class RegionAdmissionPolicy(RoutingOptions options) : INodeAdmissionPolicy
{
    public bool Allows(NetworkNode node, RouteRequest request, DateTimeOffset now) =>
        !request.RequireRegion || (node.Region is not null && node.RegionObservedAt is { } at &&
                                    at <= now && now - at <= options.MaximumRegionAge);
}

/// <summary>Use geography to order exploration. Never select a relay on geography alone.</summary>
internal sealed class RegionalPathDiscovery(TimeProvider clock, ILinkObservationSource? links = null) : IPathDiscovery
{
    public IEnumerable<ImmutableArray<string>> Discover(RouteRequest request, NetworkNode source,
        NetworkNode destination, IReadOnlyList<NetworkNode> relays)
    {
        var hint = links is null || relays.Count == 0 ? ImmutableArray<string>.Empty :
            MeasuredPath.Find(request, relays, links.Read(request), clock.GetUtcNow());
        if (!hint.IsEmpty) yield return hint;

        foreach (var relay in relays.OrderByDescending(n => n.Region != null &&
            (n.Region == source.Region || n.Region == destination.Region))
            .ThenByDescending(n => Math.Min(n.SpareUploadKbps, n.SpareDownloadKbps))
            .ThenBy(n => n.Id, StringComparer.Ordinal))
            if (hint.Length != 1 || hint[0] != relay.Id) yield return [relay.Id];
    }
}

internal static class PathRules
{
    public const int MaximumRelays = 16;

    internal static bool CanRelay(NetworkNode node, RouteRequest request) =>
        node.Id != request.Flow.Source && node.Id != request.Flow.Destination &&
        (node.Relay == RelayRole.Infrastructure || node.Relay == RelayRole.Peer && request.AllowPeers) &&
        (request.AllowedRelays is null || request.AllowedRelays.Contains(node.Id)) &&
        node.SpareUploadKbps >= request.RequiredKbps && node.SpareDownloadKbps >= request.RequiredKbps;
}
