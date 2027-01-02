// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net.Security;
using System.Net.Sockets;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Accounts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    private sealed class InlineObservation : IDatabaseTelemetry
    {
        public bool IsEnabled => true;
        internal int Attached, Requests, Released;
        public void AdjustGauge(DatabaseGauge gauge, long delta) { }
        public void TryRecord(in DatabaseObservation item)
        {
            if (item.Component != DatabaseComponent.TcpClient || item.Outcome != DatabaseOutcome.Success) return;
            if (item.Operation == DatabaseOperation.Disconnect) Released++;
            if (item.Operation is not (DatabaseOperation.Read or DatabaseOperation.Query)) return;
            Requests++;
            if (item.Bytes == 0) Attached++;
        }
    }

    private sealed class MonitoredStore(IEncodedEnvelopeStore store) : IEncodedEnvelopeStore
    {
        public EncodedStoreCapabilities Capabilities => store.Capabilities;
        internal Action<EncodedStoreRequest>? OnRead;
        internal Func<CancellationToken, Task>? BeforeBatch;
        public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken token = default)
        {
            if (request.Command == EncodedStoreCommand.ApplyBatch && BeforeBatch is { } pause)
                await pause(token);
            var response = await store.ExecuteAsync(request, token);
            if (!request.IsMutation) OnRead?.Invoke(request);
            return response;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static TcpRepository<IRemotePerson> ExistenceClient(TcpStoreClientOptions connection,
        bool batch = true, bool directory = true) => new(new()
    {
        Connection = connection, Contract = new TcpRepositoryTests.PersonConfig(), RuntimeTypes = new(typeof(RemotePerson)),
        BatchMutationReads = batch, UseChangeTrackingForKeyedOperations = directory
    });

    [TestMethod]
    [DataRow(true, true, true, true, true)]
    [DataRow(false, true, true, true, true)]
    [DataRow(true, false, true, true, true)]
    [DataRow(true, true, false, true, true)]
    [DataRow(true, true, true, false, true)]
    [DataRow(true, true, true, true, false)]
    public async Task InlineRead_ExistsUsesOneNegotiatedPointForHitsAndMisses(
        bool server, bool client, bool many, bool batch, bool directory)
    {
        await using var fixture = await Fixture.Open(_root);
        await using var host = await TcpStoreHost.StartAsync(fixture.Host() with { AllowConnectionLogin = server });
        var events = new InlineObservation();
        var options = fixture.Client(host, "admin");
        await using var db = ExistenceClient(options with
        {
            UseConnectionLogin = true, UseInlineReads = client, Telemetry = events,
            RequiredCapabilities = many ? options.RequiredCapabilities : options.RequiredCapabilities & ~EncodedStoreCapabilities.GetMany
        }, batch, directory);
        var row = await db.SaveAsync(new RemotePerson { Name = "first" });
        var other = await db.SaveAsync(new RemotePerson { Name = "other" });
        var id = row.Envelope!.EnvelopeCacheKey;
        var optimized = server && client && many && batch && directory;
        var count = events.Requests;
        var inline = events.Attached;
        Assert.IsTrue(await db.ExistsAsync(row));
        Assert.AreEqual(optimized ? 1 : 0, events.Attached - inline);
        if (optimized) Assert.AreEqual(1, events.Requests - count);

        await using (var peer = OpenTyped(options))
        {
            var victim = await peer.GetByRecordIdAsync(id);
            Assert.IsTrue(await peer.DeleteAsync(victim!));
        }
        count = events.Requests;
        inline = events.Attached;
        Assert.IsFalse(await db.ExistsAsync(row));
        Assert.AreEqual(optimized ? 1 : 0, events.Attached - inline);
        if (optimized) Assert.AreEqual(1, events.Requests - count);

        // A one-record view must not reseed the complete directory or advance its cursor.
        other.Name = "updated";
        await db.SaveAsync(other);
        Assert.AreEqual("updated", (await db.QuerySingleAsync(x => true)).Name);
        inline = events.Attached;
        Assert.IsFalse(await db.ExistsAsync(new RemotePerson()));
        Assert.AreEqual(inline, events.Attached);
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(() => db.ExistsAsync(null!).AsTask());
    }

    [TestMethod]
    public async Task InlineRead_ExistsNeverExpandsADeletedMemberIntoItsLogicalFamily()
    {
        await using var fixture = await Fixture.Open(_root);
        await using var host = await TcpStoreHost.StartAsync(fixture.Host() with { AllowConnectionLogin = true });
        var events = new InlineObservation();
        var options = new TcpRepositoryOptions<IRemotePerson>
        {
            Connection = fixture.Client(host, "admin") with
            {
                UseConnectionLogin = true, UseInlineReads = true, Telemetry = events
            },
            Contract = new TcpRepositoryTests.PersonConfig(), RuntimeTypes = new(typeof(RemotePerson)),
            BatchMutationReads = true, StorageIdentityFactory = new TcpRepositoryTests.SameLogicalKey()
        };
        await using var reader = new TcpRepository<IRemotePerson>(options);
        await using var peer = new TcpRepository<IRemotePerson>(options);
        var rows = await reader.SaveManyAsync([new RemotePerson { Name = "a" }, new RemotePerson { Name = "b" }]);
        Assert.AreEqual("order-6-0", rows[0].Envelope!.EnvelopeCacheKey);
        Assert.AreEqual("order-6-1", rows[1].Envelope!.EnvelopeCacheKey);
        var victim = await peer.GetByRecordIdAsync(rows[0].Envelope!.EnvelopeCacheKey);
        Assert.IsTrue(await peer.DeleteAsync(victim!));
        var inline = events.Attached;
        Assert.IsFalse(await reader.ExistsAsync(rows[0]));
        Assert.IsTrue(await reader.ExistsAsync(rows[1]));
        Assert.AreEqual(2, events.Attached - inline);
        Assert.AreEqual("b", (await reader.QueryFirstByStorageKeyAsync("order-6"))!.Name);
    }

    [TestMethod]
    public async Task InlineRead_ExistsStaysWithinTheFreshlyBoundPartition()
    {
        await using var fixture = await Fixture.Open(_root);
        var admin = await fixture.Provider.AuthenticateAsync(await fixture.Credentials("admin").GetCredentialsAsync());
        await fixture.Provider.CreateAsync("alice", Password, admin);
        await using var host = await TcpStoreHost.StartAsync(fixture.Host() with { AllowConnectionLogin = true });
        await using var writer = OpenTyped(fixture.Client(host, "admin"));
        var row = await writer.SaveAsync(new RemotePerson { Name = "private" });
        var events = new InlineObservation();
        await using var reader = ExistenceClient(fixture.Client(host, "alice") with
        {
            UseConnectionLogin = true, UseInlineReads = true, Telemetry = events
        });
        var own = await reader.SaveAsync(new RemotePerson { Name = "mine" });
        int before = events.Attached;
        Assert.IsFalse(await reader.ExistsAsync(row));
        Assert.IsTrue(await reader.ExistsAsync(own));
        Assert.AreEqual(2, events.Attached - before);
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task InlineRead_OptInOnlyForTheBoundSocketAndSingleReadCalls(bool server, bool client)
    {
        await using var fixture = await Fixture.Open(_root);
        await using var host = await TcpStoreHost.StartAsync(fixture.Host() with { AllowConnectionLogin = server });
        var events = new InlineObservation();
        await using var db = OpenTyped(fixture.Client(host, "admin") with
        {
            UseConnectionLogin = true, UseInlineReads = client, Telemetry = events
        });
        var row = await db.SaveAsync(new RemotePerson { Name = "saved" });
        var id = row.Envelope!.EnvelopeCacheKey;
        var before = events.Released;
        Assert.AreEqual("saved", (await db.GetByRecordIdAsync(id))!.Name);
        Assert.IsNull(await db.GetByRecordIdAsync("missing"));
        Assert.AreEqual(before + 2, events.Released);
        Assert.AreEqual(server && client ? 2 : 0, events.Attached);
        await using (var other = OpenTyped(fixture.Client(host, "admin")))
        {
            var edit = (await other.GetByRecordIdAsync(id))!;
            edit.Name = "changed";
            await other.SaveAsync(edit);
        }
        Assert.AreEqual("changed", (await db.GetByRecordIdAsync(id))!.Name);
        Assert.AreEqual("changed", (await db.QuerySingleAsync(x => true)).Name);
        Assert.AreEqual(server && client ? 3 : 0, events.Attached);
    }

    [TestMethod]
    [DataRow(true, true, true)]
    [DataRow(true, true, false)]
    [DataRow(true, false, true)]
    [DataRow(false, true, true)]
    public async Task InlineRead_PointAfterSearchRequiresFreshNegotiation(bool enabled, bool server, bool batch)
    {
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var config = SharedHost(fixture, new UpdateJournal(fixture.Data), server ? 8 : 1);
        await using var host = await TcpStoreHost.StartAsync(server ? config : config with
        {
            AllowConnectionLogin = false, MaximumInlineReadWait = TimeSpan.Zero, MaximumRepositoryLeaseWait = TimeSpan.Zero
        });
        var events = new InlineObservation();
        var client = fixture.Client(host, "admin");
        await using var db = OpenTyped(client with
        {
            UseConnectionLogin = true, UseInlineReads = enabled, Telemetry = events,
            RequiredCapabilities = batch ? client.RequiredCapabilities : client.RequiredCapabilities & ~EncodedStoreCapabilities.GetMany
        });
        var saved = await db.SaveAsync(new RemotePerson { Name = "stored", Score = 1 });
        var id = saved.Envelope!.EnvelopeCacheKey;
        var point = await db.GetByRecordIdAsync(id);
        point!.Name = "local edit";
        var rows = await db.SearchManyAsync(x => x.Score > 0).ToListAsync();
        Assert.AreEqual("stored", rows.Single().Name);
        var before = events.Attached;
        var released = events.Released;
        var result = await db.GetByRecordIdAsync(id);
        Assert.AreEqual("stored", result!.Name);
        Assert.AreNotSame(point, result);
        Assert.AreEqual(saved.Envelope.RevisionTimestampUtcMicroseconds, result.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.IsNull(await db.GetByRecordIdAsync("absent"));
        Assert.AreEqual(released + 2, events.Released);
        Assert.AreEqual(enabled && server && batch ? 2 : 0, events.Attached - before);
    }

    [TestMethod]
    public async Task InlineRead_PlainSnapshotsKeepTheNextPointEligibleWithoutCachingAGrant()
    {
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var config = SharedHost(fixture, new UpdateJournal(fixture.Data));
        var allowed = true;
        await using var host = await TcpStoreHost.StartAsync(config with
        {
            AuthorizeIdentity = (identity, alias, required) => config.AuthorizeIdentity!(identity, alias, required)
                && (required != EncodedStoreCapabilities.GetMany || Volatile.Read(ref allowed))
        });
        var events = new InlineObservation();
        await using var db = OpenTyped(fixture.Client(host, "admin") with
        {
            UseConnectionLogin = true, UseInlineReads = true, Telemetry = events
        });
        var saved = await db.SaveAsync(new RemotePerson { Name = "row", Score = 1 });
        var id = saved.Envelope!.EnvelopeCacheKey;
        await db.InitializeAsync();
        await CheckPoint(true);
        Assert.AreEqual(1, (await db.QueryManyAsync(x => x.Name == "row").ToListAsync()).Count);
        await CheckPoint(true);
        Assert.IsNotNull(await db.SearchFirstAsync(x => x.Name.ToUpperInvariant() == "ROW"));
        await CheckPoint(true);

        // The last reply omitted the keyed grant. A subsequent permission change
        // cannot retroactively attach the first point to that opening.
        Volatile.Write(ref allowed, false);
        await db.InitializeAsync();
        Volatile.Write(ref allowed, true);
        await CheckPoint(false);
        await CheckPoint(true);
        Assert.IsNotNull(await db.SearchFirstAsync(x => x.Score == 1));
        Volatile.Write(ref allowed, false);
        var denial = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await db.GetByRecordIdAsync(id));
        Assert.AreEqual(RemoteErrorCode.Unauthorized, denial.Code);

        async Task CheckPoint(bool attached)
        {
            var before = events.Attached;
            Assert.AreEqual("row", (await db.GetByRecordIdAsync(id))!.Name);
            Assert.AreEqual(attached ? 1 : 0, events.Attached - before);
        }
    }

    [TestMethod]
    public async Task InlineRead_ConcurrentSearchesKeepAccountResultsSeparateThroughEditsAndRevocation()
    {
        await using var fixture = await Fixture.Open(_root);
        var admin = await fixture.Provider.AuthenticateAsync(await fixture.Credentials("admin").GetCredentialsAsync());
        var alice = await fixture.Provider.CreateAsync("alice", Password, admin);
        await fixture.Provider.CreateAsync("bob", Password, admin);
        var registration = new TcpStoreRegistration("people", TcpRepositoryTests.Manifest(), fixture.Data)
            .WithServerSearch(new TcpRepositoryTests.PersonConfig(),
                new BinaryObjectSerializer<IRemotePerson>(runtimeTypeAllowlist: new(typeof(RemotePerson))),
                new TcpSearchOptions { MaximumCachedPartitions = 1 });
        await using var host = await TcpStoreHost.StartAsync(fixture.Host() with { AllowConnectionLogin = true, Stores = [registration] });
        TcpRepository<IRemotePerson> Reader(string name, InlineObservation log) => new(new()
        {
            Connection = fixture.Client(host, name) with { UseConnectionLogin = true, UseInlineReads = true, Telemetry = log },
            Contract = new TcpRepositoryTests.PersonConfig(), RuntimeTypes = new(typeof(RemotePerson)),
            UseParallelSnapshotDecoding = true
        });
        var aliceEvents = new InlineObservation();
        var bobEvents = new InlineObservation();
        await using var a = Reader("alice", aliceEvents);
        await using var b = Reader("bob", bobEvents);

        static async Task SeedAsync(TcpRepository<IRemotePerson> db, string name)
        {
            foreach (var batch in Enumerable.Range(0, 205).Chunk(50))
                await db.SaveManyAsync(batch.Select(i => new RemotePerson { Name = name, Score = i }));
        }
        static async Task VerifyAsync(TcpRepository<IRemotePerson> db, string name)
        {
            var rows = await db.SearchManyAsync(x => x.Score >= 0).ToListAsync();
            CollectionAssert.AreEquivalent(Enumerable.Range(0, 205).ToArray(), rows.Select(x => x.Score).ToArray());
            Assert.IsTrue(rows.All(x => x.Name == name));
            Assert.AreEqual(name, (await db.SearchFirstAsync(x => x.Score == 22))!.Name);
        }
        await Task.WhenAll(SeedAsync(a, "A"), SeedAsync(b, "B"));
        await Task.WhenAll(VerifyAsync(a, "A"), VerifyAsync(b, "B"));
        // Only one idle partition can be retained. A later admission may rebuild it.
        var edit = await a.SearchFirstAsync(x => x.Score == 22);
        Assert.IsNotNull(edit);
        edit.Name = "A changed";
        await a.SaveAsync(edit);
        await Task.WhenAll(VerifyAsync(b, "B"), CheckEditAsync());
        async Task CheckEditAsync()
        {
            Assert.AreEqual("A changed", (await a.SearchFirstAsync(x => x.Score == 22))!.Name);
            Assert.IsNull(await a.SearchFirstAsync(x => x.Name == "B"));
        }
        Assert.AreEqual(5, aliceEvents.Attached);
        Assert.AreEqual(4, bobEvents.Attached);
        await fixture.Provider.SetDisabledAsync(alice.Subject, true, admin);
        var denied = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await a.SearchFirstAsync(x => x.Score == 22));
        Assert.AreEqual(RemoteErrorCode.Unauthorized, denied.Code);
        await VerifyAsync(b, "B");
        Assert.AreEqual(6, bobEvents.Attached);
    }

    [TestMethod]
    public async Task InlineRead_DeclinedSearchFallsBackWithinTheSameLease()
    {
        await using var fixture = await Fixture.Open(_root);
        var registration = new TcpStoreRegistration("people", TcpRepositoryTests.Manifest(), fixture.Data)
            .WithServerSearch(new TcpRepositoryTests.PersonConfig(),
                new BinaryObjectSerializer<IRemotePerson>(runtimeTypeAllowlist: new(typeof(RemotePerson))),
                new TcpSearchOptions { MaximumRecords = 1 });
        await using var host = await TcpStoreHost.StartAsync(fixture.Host() with { AllowConnectionLogin = true, Stores = [registration] });
        var events = new InlineObservation();
        await using var db = OpenTyped(fixture.Client(host, "admin") with
        {
            UseConnectionLogin = true, UseInlineReads = true, Telemetry = events
        });
        await db.SaveManyAsync([new RemotePerson { Name = "one", Score = 1 }, new RemotePerson { Name = "two", Score = 2 }]);
        var releases = events.Released;
        var requests = events.Requests;
        var row = await db.SearchFirstAsync(x => x.Name == "two");
        Assert.IsNotNull(row);
        Assert.AreEqual(2, row.Score);
        Assert.AreEqual(1, events.Attached);
        Assert.IsTrue(events.Requests > requests + 1, "A declined search still needs the snapshot.");
        Assert.AreEqual(releases + 1, events.Released, "The fallback must finish on the same lease.");
        row.Name = "updated";
        await db.SaveAsync(row);
        Assert.IsNull(await db.SearchFirstAsync(x => x.Name == "two"));
        Assert.AreEqual(2, (await db.SearchFirstAsync(x => x.Name == "updated"))!.Score);
        Assert.AreEqual(3, events.Attached);
    }

    [TestMethod]
    [DataRow(1, 5)]
    [DataRow(2, 3)]
    [DataRow(128, 1)]
    public async Task InlineRead_CompletePageReleasesAndContinuationsKeepTheSession(int size, int pages)
    {
        await using var fixture = await Fixture.Open(_root);
        var registration = new TcpStoreRegistration("people", TcpRepositoryTests.Manifest(), fixture.Data)
            .WithServerSearch(new TcpRepositoryTests.PersonConfig(),
                new BinaryObjectSerializer<IRemotePerson>(runtimeTypeAllowlist: new(typeof(RemotePerson))));
        await using var host = await TcpStoreHost.StartAsync(fixture.Host() with { AllowConnectionLogin = true, Stores = [registration] });
        var events = new InlineObservation();
        await using var db = OpenTyped(fixture.Client(host, "admin") with
        {
            UseConnectionLogin = true, UseInlineReads = true, Telemetry = events,
            Limits = new() { MaximumPageItems = size }
        });
        var rows = await db.SaveManyAsync(Enumerable.Range(0, 5).Select(i => new RemotePerson { Name = "item" + i, Score = i }));
        var before = events.Requests;
        var matches = await db.SearchManyAsync(x => x.Score >= 0).ToListAsync();
        CollectionAssert.AreEquivalent(rows.Select(x => x.Name).ToArray(), matches.Select(x => x.Name).ToArray());
        Assert.AreEqual(before + pages, events.Requests);
        Assert.AreEqual(1, events.Attached);
        Assert.AreEqual(4, (await db.SearchFirstAsync(x => x.Name == "item4"))!.Score);
        Assert.IsNull(await db.SearchFirstAsync(x => x.Score == 250));
        Assert.AreEqual(3, events.Attached);
        Assert.AreEqual(5, (await db.QueryManyAsync(x => true).ToListAsync()).Count);
        Assert.AreEqual(3, events.Attached);
        var row = await db.SaveAsync(new RemotePerson { Name = "added", Score = 5 });
        Assert.AreEqual("added", (await db.GetByRecordIdAsync(row.Envelope!.EnvelopeCacheKey))!.Name);
        Assert.AreEqual(4, events.Attached);
        var prior = events.Requests;
        // Server candidates span multiple pages. The last predicate is local only.
        var mixed = await db.SearchFirstAsync(x => x.Score < 5 && x.Name.ToUpperInvariant() == "ITEM4");
        Assert.AreEqual(4, mixed!.Score);
        Assert.AreEqual(5, events.Attached);
        Assert.AreEqual(prior + pages, events.Requests);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InlineRead_RevocationBeforeOrDuringReadNeverReturnsRecordsOrRetries(bool during)
    {
        await using var fixture = await Fixture.Open(_root);
        var storage = new MonitoredStore(fixture.Data);
        var config = fixture.Host();
        bool allowed = true;
        await using var host = await TcpStoreHost.StartAsync(config with
        {
            AllowConnectionLogin = true, Stores = [new("people", TcpRepositoryTests.Manifest(), storage)],
            AuthorizeIdentity = (actor, alias, mask) => config.AuthorizeIdentity!(actor, alias, mask)
                && (mask != EncodedStoreCapabilities.Read || Volatile.Read(ref allowed))
        });
        await using var db = OpenTyped(fixture.Client(host, "admin") with { UseConnectionLogin = true, UseInlineReads = true });
        var row = await db.SaveAsync(new RemotePerson { Name = "private" });
        var id = row.Envelope!.EnvelopeCacheKey;
        var attempts = 0;
        storage.OnRead = request =>
        {
            if (request.Command != EncodedStoreCommand.GetMany) return;
            Interlocked.Increment(ref attempts);
            Volatile.Write(ref allowed, false);
        };
        Volatile.Write(ref allowed, during);
        var denial = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await db.GetByRecordIdAsync(id));
        Assert.AreEqual(RemoteErrorCode.Unauthorized, denial.Code);
        Assert.AreEqual(during ? 1 : 0, attempts);
        storage.OnRead = null;
        Volatile.Write(ref allowed, true);
        Assert.AreEqual("private", (await db.GetByRecordIdAsync(id))!.Name);
    }

    [TestMethod]
    [DataRow("write")]
    [DataRow("unrelated-batch")]
    [DataRow("different-manifest")]
    [DataRow("smaller-budget")]
    [DataRow("no-agreement")]
    public async Task InlineRead_HostAcceptsOnlyAnAgreedReadWithAnUnchangedContract(string scenario)
    {
        await using var fixture = await Fixture.Open(_root);
        var store = new MonitoredStore(fixture.Data);
        var reads = 0;
        store.OnRead = _ => Interlocked.Increment(ref reads);
        await using var host = await TcpStoreHost.StartAsync(fixture.Host() with
        {
            AllowConnectionLogin = true, Stores = [new("people", TcpRepositoryTests.Manifest(), store)]
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var client = fixture.Client(host, "admin");
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(client.Host, client.Port, token);
        using var tls = new SslStream(tcp.GetStream(), false, client.ServerCertificateValidation);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = client.TargetHost, ApplicationProtocols = RepositoryLeaseProtocol.Offer(true)
        }, token);
        var hello = new WireMessage
        {
            Kind = WireMessageKind.Hello, StoreAlias = client.StoreAlias, Manifest = client.Manifest, CorrelationId = 1,
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, Limits = client.Limits, Capabilities = EncodedStoreCapabilities.All,
            Features = RepositoryFeatures.ConnectionLogin | RepositoryFeatures.KeyedReads
        };
        var credential = await fixture.Credentials("admin").GetCredentialsAsync(token);
        await TransportFrameCodec.WriteAsync(tls, hello with
        {
            AccessToken = ProviderAuthenticationWire.Encode(credential),
            Features = scenario == "no-agreement" ? RepositoryFeatures.ConnectionLogin : hello.Features
        }, client.Limits, token);
        var admitted = await TransportFrameCodec.ReadAsync(tls, client.Limits, token);
        Assert.IsNotNull(admitted);
        Assert.AreEqual(RemoteErrorCode.None, admitted.Error);
        await TransportFrameCodec.WriteAsync(tls, RepositoryLeaseProtocol.Release(2), client.Limits, token);
        Assert.IsTrue(RepositoryLeaseProtocol.TryReadRelease(await TransportFrameCodec.ReadAsync(tls, client.Limits, token), 2, out _));
        await TransportFrameCodec.WriteAsync(tls, hello with
        {
            ScopeIdentity = admitted.ScopeIdentity,
            TimeoutMilliseconds = 3000,
            Manifest = scenario == "different-manifest" ? client.Manifest with { ContractVersion = "9.9.9" } : client.Manifest,
            Limits = scenario == "smaller-budget" ? client.Limits with { MaximumBatchItems = 1 } : client.Limits,
            Request = scenario switch
            {
                "write" => new() { Command = EncodedStoreCommand.Put, Key = "example", Payload = [1] },
                "unrelated-batch" => new() { Command = EncodedStoreCommand.GetMany, Keys = ["a", "b"] },
                _ => new() { Command = EncodedStoreCommand.GetMany, Keys = [RepositoryRevisionStore.ClockKey, "row"] }
            }
        }, client.Limits, token);
        var result = await TransportFrameCodec.ReadAsync(tls, client.Limits, token);
        Assert.IsNotNull(result);
        Assert.AreEqual(scenario is "different-manifest" or "smaller-budget" ? RemoteErrorCode.IncompatibleManifest
            : RemoteErrorCode.ProtocolError, result.Error);
        Assert.AreEqual(0, reads);
        Assert.AreEqual(0, (await fixture.Data.EnumerateAsync(8, null, token)).Records!.Length);
    }

    [TestMethod]
    [DataRow("new-manifest")]
    [DataRow("smaller-frame")]
    [DataRow("wrong-release")]
    [DataRow("expired-while-processing")]
    [DataRow("close-after-send")]
    public async Task InlineRead_OnlyWarmBoundPeersReceiveTermsAndSocketLossNeverReplays(string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var certificates = new TestCertificates();
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int logins = 0;
        var client = new TcpStoreClientOptions
        {
            Host = "127.0.0.1", Port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port, TargetHost = "localhost",
            StoreAlias = "people", Manifest = TcpRepositoryTests.Manifest(),
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, UseConnectionLogin = true, UseInlineReads = true,
            CredentialsProvider = new UsernamePasswordCredentialsProvider("alice", _ =>
            {
                Interlocked.Increment(ref logins);
                return ValueTask.FromResult(Password);
            }),
            ExpectedAccountIdentity = new("trusted", "alice"), ExpectedScopeIdentity = DataAccessScope.Unrestricted.Identity,
            ServerCertificateValidation = certificates.ValidateServer, NegotiateKeyedReads = true,
            PrepareInlineRead = (_, _) => new() { Command = EncodedStoreCommand.GetMany, Keys = [RepositoryRevisionStore.ClockKey, "private"] }
        };
        async Task ServeAsync()
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            using var tls = new SslStream(peer.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificates.Server,
                ApplicationProtocols = RepositoryLeaseProtocol.Offer(true)
            }, token);
            for (int i = 0; i < 2; i++)
            {
                var hello = await TransportFrameCodec.ReadAsync(tls, client.Limits, token);
                Assert.IsNotNull(hello);
                if (i == 0) Assert.IsNotNull(hello.AccessToken);
                else Assert.IsNull(hello.AccessToken);
                var attached = i == 1 && scenario is "close-after-send" or "wrong-release" or "expired-while-processing";
                if (attached)
                {
                    Assert.AreEqual("private", hello.Request?.Keys?.Last());
                    if (scenario == "close-after-send") return;
                }
                else
                {
                    Assert.IsNull(hello.Request);
                    Assert.AreEqual(0, hello.TimeoutMilliseconds);
                }
                var limits = scenario == "smaller-frame" ? client.Limits with { MaximumFrameBytes = 16384, MaximumPayloadBytes = 8192 } : client.Limits;
                await TransportFrameCodec.WriteAsync(tls, new()
                {
                    Kind = WireMessageKind.HelloResult, CorrelationId = 1, AuthenticationMode = TcpStoreAuthenticationMode.Provider,
                    ScopeIdentity = client.ExpectedScopeIdentity, Limits = limits, Manifest = hello.Manifest,
                    AccessToken = System.Text.Json.JsonSerializer.Serialize(client.ExpectedAccountIdentity),
                    Capabilities = hello.Capabilities, Features = hello.Features
                }, limits, token);
                if (attached)
                {
                    await TransportFrameCodec.WriteAsync(tls, new()
                    {
                        Kind = WireMessageKind.Response, CorrelationId = 2, Response = new() { Records = [] }
                    }, limits, token);
                    var receipt = scenario == "wrong-release" ? RepositoryLeaseProtocol.Released(7, 5000)
                        : RepositoryLeaseProtocol.Released(3, 1);
                    await TransportFrameCodec.WriteAsync(tls, receipt, limits, token);
                    Assert.IsNull(await TransportFrameCodec.ReadAsync(tls, limits, token));
                    return;
                }
                Assert.AreEqual(RepositoryLeaseProtocol.Release(2), await TransportFrameCodec.ReadAsync(tls, limits, token));
                await TransportFrameCodec.WriteAsync(tls, RepositoryLeaseProtocol.Released(2, i == 0 ? 5000 : 0), limits, token);
            }
        }
        var server = ServeAsync();
        using var sessions = new TcpRepositorySessions();
        await using (var lease = await sessions.OpenAsync(client, token)) await lease.CompleteAsync(token);
        if (scenario == "close-after-send")
        {
            await Assert.ThrowsAsync<IOException>(async () => await sessions.OpenAsync(client, token));
            Assert.IsFalse(listener.Pending());
        }
        else
        {
            var next = scenario == "new-manifest" ? client with { Manifest = client.Manifest with { ContractVersion = "9.9.9" } } : client;
            await using var lease = await sessions.OpenAsync(next, token);
            if (scenario is "wrong-release" or "expired-while-processing")
            {
                var results = await lease.ExecuteAsync(lease.AttachedRead!, token);
                Assert.AreEqual(0, results.Records!.Length);
                if (scenario == "expired-while-processing") await Task.Delay(25, token);
            }
            await lease.CompleteAsync(token);
        }
        await server;
        Assert.AreEqual(1, logins);
    }
    [TestMethod]
    [DataRow(false, "release")]
    [DataRow(true, "release")]
    [DataRow(false, "deny")]
    [DataRow(true, "deny")]
    [DataRow(false, "timeout")]
    [DataRow(true, "timeout")]
    [DataRow(false, "shutdown")]
    [DataRow(true, "shutdown")]
    [DataRow(true, "disable")]
    [DataRow(true, "expire")]
    [DataRow(false, "immediate")]
    [DataRow(true, "immediate")]
    public Task InlineRead_ExclusiveWaitRechecksAccessAndCannotLeakTheScope(bool partitioned, string action)
        => ExerciseWaitAsync(partitioned, action, inline: true);

    [TestMethod]
    [DataRow(false, "release")]
    [DataRow(true, "release")]
    [DataRow(false, "deny")]
    [DataRow(true, "deny")]
    [DataRow(false, "timeout")]
    [DataRow(true, "timeout")]
    [DataRow(false, "shutdown")]
    [DataRow(true, "shutdown")]
    [DataRow(true, "disable")]
    [DataRow(true, "expire")]
    [DataRow(false, "immediate")]
    [DataRow(true, "immediate")]
    public Task RepositoryRenewal_WaitRechecksAccessBeforeAnyCommand(bool partitioned, string action)
        => ExerciseWaitAsync(partitioned, action, inline: false);

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task RepositoryRenewal_InlineRead_QueuedCallerObservesTheCommittedRevision(bool partitioned, bool staleWriter)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        await using var fixture = await Fixture.Open(_root, partitioned
            ? DatabaseAccountMode.MultipleAccounts : DatabaseAccountMode.SingleAccount);
        var settings = fixture.Host();
        var store = new MonitoredStore(fixture.Data);
        var registration = new TcpStoreRegistration("people", TcpRepositoryTests.Manifest(), store)
            .WithServerSearch(new TcpRepositoryTests.PersonConfig(),
                new BinaryObjectSerializer<IRemotePerson>(runtimeTypeAllowlist: new(typeof(RemotePerson))));
        await using var host = await TcpStoreHost.StartAsync(settings with
        {
            AllowConnectionLogin = true,
            MaximumInlineReadWait = TimeSpan.FromSeconds(1),
            MaximumRepositoryLeaseWait = TimeSpan.FromSeconds(1),
            DefaultAccessPolicy = partitioned ? settings.DefaultAccessPolicy : null,
            Stores = [registration]
        });
        var options = fixture.Client(host, "admin") with { UseConnectionLogin = true, UseInlineReads = true };
        await using var first = OpenTyped(options);
        await using var second = OpenTyped(options);
        var original = await first.SaveAsync(new RemotePerson { Name = "before", Score = 1 }, token);
        var id = original.Envelope!.EnvelopeCacheKey;
        var snapshot = await second.GetByRecordIdAsync(id, token);
        Assert.IsNotNull(snapshot);
        original.Name = "published";
        original.Score = 80;
        Assert.IsNull(await second.SearchFirstAsync(x => x.Score >= 75, token));
        Assert.AreEqual("before", (await second.SearchFirstAsync(x => x.Score < 75, token))!.Name);

        // Pause the first client inside the lease, immediately before durable publication.
        // The next client must validate against the result of this commit after admission.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batches = 0;
        store.BeforeBatch = async ct =>
        {
            Interlocked.Increment(ref batches);
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
        };
        var saving = first.SaveAsync(original, token).AsTask();
        async Task ObserveAsync()
        {
            if (staleWriter)
            {
                snapshot.Name = "stale";
                snapshot.Score = 2;
                var conflict = await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(
                    async () => await second.SaveAsync(snapshot, token));
                Assert.IsTrue(conflict.ExpectedRevision < conflict.CurrentRevision);
            }
            else
            {
                var match = await second.SearchFirstAsync(x => x.Score >= 75, token);
                Assert.IsNotNull(match);
                Assert.AreEqual("published", match.Name);
                Assert.AreEqual(80, match.Score);
                Assert.AreEqual("before", snapshot.Name);
                Assert.AreEqual(1, snapshot.Score);
            }
        }
        Task queued;
        try
        {
            await Task.WhenAny(entered.Task, saving).WaitAsync(token);
            if (saving.IsCompleted) await saving;
            Assert.IsTrue(entered.Task.IsCompleted);
            queued = ObserveAsync();
            int Waiting() => staleWriter ? host.WaitingRepositoryLeases : host.WaitingInlineReads;
            while (Waiting() == 0 && !queued.IsCompleted) await Task.Delay(1, token);
            Assert.AreEqual(1, Waiting());
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(saving, queued);
        Assert.AreEqual(1, batches);
        Assert.IsNull(await second.SearchFirstAsync(x => x.Score < 75, token));
        Assert.AreEqual(id, (await second.SearchFirstAsync(x => x.Score >= 75, token))!.Envelope!.EnvelopeCacheKey);
        Assert.AreEqual("published", (await second.GetByRecordIdAsync(id, token))!.Name);
        Assert.AreEqual(0, host.WaitingRepositoryLeases);
        Assert.AreEqual(0, host.WaitingInlineReads);
    }

    private async Task ExerciseWaitAsync(bool partitioned, string action, bool inline)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var clock = new LoginClock();
        await using var fixture = await Fixture.Open(_root, partitioned
            ? DatabaseAccountMode.MultipleAccounts : DatabaseAccountMode.SingleAccount, clock: clock);
        var settings = fixture.Host();
        var admin = await fixture.Provider.AuthenticateAsync(await fixture.Credentials("admin").GetCredentialsAsync(token));
        var account = partitioned ? await fixture.Provider.CreateAsync("alice", Password, admin) : null;
        var user = partitioned ? "alice" : "admin";
        var allow = true;
        var storage = new MonitoredStore(fixture.Data);
        var limit = TimeSpan.FromMilliseconds(action switch { "timeout" => 25, "immediate" => 0, _ => 1000 });
        var otherLimit = action == "immediate" ? TimeSpan.FromSeconds(1) : TimeSpan.Zero;
        await using var host = await TcpStoreHost.StartAsync(settings with
        {
            AllowConnectionLogin = true,
            MaximumInlineReadWait = inline ? limit : otherLimit,
            MaximumRepositoryLeaseWait = inline ? otherLimit : limit,
            TimeProvider = clock,
            DefaultAccessPolicy = partitioned ? settings.DefaultAccessPolicy : null,
            AuthorizeIdentity = (identity, alias, mask) => Volatile.Read(ref allow)
                && settings.AuthorizeIdentity!(identity, alias, mask),
            Stores = [new("people", TcpRepositoryTests.Manifest(), storage)]
        });
        int Waiting() => inline ? host.WaitingInlineReads : host.WaitingRepositoryLeases;
        var request = new EncodedStoreRequest { Command = EncodedStoreCommand.GetMany, Keys = [RepositoryRevisionStore.ClockKey, "sample"] };
        var options = fixture.Client(host, user) with
        {
            UseConnectionLogin = true, UseInlineReads = true, NegotiateKeyedReads = true,
            PrepareInlineRead = inline ? (_, _) => request : null
        };
        using var reader = new TcpRepositorySessions();
        using var holder = new TcpRepositorySessions();
        await using (var login = await reader.OpenAsync(options, token))
        {
            options = options with { ExpectedAccountIdentity = login.AccountIdentity, ExpectedScopeIdentity = login.ScopeIdentity };
            await login.CompleteAsync(token);
        }
        await using var owner = await holder.OpenAsync(options, token);
        var calls = 0;
        storage.OnRead = request =>
        {
            if (request.Command == EncodedStoreCommand.GetMany) Interlocked.Increment(ref calls);
        };
        var attempt = reader.OpenAsync(options, token).AsTask();
        if (action is "timeout" or "immediate")
        {
            var busy = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await attempt);
            Assert.AreEqual(RemoteErrorCode.Busy, busy.Code);
            Assert.AreEqual(0, Waiting());
            Assert.AreEqual(0, calls);
            // A timed-out waiter must not release the original owner's lock.
            Assert.IsNull(await owner.GetAsync("sample", token));
            await owner.CompleteAsync(token);
        }
        else
        {
            while (Waiting() == 0 && !attempt.IsCompleted) await Task.Delay(1, token);
            Assert.AreEqual(1, Waiting());
            Assert.AreEqual(0, inline ? host.WaitingRepositoryLeases : host.WaitingInlineReads);
            Assert.AreEqual(0, calls);
            if (action == "shutdown")
            {
                await host.DisposeAsync();
                try
                {
                    await using var unexpected = await attempt;
                    Assert.Fail("A waiting read cannot be admitted after shutdown.");
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
                Assert.AreEqual(0, Waiting());
                Assert.AreEqual(0, calls);
                return;
            }
            if (action == "expire") Volatile.Write(ref clock.Seconds, 301);
            if (action == "deny") Volatile.Write(ref allow, false);
            if (action == "disable") await fixture.Provider.SetDisabledAsync(account!.Subject, true, admin);
            await owner.CompleteAsync(token);
            if (action is "deny" or "disable" or "expire")
            {
                var rejected = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await attempt);
                Assert.AreEqual(RemoteErrorCode.Unauthorized, rejected.Code);
                Assert.AreEqual(0, calls);
                Volatile.Write(ref allow, true);
                if (action == "disable") await fixture.Provider.SetDisabledAsync(account!.Subject, false, admin);
            }
            else
            {
                await using var resumed = await attempt;
                Assert.AreEqual(inline, resumed.AttachedRead is not null);
                await resumed.ExecuteAsync(resumed.AttachedRead ?? request, token);
                await resumed.CompleteAsync(token);
                Assert.AreEqual(1, calls);
            }
        }
        Assert.AreEqual(0, host.WaitingInlineReads);
        Assert.AreEqual(0, host.WaitingRepositoryLeases);
        // A fresh owner can still take the same scope after success, timeout or denial.
        await using var fresh = await TcpEncodedEnvelopeStore.ConnectAsync(fixture.Client(host, user), token);
        Assert.IsNull(await fresh.GetAsync("sample", token));
    }

    [TestMethod]
    public async Task InlineRead_WaitIsOptInAndMustFitTheHostTimeouts()
    {
        await using var fixture = await Fixture.Open(_root);
        var settings = fixture.Host();
        Assert.AreEqual(TimeSpan.Zero, settings.MaximumInlineReadWait);
        Assert.AreEqual(TimeSpan.Zero, settings.MaximumRepositoryLeaseWait);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await TcpStoreHost.StartAsync(settings with
            { MaximumRepositoryLeaseWait = TimeSpan.FromMilliseconds(25) }));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await TcpStoreHost.StartAsync(settings with
            { MaximumInlineReadWait = TimeSpan.FromMilliseconds(25) }));
        foreach (var wait in new[] { -1, 0.5, 1001 })
        {
            await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () => await TcpStoreHost.StartAsync(settings with
                { AllowConnectionLogin = true, MaximumInlineReadWait = TimeSpan.FromMilliseconds(wait) }));
            await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () => await TcpStoreHost.StartAsync(settings with
                { AllowConnectionLogin = true, MaximumRepositoryLeaseWait = TimeSpan.FromMilliseconds(wait) }));
        }
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () => await TcpStoreHost.StartAsync(settings with
            { AllowConnectionLogin = true, MaximumInlineReadWait = TimeSpan.FromMilliseconds(10), HandshakeTimeout = TimeSpan.FromMilliseconds(10) }));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () => await TcpStoreHost.StartAsync(settings with
            { AllowConnectionLogin = true, MaximumRepositoryLeaseWait = TimeSpan.FromMilliseconds(10), MaximumOperationTimeout = TimeSpan.FromMilliseconds(10) }));
    }
}
