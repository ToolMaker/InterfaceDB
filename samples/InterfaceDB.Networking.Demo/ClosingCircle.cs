// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using InterfaceDB.Networking.P2P;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Groups;

namespace InterfaceDB.Development.Samples.Networking;

internal static class ClosingCircle
{
    private static string Id(int i) => $"p{i:000}";

    public static async Task RunAsync(INetworkTopology topology, IRouteController controller,
        IGroupCoordinator coordinator, ILocalGroupState state, IGroupCoordinator average)
    {
        var players = Enumerable.Range(0, 100).ToArray();
        foreach (var host in TraceProbe.Hosts) topology.Register(new(host), new ForwardingTable(host));
        foreach (var player in players)
        {
            var id = Id(player);
            topology.Register(new(id) { Region = TraceProbe.Hosts[player / 25] }, new ForwardingTable(id));
        }
        var flows = (from player in players
                     from host in TraceProbe.Hosts
                     select new NetworkFlow(Id(player), host, "placement")).ToArray();
        foreach (var flow in flows)
            topology.Track(new(flow) { AllowedRelays = [], Policy = RoutingPolicies.RealTime });
        await controller.RefreshAllAsync();

        var measurements = flows.Select(f => LinkObservation.FromRoute(controller.Inspect(f).Active!))
            .ToImmutableArray();
        var rtt = measurements.ToDictionary(m => (m.Source, m.Destination), m => m.Path.RoundTripTime.TotalMilliseconds);
        Console.WriteLine();
        Console.WriteLine("Closing circle | delays in ms | one accepted event per player");
        Console.WriteLine("Phase            Policy      Groups   Mean RTT   Worst RTT   P95 display   Late notices");
        foreach (var (tick, phase, count, spacing) in new[]
        {
            (1, "Open", 100, 100), (2, "All together", 100, 2), (3, "Last two in ZA", 2, 2)
        })
        {
            var members = players.Take(count).Select(i =>
                new InteractionMember(Id(i), (i / 25) * spacing + i % 5, (i % 25) / 5)).ToImmutableArray();
            var frame = new GroupFrame(tick, members, measurements);
            if (await coordinator.ReconcileAsync(frame) != GroupUpdate.Applied ||
                await average.ReconcileAsync(frame) != GroupUpdate.Applied)
                throw new InvalidOperationException($"Placement failed at {phase}.");
            var sessions = coordinator.Current.Sessions;
            var hosts = sessions.SelectMany(s => s.Members.Select(m => (m, Host: s.HostId))).ToDictionary();
            foreach (var session in sessions)
                foreach (var member in session.Members)
                {
                    // Write one snapshot per tick. A migration has to carry exactly the last tick forward.
                    if ((tick > 1 && (!state.TryRead(session.Id, member, out var data) || data[0] != tick - 1))
                        || !state.TryWrite(session.Id, member, tick, [(byte)tick]))
                        throw new InvalidOperationException("Member state did not transfer.");
                }

            // Pair each shooter with the next player in the same interaction group in both runs.
            // Symmetric one-way delays, 8 ms decision time and 16 ms display delay. A late notice
            // means the accepted event arrives after a scripted cover transition at 80 ms.
            void Report(string policy, int groups, Func<string, string> hostFor)
            {
                var pings = hosts.Keys.Select(m => rtt[(m, hostFor(m))]).ToArray();
                var display = new List<double>();
                foreach (var session in sessions)
                    for (var i = 0; i < session.Members.Length; i++)
                    {
                        var from = session.Members[i];
                        var to = session.Members[(i + 1) % session.Members.Length];
                        display.Add((rtt[(from, hostFor(from))] + rtt[(to, hostFor(to))]) / 2 + 8 + 16);
                    }
                display.Sort();
                var p95 = display[(int)Math.Ceiling(0.95 * display.Count) - 1];
                Console.WriteLine($"{phase,-16} {policy,-10} {groups,7} {pings.Average(),10:F1} {pings.Max(),11:F1}" +
                    $" {p95,13:F1} {display.Count(d => d > 80),10}/{display.Count}");
            }

            Report("Fixed EU", 1, _ => "EU");
            Report("Worst RTT", sessions.Length, member => hosts[member]);
            var byMean = average.Current.Sessions.SelectMany(s => s.Members.Select(m => (m, s.HostId))).ToDictionary();
            Report("Mean RTT", average.Current.Sessions.Length, member => byMean[member]);
            if (tick == 3 && (sessions.Length != 1 || sessions[0].HostId != "ZA"))
                throw new InvalidOperationException("Expected local placement for the final pair.");
        }
        foreach (var flow in flows) topology.Untrack(flow);
        foreach (var player in players) topology.RemoveNode(Id(player));
        foreach (var host in TraceProbe.Hosts) topology.RemoveNode(host);
        Console.WriteLine("The display model assumes symmetric links, 8 ms decisions, 16 ms display and cover at 80 ms.");
        Console.WriteLine("It excludes handover stalls, prediction, packet loss and gameplay adjudication.");
    }
}
