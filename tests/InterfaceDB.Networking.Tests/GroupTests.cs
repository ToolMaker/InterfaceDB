// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using InterfaceDB.Networking.P2P;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Groups;
using Microsoft.Extensions.DependencyInjection;
using static InterfaceDB.Development.Tests.Networking.Routing.RoutingLab;

namespace InterfaceDB.Development.Tests.Networking.Routing;

[TestClass]
public sealed class GroupTests
{
    private static readonly InteractionMember A = new("a", 0, 0);
    private static readonly InteractionMember B = new("b", 200, 0);
    private static readonly InteractionMember C = new("c", 500, 0);
    private static readonly ImmutableArray<LinkObservation> Links =
    [
        Link("a", "za", 10), Link("b", "za", 12), Link("c", "za", 330),
        Link("a", "eu", 300), Link("b", "eu", 350), Link("c", "eu", 10),
        Link("a", "middle", 180), Link("b", "middle", 180), Link("c", "middle", 180)
    ];

    [TestMethod]
    public void ScopedGroupingSettingsKeepPolicyInstancesInsideTheMatch()
    {
        using var lab = new RoutingLab(configure: services => services.AddScoped(_ => new GroupingOptions()));
        using var a = lab.Services.CreateScope();
        using var b = lab.Services.CreateScope();
        Assert.AreNotSame(a.ServiceProvider.GetRequiredService<IInteractionGrouper>(),
            b.ServiceProvider.GetRequiredService<IInteractionGrouper>());
        Assert.AreNotSame(a.ServiceProvider.GetRequiredService<IHostSelectionPolicy>(),
            b.ServiceProvider.GetRequiredService<IHostSelectionPolicy>());
    }

    [TestMethod]
    public async Task AnticipatesEncountersAndMovesStateOnceAcrossMergesSplitsAndDepartures()
    {
        using var lab = new RoutingLab();
        using var scope = lab.Services.CreateScope();
        var coordinator = scope.ServiceProvider.GetRequiredService<IGroupCoordinator>();
        var state = scope.ServiceProvider.GetRequiredService<ILocalGroupState>();
        // A and B enter the interaction radius half a second from now.
        var moving = B with { VelocityX = -200 };
        Assert.AreEqual(GroupUpdate.Applied, await coordinator.ReconcileAsync(new(1, [C, moving, A], Links)));
        var initial = coordinator.Current.Sessions;
        Assert.HasCount(2, initial);
        Assert.AreEqual("za", initial[0].HostId);
        Assert.AreEqual("eu", initial[1].HostId);
        var bytes = new byte[] { 1, 2, 3 };
        Assert.IsTrue(state.TryWrite(initial[0].Id, "a", 1, bytes));
        bytes[0] = 9;
        Assert.IsFalse(state.TryWrite(initial[0].Id, "a", 1, bytes));
        Assert.IsTrue(state.TryWrite(initial[1].Id, "c", 1, [42]));
        var others = new[] { B with { X = 75 }, C with { X = 150 } };
        // Transitive interaction produces one authority even though A and C remain 150 apart.
        Assert.AreEqual(GroupUpdate.Applied, await coordinator.ReconcileAsync(new(2, [A, .. others], Links)));
        var merged = coordinator.Current.Sessions.Single();
        Assert.AreEqual("middle", merged.HostId);
        Assert.AreEqual(TimeSpan.FromMilliseconds(180), merged.Delay.WorstRtt);
        Assert.AreEqual(TimeSpan.Zero, merged.Delay.Spread);
        Assert.IsTrue(state.TryRead(merged.Id, "a", out var value));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, value.ToArray());
        Assert.IsTrue(state.TryRead(merged.Id, "c", out value));
        Assert.AreEqual((byte)42, value[0]);
        Assert.IsFalse(state.TryWrite(initial[0].Id, "a", 2, [0]));
        Assert.IsFalse(state.TryRead(initial[0].Id, "a", out _));
        Assert.IsTrue(state.TryWrite(merged.Id, "a", 2, [4]));
        Assert.AreEqual(GroupUpdate.Applied, await coordinator.ReconcileAsync(new(3, [A, B, C], Links)));
        Assert.HasCount(3, coordinator.Current.Sessions);
        Assert.IsTrue(state.TryRead(coordinator.Current.Sessions[0].Id, "a", out value));
        Assert.AreEqual((byte)4, value[0]);
        Assert.AreEqual(GroupUpdate.Applied, await coordinator.ReconcileAsync(new(4, [A, moving], Links)));
        var final = coordinator.Current.Sessions.Single();
        Assert.AreEqual("za", final.HostId);
        Assert.AreEqual(TimeSpan.FromMilliseconds(11), final.Delay.MeanRtt);
        Assert.AreEqual(TimeSpan.FromMilliseconds(2), final.Delay.Spread);
        Assert.IsFalse(state.TryRead(final.Id, "c", out _));
        Assert.AreEqual(GroupUpdate.Applied, await coordinator.ReconcileAsync(new(5, [], [])));
        Assert.IsEmpty(coordinator.Current.Sessions);
        Assert.IsFalse(state.TryRead(final.Id, "a", out _));
    }

    [TestMethod]
    public async Task EqualPingToTheOldServerDoesNotImplyAClosePairOrAuthorizeAnUnmeasuredHost()
    {
        using var lab = new RoutingLab();
        using var scope = lab.Services.CreateScope();
        var coordinator = scope.ServiceProvider.GetRequiredService<IGroupCoordinator>();
        var together = B with { X = 5 };
        Assert.AreEqual(GroupUpdate.Applied, await coordinator.ReconcileAsync(new(1, [A, together],
            [Link("a", "old", 300), Link("b", "old", 300), Link("a", "near", 5)])));
        Assert.AreEqual("old", coordinator.Current.Sessions.Single().HostId);
        var current = coordinator.Current;
        var expired = Link("b", "near", 5) with { ValidUntil = lab.Clock.GetUtcNow() };
        Assert.AreEqual(GroupUpdate.Unmeasured, await coordinator.ReconcileAsync(
            new(3, [A, together], [Link("a", "near", 5), expired])));
        Assert.AreSame(current, coordinator.Current);
        Assert.AreEqual(GroupUpdate.Superseded, await coordinator.ReconcileAsync(new(2, [A, together], Links)));
        Assert.AreEqual(GroupUpdate.Applied, await coordinator.ReconcileAsync(new(3, [A, together], Links)));
        Assert.AreEqual("za", coordinator.Current.Sessions.Single().HostId);
    }

    [TestMethod]
    public async Task AvoidsOscillationButDoesNotWaitForAnUnavailableHost()
    {
        using var lab = new RoutingLab();
        using var scope = lab.Services.CreateScope();
        var coordinator = scope.ServiceProvider.GetRequiredService<IGroupCoordinator>();
        async Task<Guid> Place(long tick, int alternative)
        {
            Assert.AreEqual(GroupUpdate.Applied, await coordinator.ReconcileAsync(new(tick, [A],
                [Link("a", "old", 100), Link("a", "new", alternative)])));
            return coordinator.Current.Sessions.Single().Id;
        }
        var original = await Place(10, 200);
        Assert.AreEqual(original, await Place(11, 8));
        Assert.AreEqual(original, await Place(12, 97));
        var changed = await Place(13, 90);
        Assert.AreNotEqual(original, changed);
        Assert.AreEqual(GroupUpdate.Applied, await coordinator.ReconcileAsync(new(14, [A], [Link("a", "old", 100)])));
        Assert.AreEqual("old", coordinator.Current.Sessions.Single().HostId);
        Assert.AreEqual(GroupUpdate.Superseded, await coordinator.ReconcileAsync(new(14, [], [])));
    }

    [TestMethod]
    public async Task RejectedHandoverKeepsTheOldManagerAndMatchesAreIndependentScopes()
    {
        using var lab = new RoutingLab();
        using var first = lab.Services.CreateScope();
        using var second = lab.Services.CreateScope();
        var coordinator = first.ServiceProvider.GetRequiredService<IGroupCoordinator>();
        var state = first.ServiceProvider.GetRequiredService<ILocalGroupState>();
        var other = second.ServiceProvider.GetRequiredService<IGroupCoordinator>();
        Assert.AreSame(first.ServiceProvider.GetRequiredService<IInteractionGrouper>(),
            second.ServiceProvider.GetRequiredService<IInteractionGrouper>());
        Assert.AreSame(first.ServiceProvider.GetRequiredService<IHostSelectionPolicy>(),
            second.ServiceProvider.GetRequiredService<IHostSelectionPolicy>());
        Assert.AreNotSame(coordinator, other);
        Assert.AreNotSame(state, second.ServiceProvider.GetRequiredService<ILocalGroupState>());
        await coordinator.ReconcileAsync(new(1, [A], Links));
        var prior = coordinator.Current;
        Assert.IsTrue(state.TryWrite(prior.Sessions.Single().Id, "a", 4, [5]));
        Assert.AreEqual(GroupUpdate.Rejected, await coordinator.ReconcileAsync(new(3, [A, B], Links)));
        Assert.AreSame(prior, coordinator.Current);
        Assert.IsEmpty(other.Current.Sessions);
        Assert.AreEqual(GroupUpdate.Applied, await coordinator.ReconcileAsync(new(5, [A, B], Links)));
        Assert.IsTrue(state.TryRead(coordinator.Current.Sessions[0].Id, "a", out var value));
        Assert.AreEqual((byte)5, value[0]);
    }

    [TestMethod]
    public async Task RemoteHandoverCanRejectOrCancelBeforeChangingOwnership()
    {
        var host = new TestHandover();
        using var lab = new RoutingLab(configure: services => services.AddSingleton<IGroupHandover>(host));
        using var scope = lab.Services.CreateScope();
        var coordinator = scope.ServiceProvider.GetRequiredService<IGroupCoordinator>();
        Assert.IsNull(scope.ServiceProvider.GetService<ILocalGroupState>());
        Assert.AreEqual(GroupUpdate.Rejected, await coordinator.ReconcileAsync(new(1, [A], Links)));
        Assert.IsEmpty(coordinator.Current.Sessions);
        host.Allow = true;
        Assert.AreEqual(GroupUpdate.Applied, await coordinator.ReconcileAsync(new(1, [A], Links)));
        var prior = coordinator.Current;
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            coordinator.ReconcileAsync(new(2, [A, B], Links), cancel.Token).AsTask());
        Assert.AreSame(prior, coordinator.Current);
    }

    [TestMethod]
    public async Task PlacementCanUseTheRoutingControllersCurrentMeasurements()
    {
        using var lab = new RoutingLab();
        await lab.Refresh();
        using var scope = lab.Services.CreateScope();
        var coordinator = scope.ServiceProvider.GetRequiredService<IGroupCoordinator>();
        var observation = LinkObservation.FromRoute(lab.Status.Active!);
        Assert.AreEqual(GroupUpdate.Applied, await coordinator.ReconcileAsync(new(1, [A], [observation])));
        var assignment = coordinator.Current.Sessions.Single();
        Assert.AreEqual("b", assignment.HostId);
        Assert.AreEqual(lab.Status.Active!.Measurement.RoundTripTime, assignment.Delay.WorstRtt);
    }

    [TestMethod]
    public void HandlesThousandsOfSeparatedMembersAndRejectsMalformedFrames()
    {
        using var lab = new RoutingLab();
        using var scope = lab.Services.CreateScope();
        var planner = scope.ServiceProvider.GetRequiredService<IGroupPlanner>();
        var members = Enumerable.Range(0, 5000).Select(i => new InteractionMember($"node-{i}", i * 200, 0))
            .ToImmutableArray();
        var links = members.Select(m => Link(m.Id, "regional", 10)).ToImmutableArray();
        var plan = planner.Plan(new(1, members, links), GroupPlan.Empty);
        Assert.IsNotNull(plan);
        Assert.HasCount(5000, plan.Sessions);
        Assert.ThrowsExactly<ArgumentException>(() => planner.Plan(new(1, [A, A], Links), GroupPlan.Empty));
        Assert.ThrowsExactly<ArgumentException>(() =>
            planner.Plan(new(1, [A with { Y = double.NaN }], Links), GroupPlan.Empty));
    }

    [TestMethod]
    public void AverageAndWorstLatencyAreIndependentPlacementChoices()
    {
        var frame = new GroupFrame(1, [A, B with { X = 1 }, C with { X = 2 }], [
            Link("a", "even", 60), Link("b", "even", 60), Link("c", "even", 60),
            Link("a", "fast", 5), Link("b", "fast", 5), Link("c", "fast", 140)]);
        string Select(PlacementObjective objective)
        {
            using var services = new ServiceCollection().AddSingleton<TimeProvider>(new ManualTime())
                .AddInterfaceDbP2PNetworking(grouping: new() { Objective = objective })
                .BuildServiceProvider();
            using var scope = services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<IGroupPlanner>()
                .Plan(frame, GroupPlan.Empty)!.Sessions.Single().HostId;
        }
        Assert.AreEqual("even", Select(PlacementObjective.LowestWorstRtt));
        Assert.AreEqual("fast", Select(PlacementObjective.LowestMeanRtt));
    }

    private static LinkObservation Link(string member, string host, double ms) =>
        new(member, host, Reading(ms), DateTimeOffset.UnixEpoch.AddMinutes(1));

    private sealed class TestHandover : IGroupHandover
    {
        public bool Allow { get; set; }
        public GroupPlan Current { get; private set; } = GroupPlan.Empty;

        public ValueTask<bool> TryCommitAsync(GroupPlan expected, GroupPlan proposed, CancellationToken cancellationToken)
        {
            if (!Allow || expected != Current) return ValueTask.FromResult(false);
            Current = proposed;
            return ValueTask.FromResult(true);
        }
    }
}
