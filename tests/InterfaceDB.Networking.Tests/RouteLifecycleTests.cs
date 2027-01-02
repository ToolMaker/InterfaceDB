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
public sealed class RouteLifecycleTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task AcknowledgementMustIdentifyTheRightNodeVersionAndAttempt()
    {
        using var lab = new RoutingLab();
        foreach (var mismatch in new[] { "id", "version", "attempt" })
        {
            lab.Topology.Register(Relay(), new Participant((s, _) => ValueTask.FromResult(
                new RouteAcknowledgement(mismatch == "id" ? "not-r" : "r",
                    mismatch == "version" ? s.Route.Version + 1 : s.Route.Version,
                    mismatch == "attempt" ? Guid.NewGuid() : s.Ticket))));
            await lab.Refresh();
            Assert.IsTrue(lab.Active.IsDirect);
        }
        Assert.HasCount(3, lab.Probes);
        Assert.IsTrue(lab.Probes.All(r => r.IsDirect));
    }

    [TestMethod]
    public async Task LateProbeCannotReactivateRemovedOrReplacedParticipant()
    {
        using var lab = new RoutingLab(new() { RequiredImprovements = 1 });
        await lab.Refresh();
        var original = lab.Active;
        lab.Add("r", RelayRole.Infrastructure);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<PathMeasurement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Measure = (route, _) =>
        {
            if (route.IsDirect) return ValueTask.FromResult<PathMeasurement?>(Reading(50));
            started.TrySetResult();
            return new(release.Task);
        };
        var refresh = lab.Refresh();
        await started.Task.WaitAsync(Deadline);
        Assert.AreSame(original, lab.Active);
        await lab.Controller.RefreshAsync(lab.Flow);
        Assert.HasCount(3, lab.Probes);
        lab.Topology.RemoveNode("r");
        lab.Topology.Register(Relay(), new ForwardingTable("r", clock: lab.Clock));
        release.SetResult(Reading(2));
        await refresh.WaitAsync(Deadline);
        Assert.AreSame(original, lab.Active);
        Assert.IsNull(lab.Status.Fallback);
        lab.Measure = null;
        await lab.Refresh();
        Assert.AreEqual("r", lab.Active.NextHop);
    }

    [TestMethod]
    public async Task SupersededSubscriptionNeverInheritsOldMeasurements()
    {
        using var lab = new RoutingLab();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<PathMeasurement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Measure = (_, _) => { started.TrySetResult(); return new(release.Task); };
        var refresh = lab.Refresh();
        await started.Task.WaitAsync(Deadline);
        lab.Topology.Untrack(lab.Flow);
        lab.Topology.Track(new(lab.Flow));
        release.SetResult(Reading(4));
        await refresh.WaitAsync(Deadline);
        Assert.IsNull(lab.Manager.GetRoute(lab.Flow));
    }

    [TestMethod]
    public async Task FailureDuringValidationCannotBeUndoneByALateCommit()
    {
        using var lab = new RoutingLab();
        lab.Add("r", RelayRole.Infrastructure);
        await lab.Refresh();
        var selected = lab.Active;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<PathMeasurement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Measure = (route, _) =>
        {
            if (route.IsDirect) return ValueTask.FromResult<PathMeasurement?>(Reading(50));
            started.TrySetResult();
            return new(release.Task);
        };
        var refresh = lab.Refresh();
        await started.Task.WaitAsync(Deadline);
        Assert.IsTrue(lab.Controller.ReportFailure(lab.Flow, selected.Version));
        release.SetResult(Reading(2));
        await refresh.WaitAsync(Deadline);
        Assert.IsTrue(lab.Active.IsDirect);
    }

    [TestMethod]
    public async Task MissingAckTimesOutEvenIfTheParticipantIgnoresCancellation()
    {
        using var lab = new RoutingLab(new() { ProbeTimeout = TimeSpan.FromMilliseconds(120) });
        var missing = new TaskCompletionSource<RouteAcknowledgement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Topology.Register(Relay(), new Participant((_, _) => new(missing.Task)));
        try { await lab.Refresh().WaitAsync(Deadline); }
        finally { missing.TrySetCanceled(); }
        Assert.IsTrue(lab.Active.IsDirect);
        Assert.HasCount(1, lab.Probes);
    }

    [TestMethod]
    public async Task CancellingTheLoopDoesNotCommitPartialResultsOrLeaveTheFlowBusy()
    {
        using var lab = new RoutingLab();
        await lab.Refresh();
        var original = lab.Active;
        using var stop = new CancellationTokenSource();
        var testing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Measure = async (_, ct) =>
        {
            testing.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        };
        var controller = lab.Controller.RunAsync(stop.Token);
        await testing.Task.WaitAsync(Deadline);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => lab.Controller.RunAsync(stop.Token));
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => controller.WaitAsync(Deadline));
        Assert.AreSame(original, lab.Active);
        lab.Measure = null;
        lab.Add("r", RelayRole.Infrastructure);
        await lab.Refresh();
        Assert.AreEqual(1, lab.Status.ConsecutiveImprovements);
    }

    [TestMethod]
    public async Task DiscoveryRejectsLoopsAndIneligibleHopsAndCanStageMultipleRelays()
    {
        using var lab = new RoutingLab(configure: services =>
            services.AddSingleton<IPathDiscovery, PathDiscovery>());
        lab.Add("r", RelayRole.Infrastructure);
        lab.Add("s", RelayRole.Infrastructure);
        lab.Add("peer", RelayRole.Peer);
        await lab.Refresh();
        Assert.HasCount(2, lab.Probes);
        CollectionAssert.AreEqual(new[] { "a", "r", "s", "b" }, lab.Active.Nodes.ToArray());
        Assert.IsTrue(lab.Tables["r"].TryForward(lab.Flow, lab.Active.Version, "a", out var next));
        Assert.AreEqual("s", next);
        Assert.IsTrue(lab.Tables["s"].TryForward(lab.Flow, lab.Active.Version, "r", out next));
        Assert.AreEqual("b", next);
        lab.Topology.RemoveNode("s");
        Assert.IsTrue(lab.Active.IsDirect);
    }

    [TestMethod]
    public async Task ProbeRotationReachesDistantAlternativesAndStaysBounded()
    {
        using var lab = new RoutingLab(new() { MaximumPathsPerRefresh = 4 });
        lab.Add("a", region: "ZA");
        lab.Add("b", region: "ZA");
        for (var i = 0; i < 8; i++)
            lab.Add($"near{i}", RelayRole.Infrastructure, region: "ZA");
        lab.Add("far", RelayRole.Infrastructure, region: "UK");
        lab.Sample = route => Reading(route.NextHop == "far" ? 2 : 50);
        for (var i = 0; i < 14; i++)
        {
            lab.Probes.Clear();
            await lab.Refresh();
            Assert.IsTrue(lab.Probes.Count <= 4);
            if (i == 0) Assert.IsFalse(lab.Probes.Any(r => r.NextHop == "far"));
        }
        Assert.AreEqual("far", lab.Active.NextHop);
    }

    [TestMethod]
    public async Task ForwardingTableBoundsMemoryAndPreventsVersionRebinding()
    {
        var clock = new ManualTime();
        var table = new ForwardingTable("a", 1, clock);
        var flow = new NetworkFlow("a", "b", "s");
        RouteStage Stage(long version, params string[] hops) =>
            new(new(flow, version, hops), Guid.NewGuid(), clock.GetUtcNow().AddSeconds(3));
        await table.StageAsync(Stage(1));
        clock.Advance(TimeSpan.FromSeconds(2));
        await table.StageAsync(Stage(1));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => table.StageAsync(Stage(1, "r")).AsTask());
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.IsTrue(table.TryForward(flow, 1, null, out _));
        await Assert.ThrowsExactlyAsync<IOException>(() => table.StageAsync(Stage(2)).AsTask());
        clock.Advance(TimeSpan.FromSeconds(1));
        await table.StageAsync(Stage(2));
        Assert.IsFalse(table.TryForward(flow, 1, null, out _));
    }

    [TestMethod]
    public async Task ASlowBatchProbeDoesNotDelayTheNextInteractiveSweep()
    {
        using var lab = new RoutingLab(new()
        {
            MaximumParallelFlows = 2,
            RefreshInterval = TimeSpan.FromMilliseconds(25),
            ProbeTimeout = TimeSpan.FromSeconds(6)
        });
        var batch = new NetworkFlow("a", "b", "batch");
        lab.Topology.Track(new(batch) { Policy = RoutingPolicies.Batch });
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var liveCount = 0;
        lab.Measure = async (route, ct) =>
        {
            if (route.Flow == batch)
            {
                waiting.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            else if (waiting.Task.IsCompleted && Interlocked.Increment(ref liveCount) >= 2)
                refreshed.TrySetResult();
            return Reading(40);
        };
        using var stop = new CancellationTokenSource();
        var run = lab.Controller.RunAsync(stop.Token);
        try
        {
            await refreshed.Task.WaitAsync(Deadline);
            Assert.IsNotNull(lab.Manager.GetRoute(lab.Flow));
            Assert.IsNull(lab.Manager.GetRoute(batch));
        }
        finally
        {
            stop.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => run.WaitAsync(Deadline));
        }
    }

    private static NetworkNode Relay() =>
        new("r") { Relay = RelayRole.Infrastructure, SpareDownloadKbps = 1000, SpareUploadKbps = 1000 };

    private sealed class Participant(Func<RouteStage, CancellationToken, ValueTask<RouteAcknowledgement>> apply)
        : IRouteParticipant
    {
        public ValueTask<RouteAcknowledgement> StageAsync(RouteStage stage, CancellationToken token) => apply(stage, token);
    }

    private sealed class PathDiscovery : IPathDiscovery
    {
        public IEnumerable<ImmutableArray<string>> Discover(RouteRequest request, NetworkNode source,
            NetworkNode destination, IReadOnlyList<NetworkNode> relays) =>
            [default, ["a"], ["r", "r"], ["peer"], ["r", "absent"], ["r", "s"]];
    }
}
