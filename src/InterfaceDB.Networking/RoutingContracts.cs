// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Networking.Routing;

/// <summary>End-to-end readings. Capacity is sustainable throughput including this stream.
/// Loss is a fraction in [0,1]. Cost uses the administrator's common cost unit.</summary>
public sealed record PathMeasurement(TimeSpan RoundTripTime, TimeSpan Jitter, double Loss,
    long CapacityKbps, double Cost = 0)
{
    public bool Usable(long demand) =>
        RoundTripTime >= TimeSpan.Zero && Jitter >= TimeSpan.Zero && Loss is >= 0 and < 1 &&
        CapacityKbps >= demand && double.IsFinite(Cost) && Cost >= 0;
}

public sealed record RouteValidation(NetworkRoute Route, PathMeasurement Measurement,
    DateTimeOffset ValidUntil, double Score);

public sealed record RouteStage(NetworkRoute Route, Guid Ticket, DateTimeOffset RetainUntil);
public sealed record RouteAcknowledgement(string NodeId, long Version, Guid Ticket);

/// <summary>Install inactive next hops at a sender, relay or destination. The acknowledgement is
/// specific to this attempt. Hosts can implement this over their existing authenticated control link.</summary>
public interface IRouteParticipant
{
    ValueTask<RouteAcknowledgement> StageAsync(RouteStage stage, CancellationToken cancellationToken);
}

/// <summary>Measure the entire staged path. Return null on failed delivery. Implementations must
/// keep probe traffic out of gameplay handlers and honour cancellation.</summary>
public interface IRouteProbe
{
    ValueTask<PathMeasurement?> MeasureAsync(NetworkRoute route, long requiredKbps,
        CancellationToken cancellationToken);
}

/// <summary>A directed measurement shared across planning decisions. Link costs only suggest
/// candidate paths. They never replace an end-to-end probe of a staged route.</summary>
public sealed record LinkObservation(string Source, string Destination, PathMeasurement Path, DateTimeOffset ValidUntil)
{
    public static LinkObservation FromRoute(RouteValidation validation) =>
        new(validation.Route.Flow.Source, validation.Route.Flow.Destination, validation.Measurement,
            validation.ValidUntil);
}

/// <summary>For a source that can afford only one upload of a shared stream. Every subscription
/// must opt in to SharedPublication and RequireRelay with the same rate. A plan contains
/// one branch for the whole audience, or no branches and all targets marked unavailable.</summary>
public interface IPublicationPlanner
{
    PublicationPlan PlanSingleUpload(string source, string stream, IEnumerable<string> subscribers);
}
