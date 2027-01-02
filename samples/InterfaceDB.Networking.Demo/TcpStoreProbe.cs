// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Development.Samples.Networking;

/// <summary>Example for a single local sender. Supply the same trust, endpoint, and manifest
/// configuration used by that sender. Map each concurrent candidate to a dedicated health
/// alias with a Ping-only backend. Probes must never contend for a data session lease.</summary>
public sealed class TcpStoreProbe(Func<NetworkRoute, TcpStoreClientOptions?> probeConnection,
    Func<NetworkRoute, long> availableKbps) : IRouteProbe
{
    public async ValueTask<PathMeasurement?> MeasureAsync(NetworkRoute route, long requiredKbps,
        CancellationToken cancellationToken)
    {
        var options = probeConnection(route);
        if (options?.Routing is not { } binding || !binding.Supports(route)) return null;
        var rate = availableKbps(route);
        if (rate < requiredKbps) return null;

        // Never mark the proposed path live merely to measure it.
        var connection = options with { Routing = binding with { Manager = new Candidate(route) } };
        try
        {
            await using var store = await TcpEncodedEnvelopeStore.ConnectAsync(connection, cancellationToken);
            var times = new TimeSpan[3];
            for (var i = 0; i < times.Length; i++)
            {
                var start = Stopwatch.GetTimestamp();
                await store.ExecuteAsync(new() { Command = EncodedStoreCommand.Ping }, cancellationToken);
                times[i] = Stopwatch.GetElapsedTime(start);
            }
            Array.Sort(times);
            return new(times[1], times[2] - times[0], 0, rate);
        }
        catch (RemoteStoreException error) when (error.Code is not (RemoteErrorCode.Busy or RemoteErrorCode.DeadlineExceeded))
        {
            // Surface contract and access failures. They are not reachability samples.
            throw new InvalidOperationException("The store rejected the probe session.", error);
        }
    }

    private sealed class Candidate(NetworkRoute path) : INetworkManager
    {
        public NetworkRoute? GetRoute(NetworkFlow flow) => flow == path.Flow ? path : null;
    }
}
