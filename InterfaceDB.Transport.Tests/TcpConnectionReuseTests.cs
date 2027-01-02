// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private sealed class ConnectionCounts : IDatabaseTelemetry
    {
        private int _opened, _active;
        public int Opened => Volatile.Read(ref _opened);
        public int Active => Volatile.Read(ref _active);
        public bool IsEnabled => true;
        public void TryRecord(in DatabaseObservation observation) { }
        public void AdjustGauge(DatabaseGauge gauge, long delta)
        {
            if (gauge != DatabaseGauge.Connections) return;
            if (delta > 0) Interlocked.Increment(ref _opened);
            Interlocked.Add(ref _active, (int)delta);
        }
    }

    private sealed class ValidationCounts(IAccessTokenValidator validator) : IAccessTokenValidator
    {
        private int _checks;
        public int Checks => Volatile.Read(ref _checks);
        public ValueTask<AuthenticatedIdentity> ValidateAsync(string token, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _checks);
            return validator.ValidateAsync(token, cancellationToken);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Reuse_SequentialOperationsUseOneSocketAndFreshAuthenticationPerLease(bool recordAccess)
    {
        var counts = new ConnectionCounts();
        var validation = new ValidationCounts(_validator);
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var server = HostOptions(store) with { Telemetry = counts, TokenValidator = validation };
        if (recordAccess) server = server with { Stores = [ProfileRegistration(store)] };
        await using var host = await TcpStoreHost.StartAsync(server);
        var options = recordAccess ? Profiles(host) : Options(host, Token("parent-a"));
        await using (var client = new TcpRepository<IRemotePerson>(options))
        {
            var value = await client.SaveAsync(new RemotePerson { Name = "first" });
            int opened = counts.Opened, checks = validation.Checks;
            var id = value.Envelope!.EnvelopeCacheKey;
            Assert.AreEqual("first", (await client.GetByRecordIdAsync(id))!.Name);
            value.Name = "second";
            await client.SaveAsync(value);
            Assert.AreEqual("second", (await client.QuerySingleAsync(_ => true)).Name);
            Assert.AreEqual(opened, counts.Opened, "The typed connection must survive the completed operation.");
            Assert.AreEqual(checks + 3, validation.Checks, "A warm TLS socket is not an authorization grant.");
        }
        await Until(() => Task.FromResult(counts.Active == 0));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Reuse_SameScopeWritersReleaseExclusivityBeforeReturning(bool partitioned)
    {
        var counts = new ConnectionCounts();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            Telemetry = counts, DefaultAccessPolicy = partitioned ? new SubjectDataAccessPolicy() : null
        });
        await using var one = Client(host, "parent-a");
        await using var two = Client(host, "parent-a");
        await Seed(one, "record", 1);
        var update = await two.GetByRecordIdAsync("record");
        int opened = counts.Opened;
        update!.Score++;
        await two.SaveAsync(update);
        Assert.AreEqual(2, (await one.GetByRecordIdAsync("record"))!.Score);
        Assert.AreEqual(2, (await two.QuerySingleAsync(_ => true)).Score);
        Assert.AreEqual(opened, counts.Opened);
    }

    [TestMethod]
    [DataRow("expired")]
    [DataRow("scope")]
    [DataRow("audience")]
    public async Task Reuse_NewTokenMustPassValidationAndAuthorization(string defect)
    {
        var counts = new ConnectionCounts();
        var validation = new ValidationCounts(_validator);
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
            { Telemetry = counts, TokenValidator = validation });
        var tokens = new SwitchingTokenProvider(Token("alice"));
        var options = Options(host, tokens.Token);
        await using var client = new TcpRepository<IRemotePerson>(options with
            { Connection = options.Connection with { TokenProvider = tokens } });
        await Seed(client, "record", 1);
        int opened = counts.Opened, checks = validation.Checks;
        tokens.Token = Token("alice", additionalClaims: new() { ["jti"] = "renewed" });
        Assert.AreEqual(1, (await client.GetByRecordIdAsync("record"))!.Score);
        tokens.Token = Token("alice", defect);
        await Rejected(RemoteErrorCode.Unauthorized, async () => await Seed(client, "denied", 2));
        Assert.AreEqual(checks + 2, validation.Checks, "A rejected authentication must never be retried.");
        Assert.AreEqual(opened, counts.Opened);
        tokens.Token = Token("alice");
        Assert.IsNull(await client.GetByRecordIdAsync("denied"));
        Assert.AreEqual(opened + 1, counts.Opened, "A rejected admission must retire the connection.");
        tokens.Token = Token("bob");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await client.GetByRecordIdAsync("record"));
        await Until(() => Task.FromResult(counts.Active == 0));
    }

    [TestMethod]
    [DataRow(false, 3)]
    [DataRow(true, 0)]
    public async Task Reuse_RequiresBothPeers_OneShotRemainsAvailable(bool clientReuse, int idleSlots)
    {
        var counts = new ConnectionCounts();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
            { Telemetry = counts, MaximumIdleConnections = idleSlots });
        var options = Options(host, Token("user"));
        await using var client = new TcpRepository<IRemotePerson>(options with
            { Connection = options.Connection with { ReuseRepositoryConnections = clientReuse } });
        await Seed(client, "record", 1);
        int opened = counts.Opened;
        Assert.AreEqual(1, (await client.GetByRecordIdAsync("record"))!.Score);
        Assert.IsTrue(await client.DeleteAsync(await client.QuerySingleAsync(_ => true)));
        Assert.AreEqual(opened + 3, counts.Opened);
        await Until(() => Task.FromResult(counts.Active == 0));
    }

    [TestMethod]
    public async Task Reuse_PreservesSubscriptionAndNewAdmissionCapacity()
    {
        var counts = new ConnectionCounts();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var options = HostOptions(store) with { Telemetry = counts, MaximumConnections = 3, MaximumSubscriptions = 1 };
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () =>
            await TcpStoreHost.StartAsync(options with { MaximumIdleConnections = 2 }));
        await using var host = await TcpStoreHost.StartAsync(options);
        await using var one = Client(host, "alice");
        await using var two = Client(host, "alice");
        await Seed(one, "record", 1);
        var delivery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = one.SubscribeChanges(() => { delivery.TrySetResult(); return ValueTask.CompletedTask; });
        await subscription.Ready.WaitAsync(TimeSpan.FromSeconds(5));
        await Seed(two, "record2", 2);
        await delivery.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Until(() => Task.FromResult(counts.Active == 2));
        int opened = counts.Opened;
        Assert.AreEqual(2, (await one.GetByRecordIdAsync("record2"))!.Score);
        Assert.AreEqual(opened, counts.Opened);
        Assert.AreEqual(1, (await two.GetByRecordIdAsync("record"))!.Score);
        Assert.AreEqual(opened + 1, counts.Opened, "No extra idle slot should be allocated.");
    }

    [TestMethod]
    public async Task Reuse_ConnectionLostWhileIdleReopensAndAuthenticatesBeforeWrite()
    {
        var counts = new ConnectionCounts();
        var validation = new ValidationCounts(_validator);
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var server = HostOptions(store) with { Telemetry = counts, TokenValidator = validation };
        await using var host = await TcpStoreHost.StartAsync(server);
        await using var client = Client(host, "alice");
        await Seed(client, "before", 1);
        var endpoint = host.LocalEndPoint;
        await host.DisposeAsync();
        Assert.AreEqual(0, counts.Active);
        int opened = counts.Opened, checks = validation.Checks;
        await using var restarted = await TcpStoreHost.StartAsync(server with { ListenEndPoint = endpoint });
        await Seed(client, "after", 2);
        Assert.AreEqual(opened + 1, counts.Opened);
        Assert.AreEqual(checks + 1, validation.Checks);
        Assert.AreEqual(2, (await client.GetByRecordIdAsync("after"))!.Score);
        Assert.AreEqual(1, (await client.GetByRecordIdAsync("before"))!.Score);
    }

    [TestMethod]
    public async Task Reuse_AbandonedRevisionReservationCannotCrossLeases()
    {
        var counts = new ConnectionCounts();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Telemetry = counts });
        var options = Options(host, Token("alice")).Connection with
        {
            ExpectedScopeIdentity = DataAccessScope.Partitioned(Issuer, "alice").Identity
        };
        using var sessions = new TcpRepositorySessions();
        await using (var first = await sessions.OpenAsync(options, default))
        {
            await first.ExecuteAsync(new() { Command = EncodedStoreCommand.ReserveRevisions, PageSize = 1 });
            await first.CompleteAsync(default);
        }
        await using var second = await sessions.OpenAsync(options, default);
        Assert.AreEqual(1, counts.Opened);
        await second.PutAsync("plain", [1]);
        Assert.IsNull(await second.GetAsync(RepositoryRevisionStore.ClockKey));
    }

    [TestMethod]
    public async Task Reuse_ServerBindsTheAccountEvenOnUnrestrictedData()
    {
        var counts = new ConnectionCounts();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Telemetry = counts, DefaultAccessPolicy = null });
        var credentials = new SwitchingTokenProvider(Token("alice"));
        var options = Options(host, credentials.Token).Connection with
        {
            TokenProvider = credentials, ExpectedScopeIdentity = DataAccessScope.Unrestricted.Identity
        };
        // Exercise the host boundary directly, without the typed client's account guard.
        using var sessions = new TcpRepositorySessions();
        await using (var first = await sessions.OpenAsync(options, default))
            await first.CompleteAsync(default);
        credentials.Token = Token("bob");
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
        {
            await using var denied = await sessions.OpenAsync(options, default);
        });
        Assert.AreEqual(1, counts.Opened);
        await Until(() => Task.FromResult(counts.Active == 0));
    }

    [TestMethod]
    public async Task Reuse_ProviderRechecksCurrentLoginEvenWhenTheFamilyStaysTheSame()
    {
        var counts = new ConnectionCounts();
        var directory = new DirectoryAuthentication();
        var login = new DirectoryLogin("alice");
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, AuthenticationProvider = directory,
            TokenValidator = null, AuthorizeIdentity = (identity, _, _) => identity.SecurityIdentity is not null,
            DefaultAccessPolicy = new DelegateDataAccessPolicy(ctx => ctx.Identity?.SecurityIdentity is { } actor
                ? DataAccessScope.Partitioned(actor.Authority, actor.Memberships["Family"].Single()) : null),
            Telemetry = counts
        });
        var options = Options(host, "unused");
        await using var client = new TcpRepository<IRemotePerson>(options with
        {
            Connection = options.Connection with { TokenProvider = null, AuthenticationMode = TcpStoreAuthenticationMode.Provider,
                CredentialsProvider = login, AccountSession = login }
        });
        await Seed(client, "one", 1);
        int opened = counts.Opened;
        Assert.AreEqual(1, (await client.GetByRecordIdAsync("one"))!.Score);
        login.User = "bob";
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await Seed(client, "denied", 2));
        Assert.AreEqual(opened, counts.Opened);
        login.User = "alice";
        Assert.IsNull(await client.GetByRecordIdAsync("denied"));
        directory.Valid = false;
        await Rejected(RemoteErrorCode.Unauthorized, async () => await client.GetByRecordIdAsync("one"));
        await Until(() => Task.FromResult(counts.Active == 0));
    }

    [TestMethod]
    public async Task Reuse_UncertainWriteOnWarmSocketIsDiscardedAndNeverReplayed()
    {
        var counts = new ConnectionCounts();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var dropped = new DropAcknowledgement(store);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(dropped) with { Telemetry = counts });
        await using var client = Client(host, "alice");
        await client.InitializeAsync();
        int opened = counts.Opened;
        await Assert.ThrowsExactlyAsync<RemoteRepositoryCommitOutcomeUnknownException>(
            async () => await client.SaveAsync(new RemotePerson { Name = "once" }));
        Assert.AreEqual(opened, counts.Opened);
        Assert.AreEqual("once", (await client.QuerySingleAsync(_ => true)).Name);
        Assert.AreEqual(1, dropped.Mutations);
        Assert.AreEqual(opened + 1, counts.Opened);
    }

    [TestMethod]
    public async Task Reuse_CancelledBusyAdmissionDoesNotSendTheMutation()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await Host(store);
        var options = Options(host, Token("alice"));
        var policy = new WaitingAdmissionPolicy();
        await using var client = new TcpRepository<IRemotePerson>(options with { AdmissionRetryPolicy = policy });
        await client.InitializeAsync();
        await using (var held = await TcpEncodedEnvelopeStore.ConnectAsync(options.Connection))
        {
            using var stop = new CancellationTokenSource();
            var write = client.SaveAsync(new RemotePerson { Name = "denied" }, stop.Token).AsTask();
            await policy.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stop.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => write);
            Assert.AreEqual(1, policy.Attempts);
        }
        // A separate reader uses the normal bounded Busy retry policy during disconnect.
        await using var check = Client(host, "alice");
        Assert.IsNull(await check.QueryFirstAsync(_ => true));
    }

    private sealed class RouteForLease : INetworkManager
    {
        public bool Available = true;
        public NetworkRoute? GetRoute(NetworkFlow flow) => Available ? new NetworkRoute(flow) : null;
    }

    [TestMethod]
    public async Task Reuse_UnavailableRouteCannotUseIdleTransport()
    {
        var counts = new ConnectionCounts();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Telemetry = counts });
        var route = new RouteForLease();
        var routing = new TcpRouteBinding(new("phone", "host", "people"), new Dictionary<string, DnsEndPoint>()) { Manager = route };
        var options = Options(host, Token("alice"));
        await using var client = new TcpRepository<IRemotePerson>(options with { Connection = options.Connection with { Routing = routing } });
        await Seed(client, "one", 1);
        int opened = counts.Opened;
        route.Available = false;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await Seed(client, "blocked", 2));
        await Until(() => Task.FromResult(counts.Active == 0));
        route.Available = true;
        Assert.IsNull(await client.GetByRecordIdAsync("blocked"));
        Assert.AreEqual(opened + 1, counts.Opened);
    }

    [TestMethod]
    public async Task Reuse_AbsoluteLifetimeCannotBeExtendedByFreshLogins()
    {
        var counts = new ConnectionCounts();
        var clock = new LeaseClock();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
            { Telemetry = counts, TimeProvider = clock, MaximumSessionLifetime = TimeSpan.FromMinutes(1) });
        await using var client = Client(host, "alice");
        await Seed(client, "one", 1);
        int opened = counts.Opened;
        clock.AdvanceSeconds(35);
        Assert.AreEqual(1, (await client.GetByRecordIdAsync("one"))!.Score);
        Assert.AreEqual(opened, counts.Opened);
        clock.AdvanceSeconds(30);
        Assert.AreEqual(1, (await client.GetByRecordIdAsync("one"))!.Score);
        Assert.AreEqual(opened + 1, counts.Opened);
    }

    private sealed class LeaseClock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UtcNow.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void AdvanceSeconds(int seconds) => Interlocked.Add(ref _ticks, seconds * TimeSpan.TicksPerSecond);
    }

    [TestMethod]
    public async Task Reuse_IdleTimeoutReturnsCapacityAndRequiresANewSocket()
    {
        var counts = new ConnectionCounts();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
            { Telemetry = counts, IdleTimeout = TimeSpan.FromMilliseconds(600) });
        await using var client = Client(host, "alice");
        await Seed(client, "one", 1);
        int opened = counts.Opened;
        await Until(() => Task.FromResult(counts.Active == 0));
        Assert.AreEqual(1, (await client.GetByRecordIdAsync("one"))!.Score);
        Assert.AreEqual(opened + 1, counts.Opened);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Reuse_LostOrMismatchedReleaseCannotUndoAnAcknowledgedWrite(bool mismatch)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = stop.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var limits = new TransportLimits();
        async Task ServeAsync()
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            using var stream = new SslStream(peer.GetStream());
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _certificates.Server, ApplicationProtocols = RepositoryLeaseProtocol.Offer(true)
            }, token);
            var hello = await TransportFrameCodec.ReadAsync(stream, limits, token);
            await TransportFrameCodec.WriteAsync(stream, new()
            {
                Kind = WireMessageKind.HelloResult, CorrelationId = 1, AuthenticationMode = TcpStoreAuthenticationMode.JwtBearer,
                Manifest = Manifest(), Limits = limits, ScopeIdentity = DataAccessScope.Unrestricted.Identity,
                Capabilities = hello!.Capabilities
            }, limits, token);
            var put = await TransportFrameCodec.ReadAsync(stream, limits, token);
            Assert.AreEqual(EncodedStoreCommand.Put, put!.Request!.Command);
            await TransportFrameCodec.WriteAsync(stream, new()
            {
                Kind = WireMessageKind.Response, CorrelationId = put.CorrelationId, Response = new() { AffectedCount = 1 }
            }, limits, token);
            Assert.AreEqual(RepositoryLeaseProtocol.Release(3), await TransportFrameCodec.ReadAsync(stream, limits, token));
            if (mismatch)
                await TransportFrameCodec.WriteAsync(stream, RepositoryLeaseProtocol.Released(2, 1000), limits, token);
        }

        var server = ServeAsync();
        var client = new TcpStoreClientOptions
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, TargetHost = "localhost",
            StoreAlias = "people", Manifest = Manifest(), ServerCertificateValidation = _certificates.ValidateServer,
            AuthenticationMode = TcpStoreAuthenticationMode.JwtBearer, TokenProvider = new FixedAccessTokenProvider(new AccessToken(Token("alice")))
        };
        var parked = false;
        await using (ITcpRepositoryLease session = await TcpEncodedEnvelopeStore.OpenRepositoryLeaseAsync(client, null,
            (transport, _) => { parked = true; transport.Dispose(); }, token))
        {
            await session.PutAsync("one", [1], token);
            await session.CompleteAsync(token);
        }
        await server.WaitAsync(token);
        Assert.IsFalse(parked);
    }
}
