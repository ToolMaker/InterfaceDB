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
public sealed class RelayBandwidthTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

    private sealed class Fixture : IDisposable
    {
        public readonly RoutingLab Lab = new();
        public readonly IRelayBandwidthMonitor Monitor;
        public readonly RelayTrafficSampler Traffic;
        public readonly RelaySession Session;
        public readonly NetworkNode Node = new("hub")
        {
            Relay = RelayRole.Peer,
            SpareUploadKbps = 1000,
            SpareDownloadKbps = 1000
        };

        public Fixture(RelayBandwidthOptions? options = null, RelayRole role = RelayRole.Peer)
        {
            Node = Node with { Relay = role };
            Monitor = Lab.Services.GetRequiredService<IRelayBandwidthMonitor>();
            Lab.Topology.Track(new(Lab.Flow) { RequiredKbps = 100, AllowPeers = true });
            Traffic = new(Lab.Clock);
            Session = Monitor.RegisterMeasured(Node, new ForwardingTable(Node.Id, clock: Lab.Clock), options);
        }

        public RelayBandwidthStatus Status => Monitor.Inspect(Session)!;

        public void Record(long up = 31_250, long down = 31_250, RelayLoad upload = default, RelayLoad download = default)
        {
            Traffic.AcknowledgeUpload(up);
            Traffic.ReceiveDownload(down);
            Lab.Clock.Advance(Interval);
            Assert.IsTrue(Monitor.Report(Session, Traffic.Capture(upload, download)));
        }

        public void Warm()
        {
            for (var i = 0; i < 3; i++) Record();
        }

        public void Dispose() => Lab.Dispose();
    }

    [TestMethod]
    public async Task MeasuredPeerNeedsBothDirectionsHeadroomAndFreshRouteTests()
    {
        using var fixture = new Fixture(new() { LocalUploadKbps = 120, LocalDownloadKbps = 50 });
        var lab = fixture.Lab;
        await lab.Refresh();
        Assert.IsTrue(lab.Active.IsDirect);
        fixture.Record();
        fixture.Record(up: 25_000, down: 62_500);
        Assert.AreEqual(0L, fixture.Status.Upload.ForwardingKbps);
        Assert.AreEqual(2, fixture.Status.Upload.RecoveryWindows);
        await lab.Refresh();
        Assert.IsTrue(lab.Probes.All(r => r.IsDirect));
        fixture.Record(up: 62_500, down: 62_500);
        var snapshot = fixture.Status;
        Assert.AreEqual(2000L, snapshot.Upload.DeliveredKbps);
        // Three windows established 800 kbps upstream and 1,000 downstream before margins.
        Assert.AreEqual(520L, snapshot.Upload.ForwardingKbps);
        Assert.AreEqual(750L, snapshot.Download.ForwardingKbps);
        Assert.AreEqual(0L, snapshot.ReservedUploadKbps);
        await lab.Refresh();
        Assert.IsTrue(lab.Active.IsDirect);
        await lab.Refresh();
        Assert.AreEqual("hub", lab.Active.NextHop);
        Assert.AreEqual(100L, fixture.Status.ReservedUploadKbps);
    }

    [TestMethod]
    public async Task AnIdleWindowDoesNotPenaliseTheHubOrRefreshItsEvidenceForever()
    {
        using var fixture = new Fixture();
        fixture.Warm();
        await fixture.Lab.Refresh();
        var active = fixture.Lab.Active;
        var expires = fixture.Status.Upload.ValidUntil;
        for (var i = 0; i < 7; ++i)
        {
            fixture.Record(up: 0);
            Assert.AreSame(active, fixture.Lab.Active);
            Assert.AreEqual(expires, fixture.Status.Upload.ValidUntil);
        }
        fixture.Lab.Clock.Advance(Interval);
        Assert.IsTrue(fixture.Lab.Active.IsDirect);
        Assert.AreEqual(0L, fixture.Status.ReservedUploadKbps);
        Assert.AreEqual(0L, fixture.Status.Upload.ForwardingKbps);
        Assert.AreEqual(800L, fixture.Status.Download.ForwardingKbps);
    }

    [TestMethod]
    public async Task UnderLoadDropMovesOnlyExcessImmediatelyAndHoldsBackRecovery()
    {
        using var fixture = new Fixture();
        var lab = fixture.Lab;
        var flows = new[] { lab.Flow, new("a", "b", "two"), new("a", "b", "three"), new("a", "b", "bulk") };
        foreach (var flow in flows)
            lab.Topology.Track(new(flow)
            {
                AllowPeers = true,
                Priority = flow.Stream == "bulk" ? 0 : 100,
                RequiredKbps = 100
            });
        fixture.Warm();
        await lab.Refresh();
        var probes = lab.Probes.Count;
        Assert.AreEqual(400L, fixture.Status.ReservedUploadKbps);
        // At 400 kbps of measured download the forwarding budget is 320.
        fixture.Record(down: 12_500, download: new(Backlogged: true));
        Assert.AreEqual(300L, fixture.Status.ReservedUploadKbps);
        Assert.IsTrue(lab.Manager.GetRoute(flows[3])!.IsDirect);
        Assert.AreEqual(3, flows.Count(f => lab.Manager.GetRoute(f)!.NextHop == "hub"));
        // A separate upload bottleneck leaves only 160 kbps.
        fixture.Record(up: 6_250, upload: new(Backlogged: true));
        Assert.AreEqual(100L, fixture.Status.ReservedUploadKbps);
        Assert.AreEqual(probes, lab.Probes.Count);
        fixture.Record();
        fixture.Record();
        await lab.Refresh();
        Assert.AreEqual(100L, fixture.Status.ReservedUploadKbps);
        fixture.Record();
        await lab.Refresh();
        Assert.AreEqual(100L, fixture.Status.ReservedUploadKbps);
        await lab.Refresh();
        Assert.AreEqual(400L, fixture.Status.ReservedUploadKbps);
    }

    [TestMethod]
    public async Task CongestionSignalsWithdrawRelayWorkEvenAtHighThroughput()
    {
        using var fixture = new Fixture();
        var lab = fixture.Lab;
        var own = new NetworkFlow("hub", "b", "player-input");
        lab.Topology.Track(new(own));
        fixture.Warm();
        await lab.Refresh();
        var ownRoute = lab.Manager.GetRoute(own);
        Assert.IsNotNull(ownRoute);
        Assert.AreEqual("hub", lab.Active.NextHop);
        fixture.Record(up: 125_000, upload: new(QueueDelay: TimeSpan.FromMilliseconds(26)));
        Assert.IsTrue(fixture.Status.Upload.Congested);
        Assert.AreEqual(0L, fixture.Status.Upload.ForwardingKbps);
        Assert.IsTrue(lab.Active.IsDirect);
        Assert.AreSame(ownRoute, lab.Manager.GetRoute(own));
        fixture.Warm();
        await lab.Refresh();
        await lab.Refresh();
        Assert.AreEqual("hub", lab.Active.NextHop);
        fixture.Record(download: new(LossFraction: 0.08));
        Assert.IsTrue(fixture.Status.Download.Congested);
        Assert.IsTrue(lab.Active.IsDirect);
        Assert.AreSame(ownRoute, lab.Manager.GetRoute(own));
    }

    [TestMethod]
    public void StaleOverlappingAndPreviousSessionSamplesCannotInflateTheBudget()
    {
        using var fixture = new Fixture();
        fixture.Record();
        var seen = fixture.Status;
        var first = new RelayTrafficWindow(seen.LastReport!.Value, Interval, new(99_000), new(99_000));
        bool Report(RelayTrafficWindow window) => fixture.Monitor.Report(fixture.Session, window);
        Assert.IsFalse(Report(first));
        Assert.IsFalse(Report(first with { EndedAt = first.EndedAt + Interval }));
        fixture.Lab.Clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.IsFalse(Report(first with { EndedAt = fixture.Lab.Clock.GetUtcNow() }));
        fixture.Lab.Clock.Advance(TimeSpan.FromSeconds(3));
        Assert.IsFalse(Report(first with { EndedAt = first.EndedAt + Interval }));
        var current = first with { EndedAt = fixture.Lab.Clock.GetUtcNow() };
        Assert.IsFalse(Report(current with { Duration = TimeSpan.Zero }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Report(current with { Upload = new(-1) }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            Report(current with { Download = new(0, new(LossFraction: double.NaN)) }));
        var replacement = fixture.Monitor.RegisterMeasured(fixture.Node,
            new ForwardingTable("hub", clock: fixture.Lab.Clock));
        Assert.IsNull(fixture.Monitor.Inspect(fixture.Session));
        fixture.Lab.Clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.IsFalse(fixture.Monitor.Report(replacement, current with { EndedAt = fixture.Lab.Clock.GetUtcNow() }));
        fixture.Lab.Clock.Advance(Interval);
        Assert.IsFalse(Report(current with { EndedAt = fixture.Lab.Clock.GetUtcNow() }));
        Assert.AreEqual(0L, fixture.Monitor.Inspect(replacement)!.Upload.ForwardingKbps);
        fixture.Lab.Topology.RemoveNode("hub");
        Assert.IsFalse(fixture.Monitor.Report(replacement, current));
    }

    [TestMethod]
    public async Task ARecoveredStandbyRequiresANewPathTestEvenWithoutAnInterveningLookup()
    {
        using var fixture = new Fixture(role: RelayRole.Infrastructure);
        var lab = fixture.Lab;
        lab.Sample = route => RoutingLab.Reading(route.IsDirect ? 10 : 30);
        fixture.Warm();
        await lab.Refresh();
        var primary = lab.Active;
        Assert.IsTrue(primary.IsDirect);
        Assert.AreEqual("hub", lab.Status.Fallback!.Route.NextHop);
        fixture.Record(upload: new(LossFraction: 0.1));
        fixture.Warm();
        Assert.IsTrue(lab.Controller.ReportFailure(lab.Flow, primary.Version));
        Assert.IsNull(lab.Manager.GetRoute(lab.Flow));
        await lab.Refresh();
        Assert.AreEqual("hub", lab.Status.Fallback!.Route.NextHop);
    }

    [TestMethod]
    public async Task AnInterruptionResetsPreviousWinsBeforeSwitchingBack()
    {
        using var fixture = new Fixture();
        var lab = fixture.Lab;
        await lab.Refresh();
        fixture.Warm();
        await lab.Refresh();
        Assert.AreEqual(1, lab.Status.ConsecutiveImprovements);
        fixture.Record(download: new(LossFraction: 0.1));
        fixture.Warm();
        await lab.Refresh();
        Assert.IsTrue(lab.Active.IsDirect);
        Assert.AreEqual(1, lab.Status.ConsecutiveImprovements);
        await lab.Refresh();
        Assert.AreEqual("hub", lab.Active.NextHop);
    }

    [TestMethod]
    public async Task ADelayedProbeCannotRestoreAWithdrawnPeerAfterRecovery()
    {
        using var fixture = new Fixture();
        var lab = fixture.Lab;
        fixture.Warm();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<PathMeasurement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Measure = (route, _) =>
        {
            if (route.IsDirect) return ValueTask.FromResult<PathMeasurement?>(RoutingLab.Reading(60));
            started.TrySetResult();
            return new(release.Task);
        };
        var refresh = lab.Refresh();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Record(up: 0, upload: new(Backlogged: true));
        fixture.Warm();
        release.SetResult(RoutingLab.Reading(2));
        await refresh;
        Assert.IsTrue(lab.Active.IsDirect);
        Assert.IsNull(lab.Status.Fallback);
    }

    [TestMethod]
    public async Task CongestionDuringAProbeDoesNotWithdrawThePlayersOwnEndpoint()
    {
        using var fixture = new Fixture();
        var lab = fixture.Lab;
        fixture.Warm();
        var own = new NetworkFlow("hub", "b", "input");
        lab.Topology.Track(new(own));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<PathMeasurement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Measure = (_, _) =>
        {
            started.TrySetResult();
            return new(release.Task);
        };
        var refresh = lab.Controller.RefreshAsync(own);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Record(download: new(LossFraction: 0.5));
        release.SetResult(RoutingLab.Reading(12));
        await refresh;
        Assert.IsTrue(lab.Manager.GetRoute(own)!.IsDirect);
        Assert.AreEqual(0L, fixture.Status.Download.ForwardingKbps);
    }

    [TestMethod]
    public async Task SpareCapacityBreaksTiesWithoutOverridingLatency()
    {
        using var fixture = new Fixture();
        var lab = fixture.Lab;
        fixture.Warm();
        lab.Add("almost-full", RelayRole.Infrastructure, 125);
        lab.Add("huge", RelayRole.Infrastructure, 1_000_000);
        lab.Sample = r => RoutingLab.Reading(r.IsDirect ? 90 : r.NextHop == "huge" ? 65 : 18);
        await lab.Refresh();
        Assert.AreEqual("hub", lab.Active.NextHop);
        fixture.Record(up: 0, upload: new(Backlogged: true));
        Assert.AreEqual("almost-full", lab.Active.NextHop);
    }

    [TestMethod]
    public void LimitsAreExplicitAndCountersAreBoundedByVolunteerConsent()
    {
        using var fixture = new Fixture();
        var table = new ForwardingTable("hub");
        Assert.ThrowsExactly<ArgumentException>(() =>
            fixture.Monitor.RegisterMeasured(fixture.Node with { Relay = RelayRole.None }, table));
        Assert.ThrowsExactly<ArgumentException>(() =>
            fixture.Monitor.RegisterMeasured(fixture.Node with { SpareUploadKbps = 0 }, table));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            fixture.Monitor.RegisterMeasured(fixture.Node, table, new() { HeadroomFraction = double.NaN }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            fixture.Monitor.RegisterMeasured(fixture.Node, table, new() { RecoveryWindows = 0 }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => fixture.Traffic.ReceiveDownload(-1));
        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Traffic.Capture());
        for (var i = 0; i < 3; ++i) fixture.Record(long.MaxValue, long.MaxValue);
        Assert.AreEqual(1000L, fixture.Status.Upload.ForwardingKbps);
        Assert.AreEqual(1000L, fixture.Status.Download.ForwardingKbps);
    }
}
