// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.P2P;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Bandwidth;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Routing;

[TestClass]
public sealed class HubLoadTests
{
    private const int Players = 100;
    private const int Hubs = 4;
    private const int Audience = 4;
    private const int Windows = 100;

    private static string Id(int i) => $"p{i % Players}";

    private sealed class RegionalProbe : IRouteProbe
    {
        public ValueTask<PathMeasurement?> MeasureAsync(NetworkRoute route, long requiredKbps, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            // Each publisher has a different nearest peer. Every group has a tested backup.
            var ms = route.NextHop == "edge" ? 70 : 12 + 4 *
                ((int.Parse(route.NextHop.AsSpan(1)) + int.Parse(route.Flow.Source.AsSpan(1))) % Hubs);
            return ValueTask.FromResult<PathMeasurement?>(RoutingLab.Reading(ms, 50_000));
        }
    }

    [TestMethod]
    [DataRow(250, false)]
    [DataRow(250, true)]
    [DataRow(25, true)]
    public async Task SingleUploadsMatchReservationsAcrossOneHundredPlayers(int intervalMs, bool fluctuate)
    {
        var clock = new ManualTime();
        using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock)
            .AddSingleton<IRouteProbe, RegionalProbe>().AddInterfaceDbP2PNetworking().BuildServiceProvider();
        var topology = services.GetRequiredService<INetworkTopology>();
        var controller = services.GetRequiredService<IRouteController>();
        var planner = services.GetRequiredService<IPublicationPlanner>();
        var monitor = services.GetRequiredService<IRelayBandwidthMonitor>();
        var tables = new Dictionary<string, ForwardingTable>();
        ForwardingTable Table(string id) => tables[id] = new(id, 20_000, clock);
        var interval = TimeSpan.FromMilliseconds(intervalMs);
        var options = new RelayBandwidthOptions
        {
            LocalUploadKbps = 100,
            LocalDownloadKbps = 200,
            MinimumWindow = TimeSpan.FromMilliseconds(10),
            MaximumAge = interval * 8,
            QueueDelayLimit = TimeSpan.FromMilliseconds(intervalMs == 25 ? 8 : 25)
        };
        RelaySession Join(int i) => monitor.RegisterMeasured(new(Id(i))
        {
            Relay = RelayRole.Peer,
            SpareUploadKbps = 8500,
            SpareDownloadKbps = 4500
        }, Table(Id(i)), options);

        var sessions = Enumerable.Range(0, Hubs).Select(Join).ToArray();
        for (var i = Hubs; i < Players; i++) topology.Register(new(Id(i)), Table(Id(i)));
        topology.Register(new("edge")
        {
            Relay = RelayRole.Infrastructure,
            SpareUploadKbps = 80_000,
            SpareDownloadKbps = 80_000
        }, Table("edge"));
        var groups = Enumerable.Range(0, Players).Select(i => (Source: Id(i), Rate: 30 + i % 15,
            Targets: Enumerable.Range(i + 1, Audience).Select(Id).ToArray())).ToArray();
        foreach (var group in groups)
            foreach (var id in group.Targets)
                topology.Track(new(new(group.Source, id, "movement"))
                {
                    Policy = RoutingPolicies.RealTime,
                    Priority = group.Rate % 2 == 0 ? 100 : 50,
                    RequiredKbps = group.Rate,
                    RequireRelay = true,
                    AllowPeers = true,
                    SharedPublication = true
                });

        var peerUploads = 0;
        var previous = new Dictionary<string, string>();
        for (var tick = 1; tick <= Windows; tick++)
        {
            clock.Advance(interval);
            var refresh = tick % 4 == 1;
            for (var i = 0; i < Hubs; i++)
            {
                var phase = fluctuate ? (tick + i * 13) % 82 : 0;
                if (phase is >= 70 and < 81) continue; // Let evidence expire.
                var report = Reading(clock.GetUtcNow(), intervalMs, phase);
                Assert.IsTrue(monitor.Report(sessions[i], report));
                if (phase != 65) continue;
                Assert.IsTrue(topology.RemoveNode(Id(i)));
                var old = sessions[i];
                sessions[i] = Join(i);
                Assert.IsFalse(monitor.Report(old, report));
                refresh = true;
            }

            if (refresh) await controller.RefreshAllAsync();
            var upload = new long[Hubs];
            var download = new long[Hubs];
            foreach (var group in groups)
            {
                var plan = planner.PlanSingleUpload(group.Source, "movement", group.Targets);
                Assert.IsEmpty(plan.Unavailable);
                var first = plan.Branches.Single();
                if (!fluctuate && tick > 20) Assert.AreEqual(previous[group.Source], first.NextHop);
                previous[group.Source] = first.NextHop;
                if (first.NextHop != "edge")
                {
                    var i = int.Parse(first.NextHop.AsSpan(1));
                    upload[i] += group.Rate * Audience;
                    download[i] += group.Rate;
                    peerUploads++;
                }
                var split = tables[first.NextHop].PlanForwarding(group.Source, first.Targets);
                Assert.HasCount(Audience, split.Branches);
                Assert.IsFalse(split.DeliverLocally);
                Assert.IsEmpty(split.Unavailable);
                foreach (var branch in split.Branches)
                {
                    var last = tables[branch.NextHop].PlanForwarding(first.NextHop, branch.Targets);
                    Assert.IsTrue(last.DeliverLocally);
                    Assert.IsEmpty(last.Unavailable);
                    Assert.IsEmpty(last.Branches);
                }
            }

            for (var i = 0; i < Hubs; i++)
            {
                var view = monitor.Inspect(sessions[i])!;
                Assert.AreEqual(upload[i], view.ReservedUploadKbps);
                Assert.AreEqual(download[i], view.ReservedDownloadKbps);
                Assert.IsTrue(upload[i] <= view.Upload.ForwardingKbps);
                Assert.IsTrue(download[i] <= view.Download.ForwardingKbps);
            }
        }
        Assert.IsTrue(peerUploads > 0 && peerUploads < Windows * Players);
    }

    private static RelayTrafficWindow Reading(DateTimeOffset now, int intervalMs, int phase)
    {
        var upload = phase is >= 35 and <= 40 ? 1900 : 9500;
        var download = phase is >= 53 and <= 58 ? 830 : 5500;
        var delay = phase == 22 ? TimeSpan.FromMilliseconds(intervalMs == 25 ? 10 : 45) : TimeSpan.Zero;
        return new(now, TimeSpan.FromMilliseconds(intervalMs),
            new(upload * intervalMs / 8, new(Backlogged: true, QueueDelay: delay)),
            new(download * intervalMs / 8, new(Backlogged: true)));
    }
}
