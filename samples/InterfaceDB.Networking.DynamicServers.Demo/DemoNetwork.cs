// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using System.Diagnostics;
using InterfaceDB.Networking.DynamicServers;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Bandwidth;

namespace InterfaceDB.Development.Samples.Networking.DynamicServers;

// The region delays and link loads are synthetic. Workloads run in separate processes.
internal sealed class SiteTelemetry(string id, TraceClock clock, Func<int> tick) : IServerTelemetry
{
    public ValueTask<ServerSample?> ObserveAsync(ImmutableArray<string> players, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
        var limited = id == "middle" && tick() is 5 or 6;
        var queued = id == "south" && tick() == 8;
        var traffic = new RelayTrafficWindow(now, TimeSpan.FromMilliseconds(250),
            new(limited ? 3125 : 31250, new(Backlogged: limited,
                QueueDelay: TimeSpan.FromMilliseconds(queued ? 35 : 0))),
            new(31250));
        var links = players.Select(player =>
        {
            var south = player.StartsWith("za", StringComparison.Ordinal);
            var ms = id switch { "south" => south ? 12 : 185, "north" => south ? 230 : 16, _ => south ? 118 : 110 };
            return new LinkObservation(player, id, new(TimeSpan.FromMilliseconds(ms), TimeSpan.Zero,
                0, 2000), now.AddSeconds(2));
        }).ToImmutableArray();
        return ValueTask.FromResult<ServerSample?>(new(traffic, links));
    }
}

internal sealed class DemoNetwork(IWorkers workers, TraceClock clock) : IRouteProbe
{
    private readonly Dictionary<string, ForwardingTable> _clients = new();
    public ServerPlayer Player(string id, int x)
    {
        if (!_clients.TryGetValue(id, out var client)) _clients[id] = client = new(id, clock: clock);
        return new(new(id, x, 0), client);
    }

    public async ValueTask<PathMeasurement?> MeasureAsync(NetworkRoute route, long requiredKbps, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        if (route.Nodes.Length != 3 || !_clients[route.Flow.Source].TryForward(route.Flow,
            route.Version, null, out var hop) || hop != route.NextHop) return null;
        var reply = await workers.ForwardAsync(hop, route.Flow.Source, [new(route.Flow, route.Version)], null, ct);
        Verify(hop, reply.Plan!);
        return new(Stopwatch.GetElapsedTime(start), TimeSpan.Zero, 0, 2000);
    }

    public async Task<Update> DeliverAsync(string source, PublicationBranch branch, Update data, CancellationToken ct)
    {
        var reply = await workers.ForwardAsync(branch.NextHop, source, [.. branch.Targets], data, ct);
        Verify(branch.NextHop, reply.Plan!);
        if (reply.Event != data) throw new IOException("Incorrect forwarded event.");
        return reply.Event;
    }

    private void Verify(string via, PublicationPlan plan)
    {
        if (plan.DeliverLocally || !plan.Unavailable.IsEmpty || plan.Branches.Length != 1)
            throw new IOException("Unexpected peer or forwarding decision.");
        var next = plan.Branches[0];
        var endpoint = _clients[next.NextHop].PlanForwarding(via, next.Targets);
        if (!endpoint.DeliverLocally || !endpoint.Unavailable.IsEmpty || !endpoint.Branches.IsEmpty)
            throw new IOException("The intended recipient did not accept the routed event.");
    }
}
