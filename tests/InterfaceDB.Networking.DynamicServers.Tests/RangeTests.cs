// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.DynamicServers;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Groups;

namespace InterfaceDB.Development.Tests.Networking.DynamicServers;

[TestClass]
public sealed class RangeTests
{
    [TestMethod]
    public async Task AggregateClientDemandBlocksTheOldRouteWhenNoOtherSiteIsAvailable()
    {
        await using var lab = new ServerLab();
        lab.East.Missing = true;
        var frame = new ServerFrame(1, [lab.Player("a"), lab.Player("b"), lab.Player("c")],
            [new(ServerLab.Flow, 100), new(new("a", "c", "movement"), 100)]);
        await lab.Apply(frame);
        Assert.AreEqual(200L, lab.Status("west").Bandwidth.ReservedDownloadKbps);
        lab.West.Paths["a"] = ServerLab.Path(1, 150);
        Assert.AreEqual(GroupUpdate.Unmeasured, await lab.Step(frame with { Tick = 2 }));
        foreach (var subscription in frame.Streams) Assert.IsNull(lab.Routes.GetRoute(subscription.Flow));
        Assert.AreEqual(ServerPhase.Suspended, lab.Status("west").Phase);
    }

    [TestMethod]
    public async Task OneHundredPlayersMergeOnTheOnlySiteWithEnoughUploadThenTwoLocalPlayersReturn()
    {
        await using var lab = new ServerLab(options: new() { DrainTime = TimeSpan.Zero });
        lab.West.Upload = 6000;
        lab.East.Upload = 12_000;
        lab.East.Download = 100;
        var ids = Enumerable.Range(0, 100).Select(i => $"p{i}").ToArray();
        foreach (var id in ids[50..]) lab.West.Paths[id] = ServerLab.Path(80);
        static ServerStream Stream(string source, string target) => new(new(source, target, "storm"), 100, true);
        await lab.Apply(new(1, [.. ids.Select((id, i) => lab.Player(id, i < 50 ? 0 : 100))],
            [.. ids[1..50].Select(id => Stream(ids[0], id)), .. ids[51..].Select(id => Stream(ids[50], id))]));
        Assert.HasCount(2, lab.Manager.Current.Sessions);
        Assert.AreEqual(50, lab.Status("west").Players);
        Assert.AreEqual(50, lab.Status("east").Players);

        await lab.Apply(new(2, [.. ids.Select(id => lab.Player(id))], [.. ids[1..].Select(id => Stream(ids[0], id))]));
        Assert.AreEqual("east", lab.Manager.Current.Sessions.Single().HostId);
        Assert.AreEqual(1, lab.West.Stops);
        var east = lab.Status("east");
        Assert.AreEqual(9900L, east.Bandwidth.ReservedUploadKbps);
        Assert.AreEqual(100L, east.Bandwidth.ReservedDownloadKbps);
        var plan = lab.Publications.PlanSingleUpload(ids[0], "storm", ids[1..]);
        var branch = plan.Branches.Single();
        var split = lab.East.Instances.PlanForwarding(east.LeaseId!.Value, ids[0], branch.Targets)!;
        Assert.HasCount(99, split.Branches);
        foreach (var target in split.Branches)
            Assert.IsTrue(lab.Clients[target.NextHop].PlanForwarding("east", target.Targets).DeliverLocally);

        await lab.Apply(new(3, [lab.Player("p0"), lab.Player("p1")], [Stream("p0", "p1")]));
        Assert.AreEqual("west", lab.Manager.Current.Sessions.Single().HostId);
        Assert.AreEqual(2, lab.West.Starts);
        Assert.AreEqual(1, lab.East.Stops);
        Assert.IsNull(lab.Routes.GetRoute(new("p0", "p99", "storm")));
        await lab.Apply(new(4, [], []));
        Assert.IsTrue(lab.Manager.Inspect().All(s => s.Phase == ServerPhase.Dormant));
    }
}
