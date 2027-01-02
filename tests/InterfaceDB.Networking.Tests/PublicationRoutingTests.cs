// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Development.Samples.Networking;
using InterfaceDB.Networking.P2P;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Bandwidth;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Routing;

[TestClass]
public sealed class PublicationRoutingTests
{
    private static readonly string[] Subscribers = ["b0", "b1", "b2", "b3"];

    private sealed class Match : IDisposable
    {
        public readonly RoutingLab Lab = new();
        public readonly IRelayBandwidthMonitor Monitor;
        public readonly RelaySession Peer;
        public readonly ForwardingTable Hub;

        public Match(bool shared = true)
        {
            Lab.Topology.Untrack(Lab.Flow);
            Lab.Add("edge", RelayRole.Infrastructure, 2000);
            Lab.Sample = r => RoutingLab.Reading(r.IsDirect ? 2 : r.NextHop == "hub" ? 8 : 30);
            Hub = new("hub", clock: Lab.Clock);
            Monitor = Lab.Services.GetRequiredService<IRelayBandwidthMonitor>();
            Peer = Monitor.RegisterMeasured(new("hub")
            {
                Relay = RelayRole.Peer,
                SpareUploadKbps = 500,
                SpareDownloadKbps = 150
            }, Hub);
            foreach (var id in Subscribers)
            {
                Lab.Add(id);
                Lab.Topology.Track(new(new("a", id, "live"))
                {
                    AllowPeers = true,
                    RequireRelay = true,
                    SharedPublication = shared,
                    RequiredKbps = 100
                });
            }
            for (var i = 0; i < 3; i++) Record(31_250, 31_250);
        }

        public RelayBandwidthStatus Status => Monitor.Inspect(Peer)!;
        public PublicationPlan Plan() => Lab.Manager.PlanPublication("a", "live", Subscribers);
        public PublicationPlan SingleUpload() => Lab.Services.GetRequiredService<IPublicationPlanner>()
            .PlanSingleUpload("a", "live", Subscribers);

        public void Record(long up, long down, bool busy = false)
        {
            var duration = TimeSpan.FromMilliseconds(250);
            Lab.Clock.Advance(duration);
            Assert.IsTrue(Monitor.Report(Peer, new(Lab.Clock.GetUtcNow(), duration,
                new(up, new(Backlogged: busy)), new(down, new(Backlogged: busy)))));
        }

        public void Dispose() => Lab.Dispose();
    }

    [TestMethod]
    public Task MemoryRepositoriesReceiveEveryPublishedEventAcrossPeerSwitches() => MemoryHub.RunAsync();

    [TestMethod]
    public async Task SharedIngressIsReleasedWhenAHigherPriorityPublisherNeedsTheHub()
    {
        using var match = new Match();
        await match.Lab.Refresh();
        Assert.AreEqual("hub", match.Plan().Branches.Single().NextHop);
        foreach (var subscriber in Subscribers)
        {
            var flow = new NetworkFlow("b", subscriber, "live");
            match.Lab.Topology.Track(new(flow)
            {
                Policy = RoutingPolicies.RealTime,
                RequiredKbps = 100,
                AllowPeers = true,
                RequireRelay = true,
                SharedPublication = true
            });
            await match.Lab.Controller.RefreshAsync(flow);
            Assert.AreEqual("hub", match.Lab.Manager.GetRoute(flow)!.NextHop);
            Assert.AreEqual(100L, match.Status.ReservedDownloadKbps);
            Assert.AreEqual("edge", match.Plan().Branches.Single().NextHop);
        }
        Assert.AreEqual(400L, match.Status.ReservedUploadKbps);
        match.Lab.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.AreEqual(0L, match.Status.ReservedUploadKbps);
        Assert.AreEqual(0L, match.Status.ReservedDownloadKbps);
        var afterExpiry = match.Lab.Manager.PlanPublication("b", "live", Subscribers);
        Assert.AreEqual("edge", afterExpiry.Branches.Single().NextHop);
        Assert.IsEmpty(afterExpiry.Unavailable);
    }

    [TestMethod]
    public async Task SamePayloadUsesOneUploadAndFourOutboundReservations()
    {
        using var match = new Match();
        await match.Lab.Refresh();
        var source = match.Lab.Manager.PlanPublication("a", "live", [.. Subscribers, "b1", "absent"]);
        Assert.AreEqual("absent", source.Unavailable.Single().Destination);
        var first = source.Branches.Single();
        Assert.AreEqual("hub", first.NextHop);
        Assert.HasCount(4, first.Targets);
        Assert.AreEqual(100L, match.Status.ReservedDownloadKbps);
        Assert.AreEqual(400L, match.Status.ReservedUploadKbps);
        Assert.IsFalse(match.Lab.Probes.Any(r => r.IsDirect));
        var split = match.Hub.PlanForwarding("a", first.Targets);
        Assert.IsFalse(split.DeliverLocally);
        Assert.IsEmpty(split.Unavailable);
        Assert.HasCount(4, split.Branches);
        foreach (var branch in split.Branches)
        {
            var last = match.Lab.Tables[branch.NextHop].PlanForwarding("hub", branch.Targets);
            Assert.IsTrue(last.DeliverLocally);
            Assert.IsEmpty(last.Branches);
            Assert.IsEmpty(last.Unavailable);
        }
        foreach (var id in Subscribers)
        {
            Assert.IsTrue(match.Lab.Topology.Untrack(new("a", id, "live")));
            var remaining = 3 - Array.IndexOf(Subscribers, id);
            Assert.AreEqual(remaining == 0 ? 0L : 100L, match.Status.ReservedDownloadKbps);
            Assert.AreEqual(remaining * 100L, match.Status.ReservedUploadKbps);
        }
    }

    [TestMethod]
    public async Task SeparatePayloadsNeverBorrowTheSharedDownloadReservation()
    {
        using var match = new Match(shared: false);
        await match.Lab.Refresh();
        Assert.AreEqual(100L, match.Status.ReservedUploadKbps);
        Assert.AreEqual(100L, match.Status.ReservedDownloadKbps);
        Assert.AreEqual(1, Subscribers.Count(id => match.Lab.Manager.GetRoute(new("a", id, "live"))!.NextHop == "hub"));
    }

    [TestMethod]
    public async Task ExistingWorkStaysWhenSpareHeadroomIsUnprovenThenShedsOnRealPressure()
    {
        using var match = new Match();
        await match.Lab.Refresh();
        for (var i = 0; i < 16; i++) match.Record(12_500, 3_125);
        Assert.AreEqual("hub", match.Plan().Branches.Single().NextHop);
        Assert.AreEqual(400L, match.Status.Upload.ForwardingKbps);
        Assert.AreEqual(100L, match.Status.Download.ForwardingKbps);
        match.Record(7_813, 6_250, busy: true);
        Assert.AreEqual(200L, match.Status.ReservedUploadKbps);
        Assert.AreEqual(100L, match.Status.ReservedDownloadKbps);
        Assert.HasCount(2, match.Plan().Branches);
        match.Record(6_250, 2_000, busy: true);
        Assert.AreEqual(0L, match.Status.ReservedUploadKbps);
        Assert.AreEqual(0L, match.Status.ReservedDownloadKbps);
        Assert.AreEqual("edge", match.Plan().Branches.Single().NextHop);
    }

    [TestMethod]
    public async Task ConstrainedPublisherUsesOneTestedHubWhenPartialFailureWouldDoubleItsUploads()
    {
        using var match = new Match();
        await match.Lab.Refresh();
        Assert.AreEqual("hub", match.SingleUpload().Branches.Single().NextHop);
        var probes = match.Lab.Probes.Count;
        match.Record(7_813, 31_250, busy: true);
        Assert.HasCount(2, match.Plan().Branches);
        var single = match.SingleUpload();
        Assert.IsEmpty(single.Unavailable);
        var branch = single.Branches.Single();
        Assert.AreEqual("edge", branch.NextHop);
        Assert.HasCount(4, match.Lab.Tables["edge"].PlanForwarding("a", branch.Targets).Branches);
        Assert.AreEqual(0L, match.Status.ReservedUploadKbps);
        Assert.AreEqual(0L, match.Status.ReservedDownloadKbps);
        Assert.AreEqual(probes, match.Lab.Probes.Count);
        Assert.AreEqual("edge", match.Plan().Branches.Single().NextHop);
    }

    [TestMethod]
    public async Task ConstrainedPublisherDefersWithoutChangingReservationsIfTheGroupCannotFit()
    {
        using var match = new Match();
        match.Lab.Add("edge", RelayRole.Infrastructure, 300);
        await match.Lab.Refresh();
        match.Record(7_813, 31_250, busy: true);
        var previous = match.Plan().Branches.SelectMany(b => b.Targets).ToArray();
        // Two streams have already moved to the edge. Each standby would fit separately.
        var deferred = match.SingleUpload();
        Assert.IsEmpty(deferred.Branches);
        Assert.HasCount(4, deferred.Unavailable);
        CollectionAssert.AreEqual(previous, match.Plan().Branches.SelectMany(b => b.Targets).ToArray());
        Assert.AreEqual(200L, match.Status.ReservedUploadKbps);
        Assert.AreEqual(100L, match.Status.ReservedDownloadKbps);
        match.Lab.Add("edge", RelayRole.Infrastructure, 400);
        Assert.AreEqual("edge", match.SingleUpload().Branches.Single().NextHop);
    }

    [TestMethod]
    public async Task SingleUploadRequiresAuthorisedSharedRelaySubscriptions()
    {
        using var match = new Match(shared: false);
        await match.Lab.Refresh();
        Assert.ThrowsExactly<ArgumentException>(() => match.SingleUpload());
        var unknown = match.Lab.Services.GetRequiredService<IPublicationPlanner>()
            .PlanSingleUpload("a", "live", ["absent", "b1"]);
        Assert.IsEmpty(unknown.Branches);
        Assert.HasCount(2, unknown.Unavailable);
    }

    [TestMethod]
    public async Task HeaderValidationRetainsInflightVersionAcrossSwitchAndRejectsWrongSenders()
    {
        using var match = new Match();
        await match.Lab.Refresh();
        var old = match.Plan().Branches.Single();
        match.Record(0, 0, busy: true);
        Assert.AreEqual("edge", match.Plan().Branches.Single().NextHop);
        Assert.HasCount(4, match.Hub.PlanForwarding("a", old.Targets).Branches);
        var wrong = match.Hub.PlanForwarding("edge", old.Targets);
        Assert.HasCount(4, wrong.Unavailable);
        Assert.IsEmpty(wrong.Branches);
        Assert.IsFalse(wrong.DeliverLocally);
        var first = old.Targets[0];
        Assert.ThrowsExactly<ArgumentException>(() => match.Hub.PlanForwarding("a", [first, first]));
        Assert.ThrowsExactly<ArgumentException>(() =>
            match.Hub.PlanForwarding("a", [first, new(new("a", "b1", "another"), 12)]));
        match.Lab.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.HasCount(4, match.Hub.PlanForwarding("a", old.Targets).Unavailable);
    }

    [TestMethod]
    public async Task HubOnlyStreamCannotAccidentallyBecomeDirectFanOut()
    {
        using var match = new Match();
        await match.Lab.Refresh();
        match.Lab.Topology.RemoveNode("hub");
        match.Lab.Topology.RemoveNode("edge");
        await match.Lab.Refresh();
        Assert.IsEmpty(match.Plan().Branches);
        Assert.HasCount(4, match.Plan().Unavailable);
        Assert.ThrowsExactly<ArgumentException>(() => match.Lab.Topology.Track(new(match.Lab.Flow)
        { RequireRelay = true, AllowedRelays = [] }));
    }

    [TestMethod]
    public async Task OnePublishersMeasurementsCannotCoverAnotherPublishersIngress()
    {
        using var match = new Match();
        await match.Lab.Refresh();
        var other = new NetworkFlow("b1", "b2", "live");
        match.Lab.Topology.Track(new(other)
        {
            AllowPeers = true,
            RequireRelay = true,
            SharedPublication = true,
            RequiredKbps = 100
        });
        await match.Lab.Controller.RefreshAsync(other);
        Assert.AreEqual("edge", match.Lab.Manager.GetRoute(other)!.NextHop);
        Assert.AreEqual(100L, match.Status.ReservedDownloadKbps);
    }
}
