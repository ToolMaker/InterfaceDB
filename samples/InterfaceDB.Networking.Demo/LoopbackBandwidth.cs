// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using InterfaceDB.Networking.P2P;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Bandwidth;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Samples.Networking;

/// <summary>Opt-in, bounded, localhost-only measurement. The sender and acknowledgement
/// receiver share a process for demonstration. Route RTTs are still a scripted trace.</summary>
internal static class LoopbackBandwidth
{
    private const int Chunks = 8;
    private const int ChunkSize = 4096;
    private const int Windows = 9;
    private const int DelayedWindow = 5;

    public static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        using var peer = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        var accept = listener.AcceptTcpClientAsync(ct);
        await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var partner = await accept;
        listener.Stop();
        if (!Equals(partner.Client.RemoteEndPoint, peer.Client.LocalEndPoint))
            throw new IOException("Unexpected loopback participant.");
        partner.NoDelay = true;

        using var services = new ServiceCollection()
            .AddSingleton<IRouteProbe, TraceProbe>()
            .AddInterfaceDbP2PNetworking()
            .BuildServiceProvider();
        var topology = services.GetRequiredService<INetworkTopology>();
        var monitor = services.GetRequiredService<IRelayBandwidthMonitor>();
        var controller = services.GetRequiredService<IRouteController>();
        var routes = services.GetRequiredService<INetworkManager>();
        var flow = new NetworkFlow("sender", "receiver", "live");
        topology.Register(new("sender"), new ForwardingTable("sender"));
        topology.Register(new("receiver"), new ForwardingTable("receiver"));
        topology.Register(new("edge")
        {
            Relay = RelayRole.Infrastructure,
            SpareUploadKbps = 3000,
            SpareDownloadKbps = 3000
        }, new ForwardingTable("edge"));
        topology.Track(new(flow)
        {
            Policy = RoutingPolicies.RealTime,
            RequiredKbps = 100,
            AllowPeers = true,
            RequireRelay = true
        });
        var session = monitor.RegisterMeasured(new("peer")
        {
            Relay = RelayRole.Peer,
            SpareUploadKbps = 1000,
            SpareDownloadKbps = 1000
        }, new ForwardingTable("peer"), new() { LocalUploadKbps = 100, LocalDownloadKbps = 100 });

        Console.WriteLine("TCP loopback | measured payload rates, deliberate send queue at window 5, scripted route RTTs");
        Console.WriteLine("Window     ms    up kbps   down kbps   queued ms    relay up kbps   route");
        var sampler = new RelayTrafficSampler();
        for (var i = 1; i <= Windows; i++)
        {
            var window = await ExchangeAsync(peer.GetStream(), partner.GetStream(), sampler, i, ct);
            if (!monitor.Report(session, window))
                throw new InvalidOperationException("The sample arrived outside its measurement window.");
            // Skip the route sweep during the stall. The pressure report alone should move the flow.
            if (i != DelayedWindow) await controller.RefreshAsync(flow, ct);
            var status = monitor.Inspect(session)!;
            var next = routes.GetRoute(flow)?.NextHop ?? "unavailable";
            Console.WriteLine($"{i,6} {window.Duration.TotalMilliseconds,6:F0} {status.Upload.DeliveredKbps,10} " +
                $"{status.Download.DeliveredKbps,11} {window.Upload.Load.QueueDelay.TotalMilliseconds,11:F1} " +
                $"{status.Upload.ForwardingKbps,16}   {next}");
            if (i == DelayedWindow && (status.Upload.ForwardingKbps != 0 || next != "edge"))
                throw new InvalidOperationException("The queued relay kept forwarding.");
        }
        Console.WriteLine($"{Windows * Chunks * ChunkSize:N0} confirmed payload bytes in each direction.");
    }

    private static async Task<RelayTrafficWindow> ExchangeAsync(NetworkStream peer, NetworkStream partner,
        RelayTrafficSampler sampler, int window, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        var queue = TimeSpan.Zero;
        var payload = new byte[ChunkSize];
        var echo = new byte[ChunkSize];
        var receipt = new byte[1];
        for (var i = 0; i < Chunks; i++)
        {
            var sequence = (byte)((window - 1) * Chunks + i + 1);
            payload.AsSpan().Fill(sequence);
            await partner.WriteAsync(payload, ct);
            await peer.ReadExactlyAsync(echo, ct);
            sampler.ReceiveDownload(echo.Length);

            var enqueued = Stopwatch.GetTimestamp();
            if (window == DelayedWindow && i == 0) await Task.Delay(60, ct);
            var wait = Stopwatch.GetElapsedTime(enqueued);
            if (wait > queue) queue = wait;
            await peer.WriteAsync(echo, ct);
            await partner.ReadExactlyAsync(echo, ct);
            if (!payload.AsSpan().SequenceEqual(echo)) throw new IOException("Incorrect echo.");
            await partner.WriteAsync(echo.AsMemory(0, 1), ct);
            await peer.ReadExactlyAsync(receipt, ct);
            if (receipt[0] != sequence) throw new IOException("Incorrect receipt.");
            sampler.AcknowledgeUpload(payload.Length);

            // Pace a fixed amount of traffic. Do not try to saturate the connection.
            var remaining = TimeSpan.FromMilliseconds(250d * (i + 1) / Chunks) - Stopwatch.GetElapsedTime(start);
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining, ct);
        }
        return sampler.Capture(upload: new(QueueDelay: queue));
    }
}
