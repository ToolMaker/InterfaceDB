// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Networking.Routing.Bandwidth;

/// <summary>Pressure observed on this direction of the relay's connection. QueueDelay is
/// excess queueing time, not the path's full RTT. LossFraction is between zero and one.</summary>
public readonly record struct RelayLoad(bool Backlogged = false, TimeSpan QueueDelay = default, double LossFraction = 0);

/// <summary>Unique payload bytes delivered during one window, excluding retransmissions.</summary>
public readonly record struct RelayDelivery(long Bytes, RelayLoad Load = default)
{
    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(Bytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(Load.QueueDelay, TimeSpan.Zero);
        if (Load.LossFraction is not (>= 0 and <= 1)) throw new ArgumentOutOfRangeException(nameof(Load.LossFraction));
    }
}

/// <summary>One interval of aggregate delivery at a relay, including its own traffic.
/// EndedAt is in the controller's clock domain. Duration is measured at the relay.</summary>
public sealed record RelayTrafficWindow(DateTimeOffset EndedAt, TimeSpan Duration,
    RelayDelivery Upload, RelayDelivery Download);

/// <summary>Per-relay limits. Keep headroom for bursts and reserve the node's local traffic
/// before assigning any forwarding work. Rates are in decimal kilobits per second.</summary>
public sealed record RelayBandwidthOptions
{
    public TimeSpan MinimumWindow { get; init; } = TimeSpan.FromMilliseconds(100);
    public TimeSpan MaximumAge { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan QueueDelayLimit { get; init; } = TimeSpan.FromMilliseconds(25);
    public double LossLimit { get; init; } = 0.05;
    public double HeadroomFraction { get; init; } = 0.20;
    public long LocalUploadKbps { get; init; }
    public long LocalDownloadKbps { get; init; }
    public int RecoveryWindows { get; init; } = 3;

    internal void Validate()
    {
        if (MinimumWindow <= TimeSpan.Zero || MinimumWindow >= MaximumAge)
            throw new ArgumentOutOfRangeException(nameof(MinimumWindow));
        if (MaximumAge > TimeSpan.FromDays(1)) throw new ArgumentOutOfRangeException(nameof(MaximumAge));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(QueueDelayLimit, TimeSpan.Zero);
        if (LossLimit is not (> 0 and <= 1)) throw new ArgumentOutOfRangeException(nameof(LossLimit));
        if (HeadroomFraction is not (>= 0 and < 1)) throw new ArgumentOutOfRangeException(nameof(HeadroomFraction));
        ArgumentOutOfRangeException.ThrowIfNegative(LocalUploadKbps);
        ArgumentOutOfRangeException.ThrowIfNegative(LocalDownloadKbps);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(RecoveryWindows);
    }
}

/// <summary>Issued on registration. A report from an old connection cannot change a replacement's budget.</summary>
public sealed record RelaySession(string NodeId, Guid Id, TimeSpan MinimumWindow, TimeSpan MaximumAge);

public sealed record DirectionBandwidth(long DeliveredKbps, long ForwardingKbps,
    DateTimeOffset? ValidUntil, int RecoveryWindows, bool Congested);

/// <summary>ForwardingKbps is the total permitted for forwarding, including existing reservations.</summary>
public sealed record RelayBandwidthStatus(DateTimeOffset? LastReport, DirectionBandwidth Upload,
    DirectionBandwidth Download, long ReservedUploadKbps, long ReservedDownloadKbps);

/// <summary>Accept only samples for the current authenticated connection.</summary>
public interface IRelayTrafficSink
{
    /// <summary>Apply a fresh report immediately. Returns false for retired sessions,
    /// stale or out-of-order reports, or intervals outside the configured range.</summary>
    bool Report(RelaySession session, RelayTrafficWindow window);

    /// <summary>Returns null for an unknown or superseded session.</summary>
    RelayBandwidthStatus? Inspect(RelaySession session);
}
