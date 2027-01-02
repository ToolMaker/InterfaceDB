// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.P2P;
using InterfaceDB.Networking.Routing;
using Microsoft.Extensions.DependencyInjection;
using static InterfaceDB.Development.Tests.Networking.Routing.RoutingLab;

namespace InterfaceDB.Development.Tests.Networking.Routing;

[TestClass]
public sealed class MeasuredPathTests
{
    [TestMethod]
    public async Task MeasuredLinksSuggestAPathButOnlyAnEndToEndResultCanSelectIt()
    {
        var links = new Links();
        using var lab = new RoutingLab(configure: services => services.AddSingleton<ILinkObservationSource>(links));
        lab.Add("edge1", RelayRole.Infrastructure);
        lab.Add("edge2", RelayRole.Infrastructure);
        lab.Add("private", RelayRole.Peer);
        links.Snapshot = [
            Link("a", "b", 1), Link("a", "private", 1), Link("private", "b", 1),
            Link("a", "edge1", 3), Link("edge1", "b", 75), Link("edge1", "edge2", 5),
            Link("edge2", "edge1", 1), Link("edge2", "b", 9)];
        // Sum of component delays is 17 ms, but the actual staged path initially takes 120 ms.
        lab.Sample = r => Reading(r.Nodes.Length == 4 ? 120 : r.IsDirect ? 50 : 65);
        await lab.Refresh();
        Assert.IsTrue(lab.Probes.Any(r => r.Nodes.SequenceEqual(["a", "edge1", "edge2", "b"])));
        Assert.IsFalse(lab.Probes.Any(r => r.Nodes.Contains("private")));
        Assert.IsTrue(lab.Active.IsDirect);
        lab.Sample = r => Reading(r.Nodes.Length == 4 ? 22 : r.IsDirect ? 50 : 65);
        await lab.Refresh();
        Assert.IsTrue(lab.Active.IsDirect);
        await lab.Refresh();
        var selected = lab.Active;
        CollectionAssert.AreEqual(new[] { "a", "edge1", "edge2", "b" }, selected.Nodes.ToArray());
        Assert.AreEqual(TimeSpan.FromMilliseconds(22), lab.Status.Active!.Measurement.RoundTripTime);
        lab.Clock.Advance(TimeSpan.FromSeconds(11));
        lab.Probes.Clear();
        await lab.Refresh();
        Assert.IsTrue(lab.Probes.Any(p => p.Version == selected.Version));
        Assert.AreSame(selected, lab.Active);
        lab.Topology.RemoveNode("edge1");
        Assert.IsTrue(lab.Active.IsDirect);
    }

    [TestMethod]
    public async Task DirectionExpiryAndCapacityAreEnforcedBeforeProbing()
    {
        var links = new Links();
        using var lab = new RoutingLab(configure: services => services.AddSingleton<ILinkObservationSource>(links));
        lab.Add("edge1", RelayRole.Infrastructure);
        lab.Add("edge2", RelayRole.Infrastructure);
        lab.Topology.Track(new(lab.Flow) { RequiredKbps = 50 });
        foreach (var middle in new[]
        {
            Link("edge2", "edge1", 5),
            Link("edge1", "edge2", 5) with { Path = Reading(5, 49) },
            Link("edge1", "edge2", 5) with { ValidUntil = lab.Clock.GetUtcNow() }
        })
        {
            links.Snapshot = [Link("a", "edge1", 3), middle, Link("edge2", "b", 9)];
            await lab.Refresh();
            Assert.IsFalse(lab.Probes.Any(r => r.Nodes.Length > 3));
        }
    }

    private static LinkObservation Link(string a, string b, double ms) =>
        new(a, b, Reading(ms), DateTimeOffset.UnixEpoch.AddSeconds(10));

    private sealed class Links : ILinkObservationSource
    {
        public LinkObservation[] Snapshot { get; set; } = [];
        public IEnumerable<LinkObservation> Read(RouteRequest request) => Snapshot;
    }
}
