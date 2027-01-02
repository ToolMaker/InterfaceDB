// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Networking.P2P;

public sealed record RoutingOptions
{
    public TimeSpan RefreshInterval { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan ValidationLifetime { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan DrainTime { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan MaximumRegionAge { get; init; } = TimeSpan.FromHours(1);
    public int MaximumParallelFlows { get; init; } = 8;
    public int MaximumPathsPerRefresh { get; init; } = 6;
    public int RequiredImprovements { get; init; } = 2;
    public double MinimumImprovementFraction { get; init; } = 0.10;

    internal void Validate()
    {
        foreach (var duration in new[] { RefreshInterval, ProbeTimeout, ValidationLifetime, DrainTime, MaximumRegionAge })
            if (duration <= TimeSpan.Zero || duration > TimeSpan.FromDays(30))
                throw new ArgumentOutOfRangeException(nameof(duration), "Routing durations must be positive and at most 30 days.");
        if (MaximumPathsPerRefresh is < 4 or > 64) throw new ArgumentOutOfRangeException(nameof(MaximumPathsPerRefresh));
        if (MaximumParallelFlows is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(MaximumParallelFlows));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(RequiredImprovements);
        if (MinimumImprovementFraction is not (>= 0 and < 1))
            throw new ArgumentOutOfRangeException(nameof(MinimumImprovementFraction));
        if (ValidationLifetime <= RefreshInterval + ProbeTimeout)
            throw new ArgumentException("Allow time to refresh a route before validation expires.");
    }
}
