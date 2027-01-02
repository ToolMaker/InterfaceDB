// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using InterfaceDB.Networking.DynamicServers;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Groups;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.DynamicServers;

[TestClass]
public sealed class PlacementTests
{
    [TestMethod]
    public async Task OnlyApprovedServersAreHopsEvenWhenAControlLinkSuggestsAnotherPlayer()
    {
        await using var lab = new ServerLab();
        lab.West.Transform = sample => sample with
        {
            Links = sample.Links.Add(new("a", "b", ServerLab.Path(1), lab.Clock.GetUtcNow().AddSeconds(10)))
        };
        await lab.Apply(lab.Frame(1));
        Assert.IsNull(lab.Services.GetService<IGroupCoordinator>());
        Assert.IsNull(lab.Services.GetService<IGroupPlanner>());
        Assert.IsNull(lab.Routes.GetRoute(new("a", "b", "absent")));
        CollectionAssert.AreEqual(new[] { "a", "west", "b" }, lab.Routes.GetRoute(ServerLab.Flow)!.Nodes.ToArray());
        var conflict = new ServerFrame(2, [lab.Player("east")], []);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => lab.Step(conflict));
        Assert.AreEqual(1L, lab.Manager.Current.Tick);
        lab.West.Missing = lab.East.Missing = true;
        Assert.AreEqual(GroupUpdate.Unmeasured, await lab.Step(lab.Frame(3)));
        Assert.IsNull(lab.Routes.GetRoute(ServerLab.Flow));
        Assert.IsTrue(lab.Probes.All(r => !r.IsDirect && r.NextHop is "west" or "east"));
    }

    [TestMethod]
    public async Task AClientCannotBeReturnedByAnApprovedFactoryAsTheServer()
    {
        await using var lab = new ServerLab();
        var frame = lab.Frame(1);
        lab.West.MisconfiguredParticipant = frame.Players[0].Participant;
        await lab.Apply(frame);
        Assert.AreEqual("east", lab.Routes.GetRoute(ServerLab.Flow)!.NextHop);
        Assert.IsTrue(lab.Probes.All(route => route.NextHop != "west"));
        Assert.AreEqual(1, lab.West.Stops);
    }

    [TestMethod]
    public async Task RejectsUnknownEndpointsDuplicateFlowsAndNonPositiveRatesBeforeActivation()
    {
        await using var lab = new ServerLab();
        var frame = lab.Frame(1);
        var stream = frame.Streams[0];
        foreach (var bad in new[]
        {
            frame with { Players = [lab.Player("a")] },
            frame with { Players = [lab.Player("a"), lab.Player("a")] },
            frame with { Streams = [stream, stream] },
            frame with { Streams = [stream with { RequiredKbps = 0 }] }
        }) await Assert.ThrowsAsync<ArgumentException>(() => lab.Step(bad));
        Assert.AreEqual(0, lab.West.Starts + lab.East.Starts);
    }

    [TestMethod]
    public async Task FourRecipientsNeedOneInboundAndFourOutboundStreams()
    {
        await using var lab = new ServerLab();
        lab.West.Download = 100;
        lab.West.Upload = 400;
        string[] viewers = ["b", "c", "d", "e"];
        var players = viewers.Prepend("a").Select(id => lab.Player(id)).ToImmutableArray();
        var streams = viewers.Select(id => new ServerStream(new("a", id, "movement"), 100, true)).ToImmutableArray();
        var frame = new ServerFrame(1, players, streams);
        await lab.Apply(frame);
        var west = lab.Status("west");
        Assert.AreEqual(400L, west.Bandwidth.ReservedUploadKbps);
        Assert.AreEqual(100L, west.Bandwidth.ReservedDownloadKbps);
        var one = lab.Publications.PlanSingleUpload("a", "movement", viewers).Branches.Single();
        Assert.AreEqual("west", one.NextHop);
        var split = lab.West.Instances.PlanForwarding(west.LeaseId!.Value, "a", one.Targets)!;
        Assert.HasCount(4, split.Branches);
        foreach (var branch in split.Branches)
            Assert.IsTrue(lab.Clients[branch.NextHop].PlanForwarding("west", branch.Targets).DeliverLocally);
        await lab.Apply(frame with
        {
            Tick = 2,
            Streams = [.. streams.Select(s => s with { SharedPublication = false })]
        });
        Assert.AreEqual("east", lab.Routes.GetRoute(ServerLab.Flow)!.NextHop);
        Assert.AreEqual(400L, lab.Status("east").Bandwidth.ReservedDownloadKbps);
        Assert.ThrowsExactly<ArgumentException>(() => lab.Publications.PlanSingleUpload("a", "movement", viewers));
    }

    [TestMethod]
    public async Task SlowClientLinkDisqualifiesAnOtherwiseFastServer()
    {
        await using var lab = new ServerLab();
        lab.West.Paths["a"] = ServerLab.Path(1, 150);
        var frame = new ServerFrame(1, [lab.Player("a"), lab.Player("b"), lab.Player("c")],
            [new(ServerLab.Flow, 100), new(new("a", "c", "movement"), 100)]);
        await lab.Apply(frame);
        Assert.AreEqual("east", lab.Manager.Current.Sessions.Single().HostId);
        Assert.AreEqual(0, lab.West.Starts);
        Assert.AreEqual(1, lab.East.Starts);
    }

    [TestMethod]
    public async Task InteractionRangesMergeAndSplitWithoutLosingSnapshotsOrAcceptingRetiredWrites()
    {
        await using var lab = new ServerLab(options: new() { DrainTime = TimeSpan.Zero });
        lab.West.Paths["b"] = ServerLab.Path(150);
        lab.East.Paths["b"] = ServerLab.Path(10);
        var state = lab.Services.GetRequiredService<ILocalGroupState>();
        var separated = new ServerFrame(1, [lab.Player("a"), lab.Player("b", 25)], []);
        await lab.Apply(separated);
        var original = lab.Manager.Current.Sessions;
        Assert.HasCount(2, original);
        Assert.IsTrue(original.All(s => state.TryWrite(s.Id, s.Members.Single(), 1, [42])));
        var close = new ServerFrame(2, [lab.Player("a"), lab.Player("b", 25, -20)], []);
        await lab.Apply(close);
        var merged = lab.Manager.Current.Sessions.Single();
        Assert.AreEqual("east", merged.HostId);
        Assert.AreEqual(ServerPhase.Dormant, lab.Status("west").Phase);
        Assert.AreEqual(1, lab.West.Stops);
        foreach (var session in original)
        {
            var player = session.Members.Single();
            Assert.IsFalse(state.TryWrite(session.Id, player, 2, [1]));
            Assert.IsTrue(state.TryRead(merged.Id, player, out var bytes));
            Assert.AreEqual((byte)42, bytes.Single());
        }
        await lab.Apply(separated with { Tick = 3 });
        Assert.AreEqual(2, lab.West.Starts);
        Assert.HasCount(2, lab.Manager.Current.Sessions);
        Assert.AreEqual(1, lab.East.Starts);
        foreach (var session in lab.Manager.Current.Sessions)
            Assert.IsTrue(state.TryRead(session.Id, session.Members.Single(), out _));
    }

    [TestMethod]
    public async Task PlannerReconsidersTheClosestSiteWhenItsCapacityWouldStrandOtherGroups()
    {
        await using var lab = new ServerLab(grouping: new() { InteractionRadius = 1, RequiredKbpsPerMember = 100 });
        lab.West.Upload = lab.West.Download = 400;
        lab.East.Upload = lab.East.Download = 300;
        // All three groups have two choices. Putting the largest (three) on west would
        // leave one west slot and three east slots for two indivisible groups of two.
        var players = new[] { 0, 0, 0, 5, 5, 10, 10 }.Select((x, i) => lab.Player($"p{i}", x));
        await lab.Apply(new(1, [.. players], []));
        var sessions = lab.Manager.Current.Sessions;
        Assert.HasCount(3, sessions);
        Assert.AreEqual("east", sessions.Single(g => g.Members.Length == 3).HostId);
        Assert.AreEqual(400L, lab.Status("west").Bandwidth.ReservedUploadKbps);
        Assert.AreEqual(300L, lab.Status("east").Bandwidth.ReservedUploadKbps);
        Assert.AreEqual(1, lab.West.Starts);
        Assert.AreEqual(1, lab.East.Starts);
    }
}
