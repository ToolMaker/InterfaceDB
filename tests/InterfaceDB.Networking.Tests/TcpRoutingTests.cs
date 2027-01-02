// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net;
using System.Net.Sockets;
using InterfaceDB.Development.Samples.Networking;
using InterfaceDB.Development.Tests.Networking.Tcp;
using InterfaceDB.Networking.P2P;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Routing;

[TestClass]
public sealed class TcpRoutingTests
{
    private static readonly NetworkFlow Flow = new("client", "store", "objects");

    [TestMethod]
    public async Task AuthenticatedPingTestsTheRelayAndExistingConnectionsFinishWithoutReplayingWrites()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var certs = new TestCertificates();
        await using var backend = new TestStore();
        await using var health = new TestStore();
        await using var directHealth = new TestStore();
        await using var host = await TcpStoreHost.StartAsync(new()
        {
            ListenEndPoint = new(IPAddress.Loopback, 0),
            ServerCertificate = certs.Server,
            Stores = [new("data", Manifest, backend), new("probe-direct", Manifest, directHealth),
                new("probe-relay", Manifest, health)],
            ClientCertificateValidation = certs.ValidateClient,
            AuthorizeClient = (cert, alias) => cert.Thumbprint == certs.Client.Thumbprint &&
                alias is "data" or "probe-direct" or "probe-relay"
        }, ct);
        await using var relay = new LoopbackRelay(host.LocalEndPoint);
        var endpoints = new Dictionary<string, DnsEndPoint> { ["relay"] = new("127.0.0.1", relay.Port) };
        var binding = new TcpRouteBinding(Flow, endpoints);
        endpoints.Clear();
        var options = Options(certs, host.LocalEndPoint.Port) with { Routing = binding };
        var directAvailable = false;
        TcpStoreClientOptions Health(NetworkRoute r) =>
            options with { StoreAlias = r.IsDirect ? "probe-direct" : "probe-relay" };
        using var services = new ServiceCollection()
            .AddSingleton<IRouteProbe>(new TcpStoreProbe(Health, r => r.IsDirect && !directAvailable ? 0 : 1000))
            .AddInterfaceDbP2PNetworking(new()
            {
                ProbeTimeout = TimeSpan.FromSeconds(6)
            }).BuildServiceProvider();
        var manager = services.GetRequiredService<INetworkManager>();
        var topology = services.GetRequiredService<INetworkTopology>();
        var controller = services.GetRequiredService<IRouteController>();
        topology.Register(new("client"), new ForwardingTable("client"));
        topology.Register(new("store"), new ForwardingTable("store"));
        topology.Register(new("relay")
        {
            Relay = RelayRole.Infrastructure,
            SpareDownloadKbps = 1000,
            SpareUploadKbps = 1000
        }, new ForwardingTable("relay"));
        topology.Track(new(Flow));
        await controller.RefreshAsync(Flow, ct);
        Assert.AreEqual("relay", manager.GetRoute(Flow)?.NextHop);
        Assert.AreEqual(3, health.Pings);
        Assert.AreEqual(0, backend.Pings);
        Assert.AreEqual(0, backend.Writes);
        Assert.AreEqual(1, relay.Connections);

        // The certificate names localhost only. The relay is addressed by IP.
        var routed = options with { Routing = binding with { Manager = manager } };
        await using var existing = await TcpEncodedEnvelopeStore.ConnectAsync(routed, ct);
        Assert.AreEqual(2, relay.Connections);
        topology.RemoveNode("relay");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => TcpEncodedEnvelopeStore.ConnectAsync(routed, ct).AsTask());
        directAvailable = true;
        await controller.RefreshAsync(Flow, ct);
        Assert.IsTrue(manager.GetRoute(Flow)!.IsDirect);
        await existing.ExecuteAsync(new() { Command = EncodedStoreCommand.Put, Key = "one", Payload = [1] }, ct);
        await existing.DisposeAsync();
        await using var direct = await ConnectAfterReleaseAsync(routed, ct);
        await direct.ExecuteAsync(new() { Command = EncodedStoreCommand.Ping }, ct);
        Assert.AreEqual(2, relay.Connections);
        Assert.AreEqual(1, backend.Writes);
        Assert.AreEqual(1, backend.Pings);
        Assert.AreEqual(3, health.Pings);
        Assert.AreEqual(3, directHealth.Pings);
        Assert.AreEqual(0, directHealth.Writes);
        Assert.AreEqual(0, health.Writes);
    }

    [TestMethod]
    public async Task UnsupportedOrUnmanagedRouteFailsBeforeAnyConnectionAttempt()
    {
        using var certs = new TestCertificates();
        var options = Options(certs, 1);
        var binding = new TcpRouteBinding(Flow,
            new Dictionary<string, DnsEndPoint> { ["r"] = new("127.0.0.1", 1) });
        var other = new NetworkFlow("client", "store", "other");
        NetworkRoute?[] invalid = [null, new(Flow, 1, ["unexpected"]), new(other, 1), new(Flow, 2, ["r", "z"])];
        foreach (var route in invalid)
        {
            if (route != null) Assert.IsFalse(binding.Supports(route));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => TcpEncodedEnvelopeStore
                .ConnectAsync(options with { Routing = binding with { Manager = new Fixed(route) } }).AsTask());
        }
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            TcpEncodedEnvelopeStore.ConnectAsync(options with { Routing = binding }).AsTask());
    }

    // InterfaceDB grants one data session per alias. Wait only for lease release, never retry a command.
    private static async Task<TcpEncodedEnvelopeStore> ConnectAfterReleaseAsync(TcpStoreClientOptions options,
        CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return await TcpEncodedEnvelopeStore.ConnectAsync(options, ct); }
            catch (RemoteStoreException ex) when (ex.Code == RemoteErrorCode.Busy) { await Task.Delay(20, ct); }
        }
    }

    private sealed class Fixed(NetworkRoute? route) : INetworkManager
    {
        public NetworkRoute? GetRoute(NetworkFlow flow) => route;
    }

    private static TcpStoreClientOptions Options(TestCertificates certs, int port) => new()
    {
        Host = "localhost",
        Port = port,
        StoreAlias = "data",
        Manifest = Manifest,
        ClientCertificate = certs.Client,
        ServerCertificateValidation = certs.ValidateServer
    };

    private static readonly CompatibilityManifest Manifest = new()
    {
        ApiVersion = "1",
        StorageEngine = "SegmentCore",
        StorageFormat = "1.0",
        EnvelopeFormat = "IDB6-or-IDBE",
        ContractIdentity = "network",
        ContractVersion = "1.0",
        ContractSchemaHash = "schema",
        ImplementationManifestHash = "types",
        IndexDefinitionHash = "indexes"
    };

    private sealed class TestStore : IEncodedEnvelopeStore
    {
        public int Pings;
        public int Writes;
        public EncodedStoreCapabilities Capabilities => EncodedStoreCapabilities.All;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken ct)
        {
            if (request.Command == EncodedStoreCommand.Ping)
            {
                Interlocked.Increment(ref Pings);
                return ValueTask.FromResult(new EncodedStoreResponse());
            }
            if (request.Command != EncodedStoreCommand.Put) throw new NotSupportedException();
            Interlocked.Increment(ref Writes);
            return ValueTask.FromResult(new EncodedStoreResponse { AffectedCount = 1 });
        }
    }

    // Only a fixed test destination is reachable, and TLS remains end to end.
    private sealed class LoopbackRelay : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _connections = [];
        private readonly Task _accept;
        private int _accepted;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Connections => Volatile.Read(ref _accepted);

        public LoopbackRelay(IPEndPoint target)
        {
            _listener.Start();
            _accept = AcceptAsync(target, _stop.Token);
        }

        private async Task AcceptAsync(IPEndPoint target, CancellationToken ct)
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(ct);
                    Interlocked.Increment(ref _accepted);
                    _connections.Add(CopyAsync(client, target, ct));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        private static async Task CopyAsync(TcpClient client, IPEndPoint target, CancellationToken ct)
        {
            using var inbound = client;
            using var outgoing = new TcpClient();
            using var pair = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                await outgoing.ConnectAsync(target, ct);
                var send = inbound.GetStream().CopyToAsync(outgoing.GetStream(), pair.Token);
                var receive = outgoing.GetStream().CopyToAsync(inbound.GetStream(), pair.Token);
                await Task.WhenAny(send, receive);
                pair.Cancel();
                await Task.WhenAll(send, receive);
            }
            catch (OperationCanceledException) when (pair.IsCancellationRequested) { }
            catch (IOException) when (pair.IsCancellationRequested) { }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _accept;
            _listener.Stop();
            await Task.WhenAll(_connections);
            _stop.Dispose();
        }
    }
}
