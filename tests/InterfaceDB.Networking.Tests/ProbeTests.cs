// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.P2P;
using InterfaceDB.Networking.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Routing;

[TestClass]
public sealed class ProbeTests
{
    [TestMethod]
    public async Task DefaultProbeRejectsNonceMismatchAndMeasuresUsingTheSendersClock()
    {
        var clock = new ManualTime();
        var channel = new Echo(clock);
        using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock)
            .AddSingleton<IProbeChannel>(channel).AddInterfaceDbP2PNetworking()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        var measure = services.GetRequiredService<IRouteProbe>();
        var route = new NetworkRoute(new("a", "b", "s"), 1);
        var reading = await measure.MeasureAsync(route, 7, CancellationToken.None);
        Assert.IsNotNull(reading);
        Assert.AreEqual(TimeSpan.FromMilliseconds(20), reading.RoundTripTime);
        Assert.AreEqual(TimeSpan.FromMilliseconds(10), reading.Jitter);
        Assert.AreEqual(1.0 / 3, reading.Loss, 1e-6);
        Assert.AreEqual(90, reading.CapacityKbps);
        Assert.AreEqual(2.0, reading.Cost);
        Assert.HasCount(3, channel.Nonces);
        Assert.IsNull(await measure.MeasureAsync(route, 7, CancellationToken.None));
    }

    [TestMethod]
    public async Task NoConfiguredProbeNeverInventsALatency()
    {
        using var services = new ServiceCollection().AddInterfaceDbP2PNetworking()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        var controller = services.GetRequiredService<IRouteController>();
        var manager = services.GetRequiredService<INetworkManager>();
        var topology = services.GetRequiredService<INetworkTopology>();
        var flow = new NetworkFlow("a", "b", "s");
        topology.Register(new("a"), new ForwardingTable("a"));
        topology.Register(new("b"), new ForwardingTable("b"));
        topology.Track(new(flow));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => controller.RefreshAllAsync());
        Assert.IsNull(manager.GetRoute(flow));
    }

    [TestMethod]
    public async Task PeerRequiresAnIndependentTestedFallbackByDefault()
    {
        using var lab = new RoutingLab();
        lab.Topology.Track(new(lab.Flow) { AllowPeers = true });
        lab.Add("peer", RelayRole.Peer);
        lab.Sample = r => r.IsDirect ? null : RoutingLab.Reading(r.NextHop == "peer" ? 8 : 60);
        await lab.Refresh();
        Assert.IsNull(lab.Manager.GetRoute(lab.Flow));
        lab.Add("hub", RelayRole.Infrastructure);
        await lab.Refresh();
        Assert.AreEqual("peer", lab.Active.NextHop);
        Assert.AreEqual("hub", lab.Status.Fallback!.Route.NextHop);
        lab.Topology.RemoveNode("peer");
        Assert.AreEqual("hub", lab.Active.NextHop);
    }

    [TestMethod]
    public async Task SingleFlowCanReclaimAnExpiredReservation()
    {
        using var lab = new RoutingLab();
        lab.Add("hub", RelayRole.Infrastructure, 75);
        lab.Topology.Track(new(lab.Flow) { RequiredKbps = 75 });
        await lab.Refresh();
        Assert.AreEqual("hub", lab.Active.NextHop);
        var other = new NetworkFlow("a", "b", "second");
        lab.Topology.Track(new(other) { RequiredKbps = 75 });
        lab.Clock.Advance(TimeSpan.FromMinutes(1));
        await lab.Controller.RefreshAsync(other);
        Assert.AreEqual("hub", lab.Manager.GetRoute(other)!.NextHop);
        Assert.IsNull(lab.Manager.GetRoute(lab.Flow));
    }

    [TestMethod]
    public async Task NoDoubleAllocationWhenConcurrentProbesSeeTheSameSpareBandwidth()
    {
        using var lab = new RoutingLab();
        lab.Add("hub", RelayRole.Infrastructure, 100);
        var flows = Enumerable.Range(1, 40).Select(i => new NetworkFlow("a", "b", $"stream{i}")).ToArray();
        lab.Topology.Untrack(lab.Flow);
        foreach (var flow in flows) lab.Topology.Track(new(flow) { RequiredKbps = 10 });
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Measure = async (r, token) =>
        {
            await release.Task.WaitAsync(token);
            return RoutingLab.Reading(r.IsDirect ? 150 : 5);
        };
        var tasks = flows.Select(f => lab.Controller.RefreshAsync(f).AsTask()).ToArray();
        release.SetResult();
        await Task.WhenAll(tasks);
        Assert.AreEqual(10, flows.Count(f => lab.Manager.GetRoute(f)!.NextHop == "hub"));
        lab.Topology.Register(new("hub")
        {
            Relay = RelayRole.Infrastructure,
            SpareUploadKbps = 35,
            SpareDownloadKbps = 100
        }, lab.Tables["hub"]);
        Assert.AreEqual(3, flows.Count(f => lab.Manager.GetRoute(f)!.NextHop == "hub"));
        Assert.AreEqual(37, flows.Count(f => lab.Manager.GetRoute(f)!.IsDirect));
    }

    private sealed class Echo(ManualTime clock) : IProbeChannel
    {
        public HashSet<Guid> Nonces { get; } = [];

        public ValueTask<ProbeReceipt?> EchoAsync(NetworkRoute route, Guid nonce, long requiredKbps,
            CancellationToken cancellationToken)
        {
            Assert.AreEqual(7, requiredKbps);
            Nonces.Add(nonce);
            clock.Advance(TimeSpan.FromMilliseconds(10 * Nonces.Count));
            return ValueTask.FromResult<ProbeReceipt?>(new(Nonces.Count >= 3 ? Guid.Empty : nonce,
                110 - 10 * Nonces.Count, Nonces.Count));
        }
    }
}
