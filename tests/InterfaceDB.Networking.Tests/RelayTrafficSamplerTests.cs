// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net;
using System.Net.Sockets;
using InterfaceDB.Networking.P2P;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Bandwidth;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Routing;

[TestClass]
public sealed class RelayTrafficSamplerTests
{
    private static NetworkNode Relay => new("peer")
    {
        Relay = RelayRole.Peer,
        SpareDownloadKbps = 100_000,
        SpareUploadKbps = 100_000
    };

    [TestMethod]
    public async Task LoopbackRatesCountOnlyBytesConfirmedByTheOtherEnd()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var services = new ServiceCollection().AddInterfaceDbP2PNetworking().BuildServiceProvider();
        var monitor = services.GetRequiredService<IRelayBandwidthMonitor>();
        var session = monitor.RegisterMeasured(Relay, new ForwardingTable("peer"), new()
        {
            MinimumWindow = TimeSpan.FromTicks(1),
            MaximumAge = TimeSpan.FromSeconds(15),
            RecoveryWindows = 1
        });

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var player = new TcpClient();
        var accept = listener.AcceptTcpClientAsync(ct);
        await player.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var hub = await accept;
        var client = player.GetStream();
        var server = hub.GetStream();
        var sampler = new RelayTrafficSampler();
        var source = new byte[4096];
        var copy = new byte[4096];
        for (byte sequence = 1; sequence <= 8; ++sequence)
        {
            source[0] = sequence;
            await server.WriteAsync(source, ct);
            await client.ReadExactlyAsync(copy, ct);
            Assert.AreEqual(sequence, copy[0]);
            // The client confirms that chunk with a smaller response.
            await client.WriteAsync(copy.AsMemory(0, 1024), ct);
            await server.ReadExactlyAsync(copy.AsMemory(0, 1024), ct);
            Assert.AreEqual(sequence, copy[0]);
            sampler.AcknowledgeUpload(source.Length);
            sampler.ReceiveDownload(1024);
        }
        var window = sampler.Capture();
        Assert.AreEqual(32_768L, window.Upload.Bytes);
        Assert.AreEqual(8192L, window.Download.Bytes);
        Assert.IsTrue(monitor.Report(session, window));
        var status = monitor.Inspect(session)!;
        Assert.AreEqual(32_768L * 80_000 / window.Duration.Ticks, status.Upload.DeliveredKbps);
        Assert.AreEqual(8192L * 80_000 / window.Duration.Ticks, status.Download.DeliveredKbps);
        Assert.IsTrue(status.Upload.ForwardingKbps <= Relay.SpareUploadKbps);
    }

    [TestMethod]
    public async Task SamplerRunsIndependentlyAndStopsWhenThePeerIsReplaced()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var services = new ServiceCollection().AddInterfaceDbP2PNetworking().BuildServiceProvider();
        var monitor = services.GetRequiredService<IRelayBandwidthMonitor>();
        var session = monitor.RegisterMeasured(Relay, new ForwardingTable("peer"),
            new() { MinimumWindow = TimeSpan.FromMilliseconds(5), RecoveryWindows = 1 });
        var sampler = new RelayTrafficSampler();
        var interval = TimeSpan.FromMilliseconds(50);
        sampler.ReceiveDownload(10_000);
        sampler.AcknowledgeUpload(10_000);
        var run = sampler.RunAsync(monitor, session, interval, stop.Token,
            () => (new(QueueDelay: TimeSpan.FromMilliseconds(80)), default));
        try
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => sampler.RunAsync(monitor, session, interval, stop.Token));
            Assert.ThrowsExactly<InvalidOperationException>(() => sampler.Capture());
            while (monitor.Inspect(session)!.LastReport is null)
                await Task.Delay(5, stop.Token);
            Assert.IsTrue(monitor.Inspect(session)!.Upload.Congested);
            Assert.AreEqual(0L, monitor.Inspect(session)!.Upload.ForwardingKbps);
            var next = monitor.RegisterMeasured(Relay, new ForwardingTable("peer"));
            await run.WaitAsync(stop.Token);
            Assert.IsNull(monitor.Inspect(next)!.LastReport);
        }
        finally { stop.Cancel(); }

        using var cancel = new CancellationTokenSource();
        var fresh = monitor.RegisterMeasured(Relay, new ForwardingTable("peer"));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            sampler.RunAsync(monitor, fresh, interval, cancel.Token));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            sampler.RunAsync(monitor, fresh, fresh.MaximumAge, cancel.Token));
        var restarted = sampler.RunAsync(monitor, fresh, TimeSpan.FromMilliseconds(250), cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => restarted.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    public void ConcurrentAcknowledgementsAreCountedExactlyOnceAcrossWindows()
    {
        var clock = new ManualTime();
        var sampler = new RelayTrafficSampler(clock);
        Parallel.For(0, 10_000, i =>
        {
            sampler.AcknowledgeUpload(512);
            sampler.ReceiveDownload(256);
        });
        clock.Advance(TimeSpan.FromSeconds(1));
        var window = sampler.Capture();
        Assert.AreEqual(5_120_000L, window.Upload.Bytes);
        Assert.AreEqual(2_560_000L, window.Download.Bytes);
        clock.Advance(TimeSpan.FromSeconds(1));
        var empty = sampler.Capture();
        Assert.AreEqual(0L, empty.Upload.Bytes);
        Assert.AreEqual(0L, empty.Download.Bytes);
    }
}
