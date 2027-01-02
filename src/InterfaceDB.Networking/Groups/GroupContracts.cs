// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;

namespace InterfaceDB.Networking.Routing.Groups;

/// <summary>Coordinates in the application's world. Velocity is in world units per second.
/// These are distinct from a node's physical routing region.</summary>
public sealed record InteractionMember(string Id, double X, double Y, double VelocityX = 0, double VelocityY = 0);

/// <summary>A complete match at one handover boundary. Missing members have left. Supply only
/// member-to-host observations for approved simulation hosts. Volunteering to relay grants no ownership.</summary>
public sealed record GroupFrame(long Tick, ImmutableArray<InteractionMember> Members,
    ImmutableArray<LinkObservation> Observations);

public enum PlacementObjective { LowestWorstRtt, LowestMeanRtt }

public sealed record GroupingOptions
{
    public PlacementObjective Objective { get; init; } = PlacementObjective.LowestWorstRtt;
    public double InteractionRadius { get; init; } = 100;
    public TimeSpan PredictionHorizon { get; init; } = TimeSpan.FromSeconds(1);
    public long RequiredKbpsPerMember { get; init; } = 1;
    public TimeSpan MinimumHostImprovement { get; init; } = TimeSpan.FromMilliseconds(5);
    public long MinimumResidenceTicks { get; init; } = 2;

    internal void Validate()
    {
        if (!Enum.IsDefined(Objective)) throw new ArgumentOutOfRangeException(nameof(Objective));
        if (!double.IsFinite(InteractionRadius) || InteractionRadius <= 0)
            throw new ArgumentOutOfRangeException(nameof(InteractionRadius));
        ArgumentOutOfRangeException.ThrowIfLessThan(PredictionHorizon, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(RequiredKbpsPerMember);
        ArgumentOutOfRangeException.ThrowIfLessThan(MinimumHostImprovement, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegative(MinimumResidenceTicks);
    }
}

public sealed record HostDelay(TimeSpan WorstRtt, TimeSpan MeanRtt, TimeSpan Spread);

/// <summary>A session ID changes on a split, merge, membership change or migration.
/// Reject commands for retired IDs even if their host is still connected.</summary>
public sealed record GroupSession(Guid Id, long StartedAtTick, string HostId, ImmutableArray<string> Members,
    HostDelay Delay, DateTimeOffset ValidUntil)
{
    /// <summary>The exact forwarding instance for a dynamically hosted group, when applicable.</summary>
    public Guid? ServerLeaseId { get; init; }
}

public sealed record GroupPlan(long Tick, ImmutableArray<GroupSession> Sessions)
{
    public static GroupPlan Empty { get; } = new(-1, []);
}

public enum GroupUpdate { Applied, Unmeasured, Superseded, Rejected }

/// <summary>Replace the proximity rule with application-specific interest or visibility.</summary>
public interface IInteractionGrouper
{
    IEnumerable<ImmutableArray<string>> Partition(ImmutableArray<InteractionMember> members);
}

public sealed record HostCandidate(string HostId, HostDelay Delay, TimeSpan WorstJitter,
    double WorstLoss, DateTimeOffset ValidUntil)
{
    /// <summary>Smaller of the remaining upload and download budgets after placement.</summary>
    public long RemainingKbps { get; init; }

    public static HostCandidate? Measure(string host, ImmutableArray<string> members,
        Func<string, LinkObservation?> lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        if (members.IsDefaultOrEmpty) return null;
        var until = DateTimeOffset.MaxValue;
        var worst = TimeSpan.Zero;
        var best = TimeSpan.MaxValue;
        var jitter = TimeSpan.Zero;
        double loss = 0;
        Int128 total = 0;
        foreach (var member in members)
        {
            if (lookup(member) is not { } sample || sample.Source != member || sample.Destination != host)
                return null;
            var delay = sample.Path.RoundTripTime;
            if (sample.ValidUntil < until) until = sample.ValidUntil;
            if (delay > worst) worst = delay;
            if (delay < best) best = delay;
            if (sample.Path.Jitter > jitter) jitter = sample.Path.Jitter;
            loss = Math.Max(loss, sample.Path.Loss);
            total += delay.Ticks;
        }
        return new(host, new(worst, TimeSpan.FromTicks((long)(total / members.Length)), worst - best), jitter, loss, until);
    }
}

/// <summary>Choose one approved common host for the group. Candidates include fresh measurements
/// for every member. The previous session is supplied only when membership is unchanged.</summary>
public interface IHostSelectionPolicy
{
    string Select(ImmutableArray<string> members, IReadOnlyList<HostCandidate> candidates,
        GroupSession? previous, long tick);
}

public interface IGroupPlanner
{
    /// <summary>Return a complete proposal or null when no fresh common host exists.</summary>
    GroupPlan? Plan(GroupFrame frame, GroupPlan current);
}

public interface IGroupCoordinator
{
    GroupPlan Current { get; }
    ValueTask<GroupUpdate> ReconcileAsync(GroupFrame frame, CancellationToken cancellationToken = default);
}

/// <summary>One authority per match. Stage new hosts, copy state and obtain readiness before
/// atomically replacing the expected plan at the proposed tick. A rejection, cancellation or
/// exception must leave the prior plan serving. Retire old sessions only after successful transfer.</summary>
public interface IGroupHandover
{
    GroupPlan Current { get; }
    ValueTask<bool> TryCommitAsync(GroupPlan expected, GroupPlan proposed, CancellationToken cancellationToken);
}

/// <summary>Opaque per-member snapshots for the built-in local session host.</summary>
public interface ILocalGroupState
{
    bool TryWrite(Guid session, string memberId, long tick, ReadOnlySpan<byte> state);
    bool TryRead(Guid session, string memberId, out ImmutableArray<byte> state);
}
