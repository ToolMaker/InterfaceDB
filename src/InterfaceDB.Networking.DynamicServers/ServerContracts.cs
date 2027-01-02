// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Bandwidth;
using InterfaceDB.Networking.Routing.Groups;

namespace InterfaceDB.Networking.DynamicServers;

/// <summary>A client is always an endpoint. Only the host's configured shells can forward.</summary>
public sealed record ServerPlayer(InteractionMember Member, IRouteParticipant Participant);

/// <summary>One authorised subscription. Shared publications promise a single identical
/// upload for all subscribers of the same source, stream and rate.</summary>
public sealed record ServerStream(NetworkFlow Flow, long RequiredKbps, bool SharedPublication = false);

/// <summary>A complete snapshot at a handover boundary. Omitted players and streams have left.</summary>
public sealed record ServerFrame(long Tick, ImmutableArray<ServerPlayer> Players, ImmutableArray<ServerStream> Streams);

public interface IServerFrameSource
{
    ValueTask<ServerFrame> ReadAsync(CancellationToken cancellationToken);
}

public sealed record ServerSite(string Id, long UploadCeilingKbps, long DownloadCeilingKbps)
{
    public RelayBandwidthOptions Bandwidth { get; init; } = new();
}

/// <summary>One site-wide traffic window and the measured player-to-site links.
/// Translate timestamps to the manager clock before reporting. A missing link is unavailable.</summary>
public sealed record ServerSample(RelayTrafficWindow Traffic, ImmutableArray<LinkObservation> Links)
{
    /// <summary>An agent can report that a particular worker crashed. A delayed report
    /// for an older lease cannot terminate a replacement.</summary>
    public Guid? LostLeaseId { get; init; }
}

public interface IServerTelemetry
{
    ValueTask<ServerSample?> ObserveAsync(ImmutableArray<string> players, CancellationToken cancellationToken);
}

/// <summary>The active forwarding instance is distinct from the always reachable shell.</summary>
public sealed record ServerActivation(Guid LeaseId, IRouteParticipant Participant);

/// <summary>One agent installed at an approved site. The manager supplies a unique lease
/// for each activation. Release must be idempotent, fence late starts for that lease, and
/// never affect a newer lease. Remote implementations own authentication and lease expiry.</summary>
public interface IServerShell : IServerTelemetry
{
    ServerSite Site { get; }
    ValueTask<ServerActivation?> ActivateAsync(Guid leaseId, CancellationToken cancellationToken);
    ValueTask ReleaseAsync(Guid leaseId, CancellationToken cancellationToken);
}

/// <summary>A local, replaceable forwarding workload started by the built-in shell.</summary>
public interface IServerInstance : IRouteParticipant, IAsyncDisposable { }

public interface IServerInstanceFactory
{
    ValueTask<IServerInstance> CreateAsync(ServerSite site, Guid leaseId, CancellationToken cancellationToken);
}

public enum ServerPhase { Dormant, Serving, Draining, ReleasePending, Suspended }

public sealed record ServerStatus(string SiteId, ServerPhase Phase, Guid? LeaseId, int Players,
    RelayBandwidthStatus Bandwidth, DateTimeOffset? RetireAt);

/// <summary>One main manager per match scope. Use either the supervised loop or explicit
/// snapshots. Inspect Current for assignment history and INetworkManager for live eligibility.</summary>
public interface IDynamicServerManager
{
    GroupPlan Current { get; }
    ImmutableArray<ServerStatus> Inspect();
    ValueTask<GroupUpdate> ReconcileAsync(ServerFrame frame, CancellationToken cancellationToken = default);
    Task RunAsync(IServerFrameSource frames, CancellationToken cancellationToken);
}

public sealed record DynamicServerOptions
{
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan DrainTime { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan RouteValidationLifetime { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan? MaximumRouteRtt { get; init; }
    public int MaximumParallelProbes { get; init; } = 16;
    public int MaximumPlacementAttempts { get; init; } = 4096;

    internal void Validate()
    {
        if (PollInterval < TimeSpan.FromMilliseconds(1) || PollInterval > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(PollInterval));
        if (OperationTimeout <= TimeSpan.Zero || OperationTimeout > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(OperationTimeout));
        if (DrainTime < TimeSpan.Zero || DrainTime > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(DrainTime));
        if (RouteValidationLifetime <= PollInterval || RouteValidationLifetime > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(RouteValidationLifetime));
        if (MaximumRouteRtt <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(MaximumRouteRtt));
        if (MaximumParallelProbes is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(MaximumParallelProbes));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumPlacementAttempts);
    }
}
