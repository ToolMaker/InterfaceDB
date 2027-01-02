// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using InterfaceDB.Networking.DynamicServers;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Bandwidth;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.DynamicServers;

[TestClass]
public sealed class MonitoringTests
{
    private sealed class Frames(ServerLab lab) : IServerFrameSource
    {
        public readonly TaskCompletionSource Fourth = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _tick;
        public async ValueTask<ServerFrame> ReadAsync(CancellationToken cancellationToken)
        {
            if (_tick == 3)
            {
                Fourth.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            lab.Clock.Advance();
            if (_tick == 2) lab.West.LoadDown = new(LossFraction: 0.1);
            return lab.Frame(++_tick);
        }
    }

    [TestMethod]
    public async Task MainLoopMonitorsDormantSitesAndMovesPlayersWithoutManualUpdates()
    {
        await using var lab = new ServerLab(options: new() { PollInterval = TimeSpan.FromMilliseconds(20) });
        var frames = new Frames(lab);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var run = lab.Manager.RunAsync(frames, stop.Token);
        try
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => lab.Manager.RunAsync(frames, stop.Token));
            await frames.Fourth.Task.WaitAsync(stop.Token);
            Assert.AreEqual(3L, lab.Manager.Current.Tick);
            Assert.AreEqual("east", lab.Routes.GetRoute(ServerLab.Flow)!.NextHop);
            Assert.AreEqual(3, lab.East.Samples);
            Assert.AreEqual(1, lab.East.Starts);
            Assert.AreEqual(1, lab.West.Starts);
        }
        finally { stop.Cancel(); }
        await Assert.ThrowsAsync<OperationCanceledException>(() => run);
    }

    private sealed class NoPlayers : IServerLinkSource
    {
        public ValueTask<ImmutableArray<LinkObservation>> ReadAsync(ImmutableArray<string> players,
            CancellationToken cancellationToken) => ValueTask.FromResult(ImmutableArray<LinkObservation>.Empty);
    }

    [TestMethod]
    public async Task AgentSamplesBetweenPollsAndRetainsQueueSpikesUntilTheManagerReadsThem()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var counters = new RelayTrafficSampler();
        var agent = new SampledServerTelemetry(counters, new NoPlayers());
        Assert.IsNull(await agent.ObserveAsync([], stop.Token));
        var polls = 0;
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = agent.RunAsync(TimeSpan.FromMilliseconds(20), stop.Token, () =>
        {
            counters.AcknowledgeUpload(10_000);
            counters.ReceiveDownload(20_000);
            polls++;
            if (polls == 4) read.TrySetResult();
            return (new(QueueDelay: TimeSpan.FromMilliseconds(polls == 1 ? 55 : 1)),
                new(LossFraction: polls == 2 ? 0.1 : 0));
        });
        try
        {
            await read.Task.WaitAsync(stop.Token);
            var sample = await agent.ObserveAsync([], stop.Token);
            Assert.IsNotNull(sample);
            Assert.AreEqual(TimeSpan.FromMilliseconds(55), sample.Traffic.Upload.Load.QueueDelay);
            Assert.AreEqual(0.1, sample.Traffic.Download.Load.LossFraction);
            Assert.AreEqual(10_000L, sample.Traffic.Upload.Bytes);
            Assert.AreEqual(20_000L, sample.Traffic.Download.Bytes);
            ServerSample? next;
            do
            {
                await Task.Delay(5, stop.Token);
                next = await agent.ObserveAsync([], stop.Token);
            } while (next?.Traffic.EndedAt <= sample.Traffic.EndedAt);
            Assert.AreEqual(TimeSpan.FromMilliseconds(1), next!.Traffic.Upload.Load.QueueDelay);
            Assert.AreEqual(0d, next.Traffic.Download.Load.LossFraction);
        }
        finally { stop.Cancel(); }
        await Assert.ThrowsAsync<OperationCanceledException>(() => run);
    }

    [TestMethod]
    public void MissingAndDuplicateSitesFailBeforeAPlayerCanHost()
    {
        using var empty = new ServiceCollection().AddInterfaceDbDynamicServers().BuildServiceProvider();
        Assert.ThrowsExactly<InvalidOperationException>(() => empty.GetRequiredService<IDynamicServerManager>());
        var site = new TestSite(new ManualClock(), "only", 10, 1);
        using var duplicate = new ServiceCollection().AddSingleton<IServerShell>(site)
            .AddSingleton<IServerShell>(site).AddInterfaceDbDynamicServers().BuildServiceProvider();
        Assert.ThrowsExactly<ArgumentException>(() => duplicate.GetRequiredService<IDynamicServerManager>());
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new ServiceCollection().AddInterfaceDbDynamicServers(
            new() { MaximumParallelProbes = 0 }));
    }
}
