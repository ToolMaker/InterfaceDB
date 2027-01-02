// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using InterfaceDB.Networking.P2P;
using InterfaceDB.Networking.Routing;
using Microsoft.Extensions.DependencyInjection;
using static InterfaceDB.Development.Tests.Networking.Routing.RoutingLab;

namespace InterfaceDB.Development.Tests.Networking.Routing;

[TestClass]
public sealed class RouteTests
{
    [TestMethod]
    public void BasicManagerIsDirectIdempotentAndDoesNotOverrideAnExistingProvider()
    {
        using var services = new ServiceCollection().AddInterfaceDbNetworking()
            .AddInterfaceDbNetworking().BuildServiceProvider();
        var flow = new NetworkFlow("a", "b", "game");
        var manager = services.GetServices<INetworkManager>().Single();
        Assert.AreSame(manager, services.GetRequiredService<INetworkManager>());
        Assert.IsTrue(manager.GetRoute(flow)!.IsDirect);
        Assert.AreEqual("b", manager.GetRoute(flow)!.NextHop);
        using var other = new ServiceCollection().AddSingleton(manager).AddInterfaceDbNetworking().BuildServiceProvider();
        Assert.AreSame(manager, other.GetServices<INetworkManager>().Single());
        Assert.ThrowsExactly<ArgumentException>(() => new NetworkFlow("a", "a", "game"));
        Assert.ThrowsExactly<ArgumentException>(() => new NetworkRoute(flow, 1, ["r", "r"]));
        Assert.ThrowsExactly<ArgumentException>(() => new NetworkRoute(flow, 2, ["b"]));
    }

    [TestMethod]
    public async Task AdaptiveRegistrationIsIsolatedAndOnlyReturnsValidatedRoutes()
    {
        using var lab = new RoutingLab();
        using var other = new RoutingLab();
        Assert.IsNull(lab.Manager.GetRoute(lab.Flow));
        Assert.AreEqual(RouteAvailability.Unvalidated, lab.Status.Availability);
        Assert.HasCount(1, lab.Services.GetServices<INetworkManager>().ToList());
        await lab.Refresh();
        Assert.AreEqual("b", lab.Active.NextHop);
        Assert.IsNull(other.Manager.GetRoute(lab.Flow));
        Assert.IsNull(lab.Manager.GetRoute(new("a", "b", "another-stream")));
        Assert.IsTrue(lab.Topology.Untrack(lab.Flow));
        Assert.IsFalse(lab.Topology.Untrack(lab.Flow));
        Assert.AreEqual(RouteAvailability.Untracked, lab.Status.Availability);
        Assert.IsNull(lab.Manager.GetRoute(lab.Flow));
    }

    [TestMethod]
    public async Task IdenticalSubscriptionKeepsItsRouteButPermissionChangesRevokeIt()
    {
        using var lab = new RoutingLab();
        lab.Add("r", RelayRole.Infrastructure);
        lab.Topology.Track(new(lab.Flow) { AllowedRelays = ImmutableHashSet.Create("s", "r") });
        await lab.Refresh();
        var prior = lab.Active;
        Assert.AreEqual("r", prior.NextHop);
        lab.Topology.Track(new(lab.Flow) { AllowedRelays = ImmutableHashSet.Create("r", "s") });
        Assert.AreSame(prior, lab.Active);
        lab.Topology.Track(new(lab.Flow) { AllowedRelays = ImmutableHashSet.Create("R", "s") });
        Assert.IsNull(lab.Manager.GetRoute(lab.Flow));
        await lab.Refresh();
        Assert.IsTrue(lab.Active.IsDirect);
    }

    [TestMethod]
    public async Task SwitchRequiresSustainedImprovementAndPreservesInflightVersions()
    {
        using var lab = new RoutingLab();
        await lab.Refresh();
        var original = lab.Active;
        lab.Add("fast", RelayRole.Infrastructure);
        await lab.Refresh();
        Assert.AreSame(original, lab.Active);
        Assert.AreEqual(1, lab.Status.ConsecutiveImprovements);
        lab.Sample = r => Reading(r.IsDirect ? 100 : 95);
        await lab.Refresh();
        Assert.AreEqual(0, lab.Status.ConsecutiveImprovements);
        lab.Sample = r => Reading(r.IsDirect ? 100 : 65);
        await lab.Refresh();
        await lab.Refresh();
        var selected = lab.Active;
        Assert.AreEqual("fast", selected.NextHop);
        Assert.IsTrue(lab.Tables["a"].TryForward(lab.Flow, original.Version, null, out var oldNext));
        Assert.AreEqual("b", oldNext);
        Assert.IsTrue(lab.Tables["fast"].TryForward(lab.Flow, selected.Version, "a", out var next));
        Assert.AreEqual("b", next);
        Assert.IsFalse(lab.Tables["fast"].TryForward(lab.Flow, selected.Version, "wrong", out _));
        Assert.IsTrue(lab.Tables["b"].TryForward(lab.Flow, selected.Version, "fast", out var end));
        Assert.IsNull(end);
        Assert.IsFalse(lab.Controller.ReportFailure(lab.Flow, original.Version));
        Assert.IsTrue(lab.Controller.ReportFailure(lab.Flow, selected.Version));
        Assert.AreEqual(original.Version, lab.Active.Version);
        lab.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.IsNull(lab.Manager.GetRoute(lab.Flow));
        Assert.IsFalse(lab.Tables["a"].TryForward(lab.Flow, original.Version, null, out _));
    }

    [TestMethod]
    public async Task AutomaticFailoverWhenProbeFailsOrNodeLeaves()
    {
        using var lab = new RoutingLab();
        lab.Add("relay", RelayRole.Infrastructure);
        await lab.Refresh();
        Assert.AreEqual("relay", lab.Active.NextHop);
        lab.Sample = r => r.IsDirect ? Reading(43) : throw new IOException("Relay unavailable.");
        await lab.Refresh();
        Assert.IsTrue(lab.Active.IsDirect);
        lab.Sample = r => r.IsDirect ? null : Reading(35);
        await lab.Refresh();
        Assert.AreEqual("relay", lab.Active.NextHop);
        Assert.IsNull(lab.Status.Fallback);
        Assert.IsTrue(lab.Topology.RemoveNode("relay"));
        Assert.IsNull(lab.Manager.GetRoute(lab.Flow));
    }

    [TestMethod]
    public async Task PeerRelayRequiresConsentBothWaysAndReactsToCapacity()
    {
        using var lab = new RoutingLab();
        lab.Add("c", RelayRole.Peer);
        await lab.Refresh();
        Assert.IsTrue(lab.Active.IsDirect);
        lab.Topology.Track(new(lab.Flow) { AllowPeers = true, RequiredKbps = 250 });
        await lab.Refresh();
        Assert.AreEqual("c", lab.Active.NextHop);
        lab.Add("c", RelayRole.Peer, 500);
        Assert.AreEqual("c", lab.Active.NextHop);
        lab.Add("c", RelayRole.Peer, 100);
        Assert.IsTrue(lab.Active.IsDirect);
        lab.Add("c", RelayRole.Peer, 800);
        await lab.Refresh();
        Assert.IsTrue(lab.Active.IsDirect);
        await lab.Refresh();
        Assert.AreEqual("c", lab.Active.NextHop);
        lab.Add("c");
        Assert.IsTrue(lab.Active.IsDirect);
        lab.Add("c", RelayRole.Peer);
        await lab.Refresh();
        await lab.Refresh();
        lab.Topology.RemoveNode("c");
        Assert.IsTrue(lab.Active.IsDirect);
    }

    [TestMethod]
    public async Task SameEndpointsCanUseDifferentPoliciesAndReportUnreachableTargets()
    {
        using var lab = new RoutingLab();
        lab.Add("costly", RelayRole.Infrastructure);
        var batch = new NetworkFlow("a", "b", "batch");
        lab.Topology.Track(new(lab.Flow) { Policy = RoutingPolicies.RealTime, TargetRtt = TimeSpan.FromMilliseconds(15) });
        lab.Topology.Track(new(batch) { Policy = RoutingPolicies.Batch });
        lab.Sample = r => r.IsDirect ? Reading(70, 100, 1) : Reading(23, 100, 100);
        await lab.Refresh();
        Assert.AreEqual("costly", lab.Active.NextHop);
        Assert.IsFalse(lab.Status.MeetsTarget!.Value);
        Assert.IsTrue(lab.Manager.GetRoute(batch)!.IsDirect);
    }

    [TestMethod]
    public async Task PriorityReclaimsBandwidthWithoutOversubscribingTheRelay()
    {
        using var lab = new RoutingLab();
        lab.Add("r", RelayRole.Infrastructure, 100);
        var batch = new NetworkFlow("a", "b", "batch");
        lab.Topology.Track(new(batch) { RequiredKbps = 80, Policy = RoutingPolicies.Batch });
        lab.Sample = r => r.IsDirect ? Reading(100, 1000, 10) : Reading(18);
        await lab.Controller.RefreshAsync(batch);
        Assert.AreEqual("r", lab.Manager.GetRoute(batch)!.NextHop);
        lab.Topology.Track(new(lab.Flow) { RequiredKbps = 50, Policy = RoutingPolicies.RealTime });
        await lab.Controller.RefreshAsync(lab.Flow);
        Assert.AreEqual("r", lab.Active.NextHop);
        Assert.IsTrue(lab.Manager.GetRoute(batch)!.IsDirect);
        await lab.Refresh();
        Assert.IsTrue(lab.Manager.GetRoute(batch)!.IsDirect);
        Assert.AreEqual("r", lab.Active.NextHop);
    }

    [TestMethod]
    public async Task RegionIsRequiredOnlyForConfiguredStreamsAndExpiresEvenWithActiveAccess()
    {
        using var lab = new RoutingLab(new() { MaximumRegionAge = TimeSpan.FromSeconds(10) });
        var gated = new NetworkFlow("a", "b", "region-required");
        lab.Topology.Track(new(gated) { RequireRegion = true });
        await lab.Refresh();
        Assert.IsNull(lab.Manager.GetRoute(gated));
        Assert.IsTrue(lab.Active.IsDirect);
        lab.Add("a", region: "ZA");
        var denied = lab.Controller.Inspect(gated);
        Assert.AreEqual(RouteAvailability.AdmissionRequired, denied.Availability);
        Assert.AreEqual("b", denied.PendingNodes.Single());
        lab.Add("b", region: "ZA");
        await lab.Refresh();
        Assert.IsNotNull(lab.Manager.GetRoute(gated));
        Assert.AreEqual(RouteAvailability.Active, lab.Controller.Inspect(gated).Availability);
        lab.Clock.Advance(TimeSpan.FromSeconds(11));
        Assert.IsNull(lab.Manager.GetRoute(gated));
        Assert.IsNotNull(lab.Manager.GetRoute(lab.Flow));
        Assert.AreEqual(RouteAvailability.AdmissionRequired, lab.Controller.Inspect(gated).Availability);
        lab.Topology.RemoveNode("a");
        Assert.AreEqual(RouteAvailability.MissingParticipant, lab.Controller.Inspect(gated).Availability);
        Assert.AreEqual("a", lab.Controller.Inspect(gated).PendingNodes.Single());
    }

    [TestMethod]
    public async Task RejectsBadMeasurementsAndRespectsAnExplicitDirectOnlyList()
    {
        using var lab = new RoutingLab();
        lab.Add("r", RelayRole.Infrastructure);
        lab.Topology.Track(new(lab.Flow) { AllowedRelays = ImmutableHashSet<string>.Empty });
        lab.Sample = r => Reading(15, loss: double.NaN);
        await lab.Refresh();
        Assert.HasCount(1, lab.Probes);
        Assert.IsNull(lab.Manager.GetRoute(lab.Flow));
        lab.Sample = r => Reading(10, cost: -1);
        await lab.Refresh();
        Assert.IsNull(lab.Manager.GetRoute(lab.Flow));
        Assert.ThrowsExactly<ArgumentException>(() => lab.Topology.Track(new(lab.Flow) { Policy = "unknown" }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddInterfaceDbP2PNetworking(new() { MinimumImprovementFraction = double.NaN }));
    }
}
