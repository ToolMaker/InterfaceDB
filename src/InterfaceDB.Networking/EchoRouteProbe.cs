// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Networking.Routing;

/// <summary>Round-trip a probe over the supplied versioned path. Traffic is synthetic.
/// Rates and costs come from the transport, which knows the link and the offered load.</summary>
public interface IProbeChannel
{
    ValueTask<ProbeReceipt?> EchoAsync(NetworkRoute route, Guid nonce, long requiredKbps,
        CancellationToken cancellationToken);
}

public sealed record ProbeReceipt(Guid Nonce, long CapacityKbps, double Cost = 0);

/// <summary>Use a monotonic local clock, avoiding assumptions about clocks on other nodes.</summary>
internal sealed class EchoRouteProbe(TimeProvider clock, IProbeChannel? channel = null) : IRouteProbe
{
    public async ValueTask<PathMeasurement?> MeasureAsync(NetworkRoute route, long requiredKbps,
        CancellationToken cancellationToken)
    {
        if (channel is null)
            throw new InvalidOperationException("Register an IProbeChannel or IRouteProbe to measure staged network paths.");
        const int count = 3;
        var elapsed = new List<TimeSpan>(count);
        long capacity = long.MaxValue;
        double cost = 0;
        for (var i = 0; i < count; ++i)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var nonce = Guid.NewGuid();
            var start = clock.GetTimestamp();
            var response = await channel.EchoAsync(route, nonce, requiredKbps, cancellationToken).ConfigureAwait(false);
            if (response is null || response.Nonce != nonce) continue;
            elapsed.Add(clock.GetElapsedTime(start));
            capacity = Math.Min(capacity, response.CapacityKbps);
            if (!double.IsFinite(response.Cost) || response.Cost < 0) return null;
            cost = Math.Max(cost, response.Cost);
        }

        if (elapsed.Count == 0) return null;
        elapsed.Sort();
        return new(elapsed[elapsed.Count / 2], elapsed[^1] - elapsed[0],
            (double)(count - elapsed.Count) / count, capacity, cost);
    }
}
