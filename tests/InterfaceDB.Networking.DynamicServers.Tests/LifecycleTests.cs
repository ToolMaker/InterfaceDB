// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.DynamicServers;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Groups;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.DynamicServers;

[TestClass]
public sealed class LifecycleTests
{
    [TestMethod]
    public async Task QueuePressureSwitchesImmediatelyAndRecoveryRequiresCleanWindowsAndANewTest()
    {
        await using var lab = new ServerLab(recovery: 3, options: new() { DrainTime = TimeSpan.FromSeconds(3) });
        for (var tick = 1; tick <= 2; tick++)
            Assert.AreEqual(GroupUpdate.Unmeasured, await lab.Step(lab.Frame(tick)));
        Assert.AreEqual(0, lab.West.Starts + lab.East.Starts);
        await lab.Apply(lab.Frame(3));
        var old = lab.Routes.GetRoute(ServerLab.Flow)!;
        Assert.AreEqual("west", old.NextHop);
        var lease = lab.Status("west").LeaseId;
        lab.West.LoadUp = new(QueueDelay: TimeSpan.FromMilliseconds(30));
        await lab.Apply(lab.Frame(4));
        Assert.AreEqual("east", lab.Routes.GetRoute(ServerLab.Flow)!.NextHop);
        Assert.AreEqual(ServerPhase.Draining, lab.Status("west").Phase);
        Assert.AreEqual(0L, lab.Status("west").Bandwidth.Upload.ForwardingKbps);
        lab.West.LoadUp = default;
        await lab.Apply(lab.Frame(5));
        await lab.Apply(lab.Frame(6));
        Assert.AreEqual("east", lab.Routes.GetRoute(ServerLab.Flow)!.NextHop);
        await lab.Apply(lab.Frame(7));
        var back = lab.Routes.GetRoute(ServerLab.Flow)!;
        Assert.AreEqual("west", back.NextHop);
        Assert.AreNotEqual(old.Version, back.Version);
        Assert.AreEqual(lease, lab.Status("west").LeaseId);
        Assert.AreEqual(1, lab.West.Starts);
        Assert.AreEqual(0, lab.West.Stops);
        Assert.AreEqual(2, lab.Probes.Count(p => p.NextHop == "west"));
    }

    [TestMethod]
    public async Task AClosedServerRestartsWithANewLeaseAndLateShutdownCannotKillIt()
    {
        await using var lab = new ServerLab(options: new() { DrainTime = TimeSpan.FromMilliseconds(250) });
        await lab.Apply(lab.Frame(1));
        var first = lab.Status("west").LeaseId!.Value;
        var old = lab.Publications.PlanSingleUpload("a", "movement", ["b"]).Branches.Single();
        lab.West.Download = 64;
        lab.West.LoadDown = new(Backlogged: true);
        await lab.Apply(lab.Frame(2));
        Assert.AreEqual("east", lab.Routes.GetRoute(ServerLab.Flow)!.NextHop);
        Assert.IsNotNull(lab.West.Instances.PlanForwarding(first, "a", old.Targets));
        await lab.Apply(lab.Frame(3));
        Assert.AreEqual(ServerPhase.Dormant, lab.Status("west").Phase);
        Assert.IsNull(lab.West.Instances.PlanForwarding(first, "a", old.Targets));
        lab.West.Download = 1000;
        await lab.Apply(lab.Frame(4));
        var fresh = lab.Status("west").LeaseId!.Value;
        Assert.AreNotEqual(first, fresh);
        Assert.AreEqual(2, lab.West.Starts);
        await lab.West.ReleaseAsync(first, default);
        var latest = lab.Publications.PlanSingleUpload("a", "movement", ["b"]).Branches.Single();
        Assert.AreEqual("west", latest.NextHop);
        Assert.HasCount(1, lab.West.Instances.PlanForwarding(fresh, "a", latest.Targets)!.Branches);
        Assert.HasCount(1, lab.West.Instances.PlanForwarding(fresh, "a", old.Targets)!.Unavailable);
    }

    [TestMethod]
    public async Task EndingTheLastSessionDrainsAndRetriesAFailedShutdown()
    {
        await using var lab = new ServerLab(options: new() { DrainTime = TimeSpan.Zero });
        await lab.Apply(lab.Frame(1));
        lab.West.ReleaseFailures = 1;
        await lab.Apply(new(2, [], []));
        Assert.IsNull(lab.Routes.GetRoute(ServerLab.Flow));
        Assert.AreEqual(ServerPhase.ReleasePending, lab.Status("west").Phase);
        await lab.Apply(new(3, [], []));
        Assert.AreEqual(ServerPhase.Dormant, lab.Status("west").Phase);
        Assert.IsNull(lab.Status("west").LeaseId);
        Assert.AreEqual(2, lab.West.Stops);
        Assert.AreEqual(0, lab.East.Starts);
    }

    [TestMethod]
    public async Task StableAssignmentsAvoidExcessiveProbingAndExpireWithoutReports()
    {
        await using var lab = new ServerLab();
        await lab.Apply(lab.Frame(1));
        var old = lab.Routes.GetRoute(ServerLab.Flow)!;
        for (var tick = 2; tick <= 24; tick++) await lab.Apply(lab.Frame(tick));
        Assert.AreSame(old, lab.Routes.GetRoute(ServerLab.Flow));
        Assert.AreEqual(2, lab.Probes.Count);
        Assert.AreEqual(24, lab.West.Samples);
        Assert.AreEqual(24, lab.East.Samples);
        lab.Clock.Advance(2000);
        Assert.IsNull(lab.Routes.GetRoute(ServerLab.Flow));
        Assert.AreEqual(0L, lab.Status("west").Bandwidth.Upload.ForwardingKbps);
        Assert.HasCount(1, lab.Publications.PlanSingleUpload("a", "movement", ["b"]).Unavailable);
        await lab.Apply(lab.Frame(25));
        Assert.AreNotEqual(old.Version, lab.Routes.GetRoute(ServerLab.Flow)!.Version);
    }

    [TestMethod]
    public async Task EmptyOrInvalidEvidenceCannotRecruitClientsOrOverrunADegradedSite()
    {
        await using var lab = new ServerLab();
        lab.East.Missing = true;
        await lab.Apply(lab.Frame(1));
        lab.West.LoadUp = new(Backlogged: true);
        lab.West.Upload = 64;
        Assert.AreEqual(GroupUpdate.Unmeasured, await lab.Step(lab.Frame(2)));
        Assert.IsNull(lab.Routes.GetRoute(ServerLab.Flow));
        Assert.AreEqual(1L, lab.Manager.Current.Tick);
        lab.West.Transform = s => s with { Traffic = s.Traffic with { EndedAt = lab.Clock.GetUtcNow().AddSeconds(5) } };
        Assert.AreEqual(GroupUpdate.Unmeasured, await lab.Step(lab.Frame(3)));
        lab.West.Transform = null;
        lab.West.Upload = 1000;
        await lab.Apply(lab.Frame(4));
        Assert.AreEqual("west", lab.Routes.GetRoute(ServerLab.Flow)!.NextHop);
    }

    [TestMethod]
    public async Task FailedActivationWrongLeaseAndFailedProbeLeaveNoOrphanWorkloads()
    {
        foreach (var failure in new[] { "activate", "lease", "probe", "bandwidth", "rtt" })
        {
            await using var lab = new ServerLab(options: new() { MaximumRouteRtt = TimeSpan.FromMilliseconds(80) });
            lab.West.StartFails = failure == "activate";
            lab.West.WrongLease = failure == "lease";
            lab.OnProbe = (route, _) => ValueTask.FromResult<PathMeasurement?>(route.NextHop == "east" ?
                ServerLab.Path(60) : failure switch
                {
                    "probe" => null,
                    "bandwidth" => ServerLab.Path(3, 99),
                    "rtt" => ServerLab.Path(100),
                    _ => ServerLab.Path(10)
                });
            await lab.Apply(lab.Frame(1));
            Assert.AreEqual("east", lab.Routes.GetRoute(ServerLab.Flow)!.NextHop);
            Assert.AreEqual(ServerPhase.Dormant, lab.Status("west").Phase);
            Assert.AreEqual(1, lab.West.Stops);
        }
    }
}
