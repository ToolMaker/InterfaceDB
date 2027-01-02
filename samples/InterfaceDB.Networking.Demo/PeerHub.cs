// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.P2P;
using InterfaceDB.Networking.Routing;

namespace InterfaceDB.Development.Samples.Networking;

internal static class PeerHub
{
    public static async Task RunAsync(INetworkTopology topology, IRouteController controller, INetworkManager manager)
    {
        var tables = new Dictionary<string, ForwardingTable>();
        void Register(string id, RelayRole role = RelayRole.None, long up = 0, long down = 0)
        {
            if (!tables.TryGetValue(id, out var table)) tables.Add(id, table = new(id));
            topology.Register(new(id) { Relay = role, SpareUploadKbps = up, SpareDownloadKbps = down }, table);
        }

        Register("source");
        Register("edge", RelayRole.Infrastructure, 1000, 1000);
        var live = Enumerable.Range(0, 4).Select(i => new NetworkFlow("source", $"target-{i}", "play")).ToArray();
        foreach (var flow in live)
        {
            Register(flow.Destination);
            topology.Track(new(flow)
            {
                Policy = RoutingPolicies.RealTime,
                AllowPeers = true,
                RequiredKbps = 100,
                TargetRtt = TimeSpan.FromMilliseconds(40)
            });
        }

        Console.WriteLine();
        Console.WriteLine("Peer forwarding | four 100 kbps subscriptions, each with a 40 ms RTT target");
        Console.WriteLine("Phase                      Via peer  Via edge  Over target  Peer kbps  Batch path");
        var batch = new NetworkFlow("source", live[0].Destination, "batch");
        var sequence = new Dictionary<NetworkFlow, int>();
        void Deliver(NetworkRoute route, int number)
        {
            string? prior = null;
            string? next = route.Flow.Source;
            foreach (var node in route.Nodes)
            {
                if (node != next || !tables[node].TryForward(route.Flow, route.Version, prior, out next))
                    throw new InvalidOperationException("Unstaged or misdirected route.");
                prior = node;
            }
            if (next != null || !route.IsDirect && route.Flow.Stream == "batch" ||
                sequence.GetValueOrDefault(route.Flow) + 1 != number)
                throw new InvalidOperationException("Unexpected delivery or duplicate.");
            sequence[route.Flow] = number;
        }

        var step = 0;
        async Task Report(string phase, long up, long down, int expected)
        {
            if (up < 0) topology.RemoveNode("peer");
            else Register("peer", RelayRole.Peer, up, down);
            await controller.RefreshAllAsync();
            var routes = live.Select(f => manager.GetRoute(f)!).ToArray();
            var viaPeer = routes.Count(r => r.NextHop == "peer");
            var viaEdge = routes.Count(r => r.NextHop == "edge");
            var missed = live.Count(f => controller.Inspect(f).MeetsTarget == false);
            if (viaPeer != expected || viaPeer + viaEdge != live.Length || missed != viaEdge)
                throw new InvalidOperationException($"Unexpected allocation in {phase}.");
            ++step;
            foreach (var route in routes) Deliver(route, step);
            var background = manager.GetRoute(batch);
            if (background != null) Deliver(background, step - 1);
            var path = background == null ? "absent" : background.IsDirect ? "direct" : background.NextHop;
            Console.WriteLine($"{phase,-25} {viaPeer,9} {viaEdge,9} {missed,12} {viaPeer * 100,10}  {path}");
        }

        await Report("Spare capacity", 1000, 1000, 4);
        topology.Track(new(batch) { Policy = RoutingPolicies.Batch, RequiredKbps = 32, AllowPeers = true });
        await Report("Distant batch added", 1000, 1000, 4);
        await Report("Video, spare capacity", 1000, 550, 4);
        await Report("Downlink congested", 1000, 120, 1);
        await Report("Recovery sample 1", 1000, 1000, 1);
        await Report("Recovery sample 2", 1000, 1000, 4);
        await Report("Uplink congested", 240, 1000, 2);
        await Report("Peer left", -1, 0, 0);
        Console.WriteLine($"Checked {sequence.Values.Sum()} in-process deliveries against the staged forwarding tables.");
    }
}
