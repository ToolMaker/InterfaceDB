// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

[TestClass]
public sealed class TcpTransportTests
{
    private const string Alias = "test-store";
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(15);
    private TestCertificates _certificates = null!;
    private string _path = null!;
    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Initialize()
    {
        _certificates = new();
        _path = Path.Combine(Path.GetTempPath(), "InterfaceDB.Transport.TlsTests", Guid.NewGuid().ToString("N"));
    }

    [TestCleanup]
    public void Cleanup()
    {
        _certificates.Dispose();
        if (Directory.Exists(_path)) Directory.Delete(_path, recursive: true);
    }

    [TestMethod]
    public async Task MutualTlsOpaqueWritesAndAtomicBatchSurviveSegmentCoreReopen()
    {
        await using (var backend = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path))
        await using (var host = await TcpStoreHost.StartAsync(HostOptions(backend)))
        await using (var client = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host)))
        {
            await client.PutAsync("opaque", [0xc1, 0xff, 0x80, 0]);
            CollectionAssert.AreEqual(new byte[] { 0xc1, 0xff, 0x80, 0 }, await client.GetAsync("opaque"));
            await client.PutAsync("empty", []);
            Assert.HasCount(0, (await client.GetAsync("empty"))!);
            Assert.IsNull(await client.GetAsync("missing"));
            await client.ApplyBatchAsync([new("opaque", null), new("a", [1]), new("b", [2])]);
            Assert.IsNull(await client.GetAsync("opaque"));
            var page = await client.EnumerateAsync(2);
            CollectionAssert.AreEqual(new[] { "a", "b" }, page.Records!.Select(r => r.Key).ToArray());
            Assert.AreEqual("b", page.NextAfterKey);
            await client.ExecuteAsync(new() { Command = EncodedStoreCommand.Checkpoint });
        }
        await using var reopened = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path);
        Assert.IsNull(await reopened.GetAsync("opaque"));
        CollectionAssert.AreEqual(new byte[] { 1 }, await reopened.GetAsync("a"));
        CollectionAssert.AreEqual(new byte[] { 2 }, await reopened.GetAsync("b"));
        Assert.HasCount(0, (await reopened.GetAsync("empty"))!);
    }

    [TestMethod]
    [DataRow(3072, true)]
    [DataRow(4096, false)]
    public async Task SmallerNegotiatedFrameChecksActualSizeOfLongKeys(int keySize, bool fitsWithCursor)
    {
        var limits = new TransportLimits { MaximumKeyBytes = 4096 };
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path, limits);
        var payload = new byte[8192];
        var keys = new[] { new string('a', keySize), new string('b', keySize) };
        foreach (var key in keys) await store.PutAsync(key, payload);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Limits = limits });
        await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host) with
        {
            Limits = limits with { MaximumFrameBytes = 16384, MaximumPayloadBytes = payload.Length }
        });
        if (fitsWithCursor)
        {
            var first = await client.EnumerateAsync(1);
            Assert.AreEqual(keys[0], first.NextAfterKey);
            Assert.AreEqual(keys[0], first.Records!.Single().Key);
            CollectionAssert.AreEqual(payload, first.Records!.Single().Payload);
        }
        else
        {
            var refusal = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await client.EnumerateAsync(1));
            Assert.AreEqual(RemoteErrorCode.LimitExceeded, refusal.Code);
        }
        // The final record doesn't need space for another copy of its key.
        var last = await client.EnumerateAsync(1, keys[0]);
        Assert.IsNull(last.NextAfterKey);
        Assert.AreEqual(keys[1], last.Records!.Single().Key);
        CollectionAssert.AreEqual(payload, last.Records!.Single().Payload);
    }

    [TestMethod]
    public async Task SmallerNegotiatedFrameLimitsOnlyItsOwnEnumerationPages()
    {
        await using var backend = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path);
        var records = Enumerable.Range(0, 32).Select(i => new EncodedMutation($"item-{i:D2}",
            Enumerable.Repeat((byte)i, 4200).ToArray())).ToArray();
        await backend.ApplyBatchAsync(records);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend));
        await using (var client = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host) with
        {
            Limits = new() { MaximumFrameBytes = 16384, MaximumPayloadBytes = 8192 }
        }))
        {
            string? cursor = null;
            int count = 0;
            do
            {
                var page = await client.EnumerateAsync(128, cursor);
                Assert.IsTrue(page.Records!.Length is > 0 and <= 3);
                foreach (var row in page.Records)
                {
                    Assert.AreEqual(records[count].Key, row.Key);
                    CollectionAssert.AreEqual(records[count++].Payload, row.Payload);
                }
                cursor = page.NextAfterKey;
                if (cursor is not null) Assert.AreEqual(page.Records[^1].Key, cursor);
            } while (cursor is not null);
            Assert.AreEqual(records.Length, count);
        }
        await using var normal = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host));
        var all = await normal.EnumerateAsync(128);
        Assert.HasCount(records.Length, all.Records!);
        Assert.IsNull(all.NextAfterKey);
    }

    [TestMethod]
    public async Task DescribeContractReturnsTheActiveSchemaWithoutAcquiringAStoreSession()
    {
        var backend = new CountingStore();
        var manifest = Manifest();
        var provider = new TestDescriptorProvider(ExampleDescriptor(manifest));
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend) with
        {
            Stores = [new(Alias, manifest, backend) { ContractDescriptorProvider = provider }]
        });
        var options = ClientOptions(host);
        await using var ordinarySession = await TcpEncodedEnvelopeStore.ConnectAsync(options);
        var oldManifest = manifest with { ContractVersion = "0.9" };

        var description = await TcpEncodedEnvelopeStore.DescribeContractAsync(options with { Manifest = oldManifest });
        Assert.AreEqual(manifest, description.Manifest);
        Assert.AreEqual(provider.Descriptor, description.Descriptor);
        using var schema = System.Text.Json.JsonDocument.Parse(description.Descriptor.Schema);
        var properties = schema.RootElement.GetProperty("properties");
        Assert.AreEqual("string", properties.GetProperty("name").GetProperty("type").GetString());
        Assert.AreEqual("integer", properties.GetProperty("score").GetProperty("type").GetString());

        Assert.AreEqual(manifest, await TcpEncodedEnvelopeStore.DiscoverAsync(options));
        Assert.AreEqual(1, provider.Calls);
        Assert.AreEqual(0, backend.Calls);
        await ordinarySession.PutAsync("key", [1, 2]);
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, await ordinarySession.GetAsync("key"));
    }

    [TestMethod]
    public async Task DescribeContractRequiresExplicitRegistrationAndHonorsAliasAuthorization()
    {
        var backend = new CountingStore();
        var hidden = new CountingStore();
        var manifest = Manifest();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend) with
        {
            Stores = [new(Alias, manifest, backend), new("private-store", manifest, hidden)
            { ContractDescriptorProvider = new TestDescriptorProvider(ExampleDescriptor(manifest), "private-store") }]
        });
        var options = ClientOptions(host);
        var unsupported = await Assert.ThrowsExactlyAsync<RemoteStoreException>(
            async () => await TcpEncodedEnvelopeStore.DescribeContractAsync(options));
        Assert.AreEqual(RemoteErrorCode.UnsupportedCapability, unsupported.Code);

        var denied = await Assert.ThrowsExactlyAsync<RemoteStoreException>(
            async () => await TcpEncodedEnvelopeStore.DescribeContractAsync(options with { StoreAlias = "private-store" }));
        Assert.AreEqual(RemoteErrorCode.Unauthorized, denied.Code);
        Assert.AreEqual(manifest, await TcpEncodedEnvelopeStore.DiscoverAsync(options));
        Assert.AreEqual(0, backend.Calls + hidden.Calls);
    }

    [TestMethod]
    public async Task DescribeContractChecksTheManifestAndNegotiatedPayloadLimit()
    {
        var backend = new CountingStore();
        var manifest = Manifest();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend) with
        {
            Stores = [new(Alias, manifest, backend)
            { ContractDescriptorProvider = new TestDescriptorProvider(ExampleDescriptor(manifest)) }]
        });
        var options = ClientOptions(host);
        var wrongContract = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () =>
            await TcpEncodedEnvelopeStore.DescribeContractAsync(options with
            { Manifest = manifest with { ContractIdentity = "another-contract" } }));
        Assert.AreEqual(RemoteErrorCode.IncompatibleManifest, wrongContract.Code);
        var tooSmall = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () =>
            await TcpEncodedEnvelopeStore.DescribeContractAsync(options with
            { Limits = options.Limits with { MaximumPayloadBytes = 64 } }));
        Assert.AreEqual(RemoteErrorCode.LimitExceeded, tooSmall.Code);
        Assert.AreEqual(0, backend.Calls);
    }

    [TestMethod]
    public async Task DescribeContractRejectsStaleOrOversizeSchemasBeforeListening()
    {
        var backend = new CountingStore();
        var manifest = Manifest();
        var descriptor = ExampleDescriptor(manifest);
        foreach (var invalid in new[]
        {
            descriptor with { ContractVersion = "0.9" },
            descriptor with { Schema = new string('x', 65 * 1024) }
        })
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            {
                await using var host = await TcpStoreHost.StartAsync(HostOptions(backend) with
                {
                    Stores = [new(Alias, manifest, backend) { ContractDescriptorProvider = new TestDescriptorProvider(invalid) }]
                });
            });
        }
        Assert.AreEqual(0, backend.Calls);
    }

    private static ContractDescriptor ExampleDescriptor(CompatibilityManifest manifest) =>
        new(manifest.ContractIdentity, manifest.ContractVersion, manifest.ContractSchemaHash, "application/schema+json",
            """{"type":"object","properties":{"name":{"type":"string"},"score":{"type":"integer"}}}""");

    private sealed class TestDescriptorProvider(ContractDescriptor descriptor, string expectedAlias = Alias) : IContractDescriptorProvider
    {
        internal ContractDescriptor Descriptor => descriptor;
        internal int Calls { get; private set; }
        public ContractDescriptor GetDescriptor(string storeAlias, CompatibilityManifest manifest)
        {
            Assert.AreEqual(expectedAlias, storeAlias);
            Calls++;
            return descriptor;
        }
    }

    [TestMethod]
    public async Task DefaultServerTrustRejectsPrivateCaWithoutExecutingStorage()
    {
        var backend = new CountingStore();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend));
        await AssertTlsFailureCannotFallBackAsync(async () =>
        {
            await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host) with { ServerCertificateValidation = null });
            await client.ExecuteAsync(Ping());
        });
        Assert.AreEqual(0, backend.Calls);
    }

    [TestMethod]
    public async Task PrivateCaValidationStillRejectsWrongServerHostname()
    {
        var backend = new CountingStore();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend));
        await AssertTlsFailureCannotFallBackAsync(async () =>
        {
            await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host) with { TargetHost = "wrong-host.invalid" });
            await client.ExecuteAsync(Ping());
        });
        Assert.AreEqual(0, backend.Calls);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task TlsSetupOnlyTreatsCloseBeforeAnyResponseAsUnavailable(int responseKind)
    {
        byte[] response = responseKind switch
        {
            0 => [],
            1 => [22], // Truncated TLS header is not an empty transport close.
            2 => [21, 3, 3, 0, 2, 2, 40], // Fatal TLS handshake_failure alert.
            _ => [255, 255, 255, 0, 1, 255] // Malformed TLS record.
        };
        using var timeout = new CancellationTokenSource(TestDeadline);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = ReplyToClientHelloAsync(listener, response, timeout.Token);
        try
        {
            var exception = await Assert.ThrowsAsync<Exception>(async () =>
            {
                await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(new()
                {
                    Host = IPAddress.Loopback.ToString(), Port = ((IPEndPoint)listener.LocalEndpoint).Port,
                    TargetHost = "localhost", StoreAlias = Alias, Manifest = Manifest(),
                    ClientCertificate = _certificates.Client, ServerCertificateValidation = _certificates.ValidateServer,
                    ConnectTimeout = TimeSpan.FromSeconds(5)
                }, timeout.Token);
            });
            Assert.AreEqual(responseKind == 0,
                InterfaceDB.Networking.Tcp.Repositories.TcpRepositoryAvailability.IsUnavailable(exception), exception.ToString());
            if (responseKind == 0) Assert.IsInstanceOfType<EndOfStreamException>(exception);
        }
        finally { await server; }
    }

    private static async Task ReplyToClientHelloAsync(TcpListener listener, byte[] response, CancellationToken token)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        var stream = client.GetStream();
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, token);
        Assert.AreEqual(22, (int)header[0]);
        var payload = new byte[(header[3] << 8) | header[4]];
        await stream.ReadExactlyAsync(payload, token);
        if (response.Length > 0) await stream.WriteAsync(response, token);
        client.Client.Shutdown(SocketShutdown.Send);
        try { while (await stream.ReadAsync(header, token) != 0) { } }
        catch (IOException exception) when (exception.InnerException is SocketException) { }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task HostRejectsUntrustedClientCertificateBeforeStorage(bool platformTrust)
    {
        using var untrusted = new TestCertificates();
        var backend = new CountingStore();
        var options = HostOptions(backend);
        if (platformTrust) options = options with { ClientCertificateValidation = null };
        await using var host = await TcpStoreHost.StartAsync(options);
        await AssertTlsFailureAsync(async () =>
        {
            await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host) with
            {
                ClientCertificate = platformTrust ? _certificates.Client : untrusted.Client
            });
            await client.ExecuteAsync(Ping());
        });
        Assert.AreEqual(0, backend.Calls);
    }

    [TestMethod]
    public async Task HostRejectsAbsentClientCertificateBeforeStorage()
    {
        var backend = new CountingStore();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend));
        using var deadline = new CancellationTokenSource(TestDeadline);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, host.LocalEndPoint.Port, deadline.Token);
        using var stream = new SslStream(tcp.GetStream(), false, _certificates.ValidateServer);
        try
        {
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, deadline.Token);
            await TransportFrameCodec.WriteAsync(stream, Hello(), new(), deadline.Token);
            var result = await TransportFrameCodec.ReadAsync(stream, new(), deadline.Token);
            Assert.IsNull(result, "A client without a certificate must never complete negotiation.");
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException) { }
        Assert.AreEqual(0, backend.Calls);
    }

    [TestMethod]
    [DataRow("authorization", RemoteErrorCode.Unauthorized)]
    [DataRow("alias", RemoteErrorCode.UnknownStore)]
    [DataRow("manifest", RemoteErrorCode.IncompatibleManifest)]
    [DataRow("capability", RemoteErrorCode.UnsupportedCapability)]
    public async Task NegotiationRejectsMismatchBeforeAnyStorageOperation(string mismatch, RemoteErrorCode expected)
    {
        var backend = new CountingStore
        {
            Capabilities = mismatch == "capability"
                ? EncodedStoreCapabilities.Read | EncodedStoreCapabilities.DurableCommits : EncodedStoreCapabilities.All
        };
        var hostOptions = HostOptions(backend) with { AuthorizeClient = (_, _) => mismatch != "authorization" };
        await using var host = await TcpStoreHost.StartAsync(hostOptions);
        var options = ClientOptions(host);
        if (mismatch == "alias") options = options with { StoreAlias = "unconfigured" };
        if (mismatch == "manifest") options = options with { Manifest = Manifest() with { ContractSchemaHash = "different" } };
        var exception = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () =>
        {
            await using var unexpected = await TcpEncodedEnvelopeStore.ConnectAsync(options);
        });
        Assert.AreEqual(expected, exception.Code);
        Assert.AreEqual(0, backend.Calls);
    }

    [TestMethod]
    public async Task AliasHasOneSessionUntilDisconnectThenCanBeReacquired()
    {
        var backend = new CountingStore();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend));
        await using var first = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host));
        var busy = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () =>
        {
            await using var unexpected = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host));
        });
        Assert.AreEqual(RemoteErrorCode.Busy, busy.Code);
        await first.DisposeAsync();
        await using var next = await ConnectAfterLeaseReleasedAsync(ClientOptions(host));
        await next.ExecuteAsync(Ping());
        Assert.AreEqual(1, backend.Calls);
    }

    [TestMethod]
    public async Task AbsoluteSessionLifetimeReleasesAliasEvenWhenClientRemainsActive()
    {
        var backend = new CountingStore();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend) with
        {
            TimeProvider = clock, MaximumSessionLifetime = TimeSpan.FromMinutes(5)
        });
        await using var first = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host));
        await first.ExecuteAsync(Ping());
        var busy = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () =>
        {
            await using var unexpected = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host));
        });
        Assert.AreEqual(RemoteErrorCode.Busy, busy.Code);

        clock.Advance(TimeSpan.FromMinutes(6));
        var expired = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await first.ExecuteAsync(Ping()));
        Assert.AreEqual(RemoteErrorCode.DeadlineExceeded, expired.Code);
        await using var next = await ConnectAfterLeaseReleasedAsync(ClientOptions(host));
        await next.ExecuteAsync(Ping());
        Assert.AreEqual(2, backend.Calls);
    }

    [TestMethod]
    public async Task SessionLifetimeCancelsAnInFlightOperationBeforeReleasingItsLease()
    {
        var entered = Signal();
        var backend = new CountingStore
        {
            Handler = async (request, token) =>
            {
                if (request.Command != EncodedStoreCommand.Put) return new();
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new();
            }
        };
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend) with
        {
            MaximumSessionLifetime = TimeSpan.FromSeconds(2),
            MaximumOperationTimeout = TimeSpan.FromSeconds(5)
        });
        await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host));

        var mutation = client.PutAsync("cancel-at-session-boundary", [1]).AsTask();
        await entered.Task.WaitAsync(TestDeadline);
        await Assert.ThrowsExactlyAsync<RemoteCommitOutcomeUnknownException>(async () =>
            await mutation.WaitAsync(TestDeadline));
        await using var next = await ConnectAfterLeaseReleasedAsync(ClientOptions(host));
        await next.ExecuteAsync(Ping());
        Assert.AreEqual(2, backend.Calls);
    }

    [TestMethod]
    public async Task NegotiatedLimitsUseIntersectionAndRejectBeforeStore()
    {
        var backend = new CountingStore();
        var hostLimits = new TransportLimits
        {
            MaximumFrameBytes = 32 * 1024, MaximumPayloadBytes = 2000, MaximumKeyBytes = 40,
            MaximumBatchItems = 8, MaximumPageItems = 10
        };
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend) with { Limits = hostLimits });
        var clientLimits = hostLimits with { MaximumPayloadBytes = 3000, MaximumKeyBytes = 20, MaximumBatchItems = 4 };
        await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host) with { Limits = clientLimits });
        Assert.AreEqual(2000, client.Limits.MaximumPayloadBytes);
        Assert.AreEqual(20, client.Limits.MaximumKeyBytes);
        Assert.AreEqual(4, client.Limits.MaximumBatchItems);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await client.PutAsync("key", new byte[2001]));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await client.GetAsync(new string('x', 21)));
        Assert.AreEqual(0, backend.Calls);
        await client.PutAsync("key", new byte[2000]);
        Assert.AreEqual(1, backend.Calls);
    }

    [TestMethod]
    public async Task ConcurrentRequestsOnOneClientRemainSerializedAndCorrelated()
    {
        var backend = new CountingStore();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend));
        await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host));
        await Task.WhenAll(Enumerable.Range(0, 24).Select(async number =>
        {
            var key = "key-" + number;
            await client.PutAsync(key, BitConverter.GetBytes(number));
            var result = await client.GetAsync(key);
            Assert.AreEqual(number, BitConverter.ToInt32(result!));
        })).WaitAsync(TestDeadline);
        Assert.AreEqual(48, backend.Calls);
        Assert.AreEqual(1, backend.MaximumActiveCalls);
    }

    [TestMethod]
    public async Task CancelledCallBeforeSendDoesNotExecuteOrBreakSession()
    {
        var backend = new CountingStore();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend));
        await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await client.PutAsync("key", [1], cancellation.Token));
        Assert.AreEqual(0, backend.Calls);
        await client.ExecuteAsync(Ping());
        Assert.AreEqual(1, backend.Calls);
    }

    [TestMethod]
    public async Task MutationDeadlineIsUnknownAndLeaseStaysHeldUntilStorageFinishes()
    {
        var entered = Signal();
        var release = Signal();
        var finished = Signal();
        var backend = new CountingStore
        {
            Handler = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
                finished.TrySetResult();
                return new() { AffectedCount = 1 };
            }
        };
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend) with { MaximumOperationTimeout = TimeSpan.FromMilliseconds(200) });
        await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host));
        try
        {
            var mutation = client.PutAsync("key", [1]).AsTask();
            await entered.Task.WaitAsync(TestDeadline);
            await Assert.ThrowsExactlyAsync<RemoteCommitOutcomeUnknownException>(async () => await mutation.WaitAsync(TestDeadline));
            Assert.AreEqual(1, backend.Calls, "An uncertain write must not be replayed automatically.");
            var busy = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () =>
            {
                await using var unexpected = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host));
            });
            Assert.AreEqual(RemoteErrorCode.Busy, busy.Code);
            release.TrySetResult();
            await finished.Task.WaitAsync(TestDeadline);
            await using var reconnect = await ConnectAfterLeaseReleasedAsync(ClientOptions(host));
            Assert.AreEqual(1, backend.Calls, "Reconnection itself must not replay the mutation.");
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task ReadDeadlineIsReportedWithoutMutationAmbiguity()
    {
        var entered = Signal();
        var release = Signal();
        var backend = new CountingStore
        {
            Handler = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
                return new();
            }
        };
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend) with { MaximumOperationTimeout = TimeSpan.FromMilliseconds(200) });
        await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host));
        try
        {
            var read = client.GetAsync("key").AsTask();
            await entered.Task.WaitAsync(TestDeadline);
            var exception = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await read.WaitAsync(TestDeadline));
            Assert.AreEqual(RemoteErrorCode.DeadlineExceeded, exception.Code);
            Assert.AreEqual(1, backend.Calls);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task StorageFailureIsRedactedWhileLocalDiagnosticsReceiveCause()
    {
        const string secret = "sensitive path C:/private/data and secret-token-123";
        var diagnostic = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new CountingStore { Handler = (_, _) => throw new IOException(secret) };
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend) with { OnError = error => diagnostic.TrySetResult(error) });
        await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host));
        var error = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await client.GetAsync("key"));
        Assert.AreEqual(RemoteErrorCode.StorageFailure, error.Code);
        Assert.IsFalse(error.ToString().Contains(secret, StringComparison.Ordinal));
        Assert.AreEqual(secret, (await diagnostic.Task.WaitAsync(TestDeadline)).Message);
    }

    [TestMethod]
    public async Task HostShutdownCancelsOnlyTheCurrentOperationAfterACompletedReply()
    {
        var entered = Signal();
        var cancelled = Signal();
        CancellationToken completedToken = default;
        CancellationToken activeToken = default;
        var backend = new CountingStore
        {
            Handler = async (request, token) =>
            {
                if (request.Command == EncodedStoreCommand.Ping)
                {
                    completedToken = token;
                    return new();
                }
                activeToken = token;
                using var registration = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new();
            }
        };
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend));
        await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host));
        await client.ExecuteAsync(Ping());
        var mutation = client.PutAsync("in-flight", [1]).AsTask();
        await entered.Task.WaitAsync(TestDeadline);
        var stopping = host.DisposeAsync().AsTask();
        await cancelled.Task.WaitAsync(TestDeadline);
        await Assert.ThrowsExactlyAsync<RemoteCommitOutcomeUnknownException>(() => mutation.WaitAsync(TestDeadline));
        await stopping.WaitAsync(TestDeadline);
        Assert.IsTrue(completedToken.CanBeCanceled);
        Assert.IsFalse(completedToken.IsCancellationRequested, "Shutdown leaked into a completed operation.");
        Assert.IsTrue(activeToken.IsCancellationRequested);
        Assert.AreEqual(2, backend.Calls);
    }

    [TestMethod]
    public async Task InlineRead_ReleasesAfterEncodingAndBeforeSendingAndKeepsTheLeaseOnOversize()
    {
        await using var host = await TcpStoreHost.StartAsync(HostOptions(new CountingStore()));
        var original = new byte[] { 1, 2, 3 };
        int releases = 0;
        await using var wire = new MemoryStream();
        var status = await host.SendReplyAsync(wire, new(), 2, new() { Records = [new("item", original)] },
            RemoteErrorCode.None, releaseStore: () =>
            {
                releases++;
                Assert.AreEqual(0L, wire.Length);
                Array.Clear(original);
            });
        Assert.AreEqual(RemoteErrorCode.None, status);
        Assert.AreEqual(1, releases);
        wire.Position = 0;
        var reply = await TransportFrameCodec.ReadAsync(wire, new());
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, reply!.Response!.Records![0].Payload);

        await using var large = new MemoryStream();
        var limits = new TransportLimits { MaximumFrameBytes = 16384, MaximumPayloadBytes = 8192 };
        var oversize = await host.SendReplyAsync(large, limits, 2,
            new() { Records = [new("first", new byte[8192]), new("second", new byte[8192])] },
            RemoteErrorCode.None, releaseStore: () => releases++);
        Assert.AreEqual(RemoteErrorCode.LimitExceeded, oversize);
        Assert.AreEqual(1, releases, "Size fallback still needs this lease.");
        large.Position = 0;
        Assert.AreEqual(RemoteErrorCode.LimitExceeded, (await TransportFrameCodec.ReadAsync(large, limits))!.Error);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(128)]
    [DataRow(20000)]
    public async Task PointDelivery_PreservesFrameBoundariesAndLeavesLargeReadsUncombined(int length)
    {
        await using var host = await TcpStoreHost.StartAsync(HostOptions(new CountingStore()) with
            { MaximumIdleConnections = 1 });
        using var slot = new TcpStoreHost.PointReplies(host);
        var limits = new TransportLimits();
        slot.Begin(new() { Kind = WireMessageKind.HelloResult, CorrelationId = 1 },
            limits, DateTimeOffset.UtcNow.AddMinutes(1), default, default);
        var bytes = new byte[length];
        Array.Fill(bytes, (byte)33);
        await using var wire = new MemoryStream();
        var result = await host.SendReplyAsync(wire, limits, 2, new() { Records = [new("key", bytes)] },
            RemoteErrorCode.None, releaseStore: () => Array.Clear(bytes), point: slot);
        Assert.AreEqual(RemoteErrorCode.None, result);
        wire.Position = 0;
        Assert.AreEqual(WireMessageKind.HelloResult, (await TransportFrameCodec.ReadAsync(wire, limits))!.Kind);
        var reply = await TransportFrameCodec.ReadAsync(wire, limits);
        Assert.AreEqual(2L, reply!.CorrelationId);
        Assert.AreEqual(length, reply.Response!.Records![0].Payload.Length);
        Assert.IsTrue(reply.Response.Records[0].Payload.All(value => value == 33));
        if (length < 16384)
        {
            Assert.IsTrue(slot.SentIdleMilliseconds > 0);
            Assert.AreEqual(RepositoryLeaseProtocol.Released(3, slot.SentIdleMilliseconds.Value),
                await TransportFrameCodec.ReadAsync(wire, limits));
        }
        else Assert.IsNull(slot.SentIdleMilliseconds);
        Assert.IsNull(await TransportFrameCodec.ReadAsync(wire, limits));
    }

    [TestMethod]
    public async Task PointDelivery_FailedNetworkWriteCannotConfirmDeliveryOrConsumeAnIdleSlot()
    {
        await using var host = await TcpStoreHost.StartAsync(HostOptions(new CountingStore()) with
            { MaximumIdleConnections = 1 });
        var limits = new TransportLimits();
        var admission = new WireMessage { Kind = WireMessageKind.HelloResult, CorrelationId = 1 };
        using (var first = new TcpStoreHost.PointReplies(host))
        {
            first.Begin(admission, limits, DateTimeOffset.UtcNow.AddMinutes(1), default, default);
            await using var sink = new BrokenPointStream();
            await Assert.ThrowsExactlyAsync<IOException>(async () =>
                await host.SendReplyAsync(sink, limits, 2, new(), RemoteErrorCode.None,
                    releaseStore: () => { }, point: first));
        }
        using var next = new TcpStoreHost.PointReplies(host);
        next.Begin(admission, limits, DateTimeOffset.UtcNow.AddMinutes(1), default, default);
        await using var wire = new MemoryStream();
        Assert.AreEqual(RemoteErrorCode.None, await host.SendReplyAsync(wire, limits, 2,
            new(), RemoteErrorCode.None, releaseStore: () => { }, point: next));
        Assert.IsTrue(next.SentIdleMilliseconds > 0);
    }

    private sealed class BrokenPointStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException(new IOException("Injected failure during reply delivery."));
    }

    [TestMethod]
    public async Task HostShutdownCancelsABlockedReply()
    {
        await using var host = await TcpStoreHost.StartAsync(HostOptions(new CountingStore()) with
            { MaximumOperationTimeout = TimeSpan.FromMinutes(1) });
        await using var sink = new BlockedReplyStream();
        var send = host.SendReplyAsync(sink, new(), 2, new(), RemoteErrorCode.None);
        await sink.Entered.Task.WaitAsync(TestDeadline);
        await host.DisposeAsync().AsTask().WaitAsync(TestDeadline);
        await Assert.ThrowsAsync<OperationCanceledException>(() => send.WaitAsync(TestDeadline));
    }

    private sealed class BlockedReplyStream : MemoryStream
    {
        internal TaskCompletionSource Entered { get; } = Signal();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            return new(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        }
    }

    [TestMethod]
    public async Task HostShutdownDrainsAnIdleSessionAfterAReply()
    {
        var backend = new CountingStore();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(backend) with { IdleTimeout = TimeSpan.FromMinutes(2) });
        await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host));
        await client.ExecuteAsync(Ping());
        await host.DisposeAsync().AsTask().WaitAsync(TestDeadline);
        Assert.AreEqual(1, backend.Calls);
        Assert.IsFalse(backend.Disposed);
    }

    [TestMethod]
    public async Task HostDisposalDrainsStorageAndDisconnectedMutationHasUnknownOutcome()
    {
        var committed = Signal();
        var releaseAcknowledgement = Signal();
        var backend = new CountingStore
        {
            Handler = async (_, _) =>
            {
                committed.TrySetResult(); // Emulates a durable commit before returning its acknowledgement.
                await releaseAcknowledgement.Task;
                return new() { AffectedCount = 1 };
            }
        };
        var host = await TcpStoreHost.StartAsync(HostOptions(backend));
        await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(ClientOptions(host));
        try
        {
            var mutation = client.PutAsync("key", [1]).AsTask();
            await committed.Task.WaitAsync(TestDeadline);
            var stopping = host.DisposeAsync().AsTask();
            Assert.IsFalse(stopping.IsCompleted, "The host must drain backend work even after closing the network connection.");
            await Assert.ThrowsExactlyAsync<RemoteCommitOutcomeUnknownException>(async () => await mutation.WaitAsync(TestDeadline));
            Assert.AreEqual(1, backend.Calls);
            Assert.IsFalse(stopping.IsCompleted);
            releaseAcknowledgement.TrySetResult();
            await stopping.WaitAsync(TestDeadline);
            Assert.IsFalse(backend.Disposed, "The host borrows the backend and must not dispose it.");
            await host.DisposeAsync();
        }
        finally
        {
            releaseAcknowledgement.TrySetResult();
            await host.DisposeAsync().AsTask().WaitAsync(TestDeadline);
        }
    }

    private TcpStoreHostOptions HostOptions(IEncodedEnvelopeStore backend) => new()
    {
        ListenEndPoint = new(IPAddress.Loopback, 0), ServerCertificate = _certificates.Server,
        Stores = [new(Alias, Manifest(), backend)], ClientCertificateValidation = _certificates.ValidateClient,
        AuthorizeClient = (certificate, alias) => certificate.Thumbprint == _certificates.Client.Thumbprint && alias == Alias,
        HandshakeTimeout = TimeSpan.FromSeconds(5), MaximumOperationTimeout = TimeSpan.FromSeconds(5),
        OnError = error => TestContext.WriteLine(error.ToString())
    };

    private TcpStoreClientOptions ClientOptions(TcpStoreHost host) => new()
    {
        Host = IPAddress.Loopback.ToString(), Port = host.LocalEndPoint.Port, TargetHost = "localhost",
        StoreAlias = Alias, Manifest = Manifest(), ClientCertificate = _certificates.Client,
        ServerCertificateValidation = _certificates.ValidateServer, ConnectTimeout = TimeSpan.FromSeconds(5),
        OperationTimeout = TimeSpan.FromSeconds(5)
    };

    private static CompatibilityManifest Manifest() => new()
    {
        ApiVersion = "1", StorageEngine = "SegmentCore", StorageFormat = "1.0", EnvelopeFormat = "IDB6-or-IDBE",
        ContractIdentity = "test", ContractVersion = "1.0", ContractSchemaHash = "schema", ImplementationManifestHash = "types",
        IndexDefinitionHash = "indexes"
    };

    private static EncodedStoreRequest Ping() => new() { Command = EncodedStoreCommand.Ping };
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static WireMessage Hello() => new()
    {
        Kind = WireMessageKind.Hello, CorrelationId = 1, StoreAlias = Alias, Manifest = Manifest(),
        Limits = new(), Capabilities = EncodedStoreCapabilities.All
    };

    private static async Task AssertTlsFailureAsync(Func<Task> action)
    {
        try { await action().WaitAsync(TestDeadline); }
        catch (Exception exception) when (exception is AuthenticationException or IOException) { return; }
        Assert.Fail("TLS must reject the connection before a storage operation succeeds.");
    }

    private static async Task AssertTlsFailureCannotFallBackAsync(Func<Task> action)
    {
        try { await action().WaitAsync(TestDeadline); }
        catch (Exception exception) when (exception is AuthenticationException or IOException)
        {
            Assert.IsFalse(InterfaceDB.Networking.Tcp.Repositories.TcpRepositoryAvailability.IsUnavailable(exception), exception.ToString());
            return;
        }
        Assert.Fail("TLS must reject the connection without permitting offline fallback.");
    }

    private static async Task<TcpEncodedEnvelopeStore> ConnectAfterLeaseReleasedAsync(TcpStoreClientOptions options)
    {
        using var deadline = new CancellationTokenSource(TestDeadline);
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            try { return await TcpEncodedEnvelopeStore.ConnectAsync(options, deadline.Token); }
            catch (RemoteStoreException error) when (error.Code == RemoteErrorCode.Busy) { }
        }
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private long _ticks = now.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        internal void Advance(TimeSpan duration) => Interlocked.Add(ref _ticks, duration.Ticks);
    }

    private sealed class CountingStore : IEncodedEnvelopeStore
    {
        private readonly ConcurrentDictionary<string, byte[]> _values = new(StringComparer.Ordinal);
        private int _calls;
        private int _active;
        private int _maximumActive;
        internal int Calls => Volatile.Read(ref _calls);
        internal int MaximumActiveCalls => Volatile.Read(ref _maximumActive);
        internal bool Disposed { get; private set; }
        internal Func<EncodedStoreRequest, CancellationToken, ValueTask<EncodedStoreResponse>>? Handler { get; init; }
        public EncodedStoreCapabilities Capabilities { get; init; } = EncodedStoreCapabilities.All;

        public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            var active = Interlocked.Increment(ref _active);
            InterlockedExtensionsMax(ref _maximumActive, active);
            try
            {
                if (Handler is not null) return await Handler(request, cancellationToken);
                switch (request.Command)
                {
                    case EncodedStoreCommand.Get:
                        var found = _values.TryGetValue(request.Key!, out var payload);
                        return new() { Found = found, Payload = payload?.ToArray() };
                    case EncodedStoreCommand.Put:
                        _values[request.Key!] = request.Payload!.ToArray();
                        return new() { AffectedCount = 1 };
                    case EncodedStoreCommand.Ping: return new();
                    default: throw new NotSupportedException();
                }
            }
            finally { Interlocked.Decrement(ref _active); }
        }

        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }

        private static void InterlockedExtensionsMax(ref int value, int candidate)
        {
            int previous;
            do { previous = Volatile.Read(ref value); if (candidate <= previous) return; }
            while (Interlocked.CompareExchange(ref value, candidate, previous) != previous);
        }
    }
}
