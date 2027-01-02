// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Accounts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    private static TcpRepository<IRemotePerson> OpenTyped(TcpStoreClientOptions connection) => new(new()
    {
        Connection = connection, Contract = new TcpRepositoryTests.PersonConfig(), RuntimeTypes = new(typeof(RemotePerson))
    });

    [TestMethod]
    public async Task WarmRecordReadsPreserveRevisionAndReturnIsolatedAttachedValues()
    {
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        await using var host = await TcpStoreHost.StartAsync(fixture.Host() with { AllowConnectionLogin = true });
        await using var db = OpenTyped(fixture.Client(host, "admin") with { UseConnectionLogin = true });
        var saved = await db.SaveAsync(new RemotePerson { Name = "stored" });
        var key = saved.Envelope!.EnvelopeCacheKey;
        var revision = saved.Envelope.RevisionTimestampUtcMicroseconds;

        var first = await db.GetByRecordIdAsync(key);
        Assert.IsNotNull(first);
        first.Name = "unsaved";
        Assert.IsNull(await db.GetByRecordIdAsync(key + "-missing"));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => db.GetByRecordIdAsync(key, cancelled.Token).AsTask());

        var second = await db.GetByRecordIdAsync(key);
        Assert.IsNotNull(second);
        Assert.AreEqual("stored", second.Name);
        Assert.AreNotSame(first, second);
        Assert.AreNotSame(first.Envelope, second.Envelope);
        Assert.AreSame(second, second.Envelope!.ObjectInstance);
        Assert.AreEqual(key, second.Envelope.EnvelopeCacheKey);
        Assert.AreEqual(revision, second.Envelope.RevisionTimestampUtcMicroseconds);
        second.Name = "committed";
        await db.SaveAsync(second);
        var latest = await db.GetByRecordIdAsync(key);
        Assert.AreEqual("committed", latest!.Name);
        Assert.IsGreaterThan(revision, latest.Envelope!.RevisionTimestampUtcMicroseconds);
    }

    private sealed class LoginGuard(AccountIdentity expected) : IClientAccountSession
    {
        public AccountIdentity? Current { get; set; } = expected;
        public bool Offline { get; set; }
        public ValueTask<AccountIdentity?> GetCurrentAccountAsync(CancellationToken cancellationToken = default)
            => Offline ? throw new EndOfStreamException("Account session unavailable.") : ValueTask.FromResult(Current);
    }

    private sealed class LoginClock : TimeProvider
    {
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
        public int Seconds;
        public override DateTimeOffset GetUtcNow() => _start.AddSeconds(Volatile.Read(ref Seconds));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task ConnectionLogin_RequiresBothPeersAndReleasesTheStoreForOtherClients(bool server, bool client)
    {
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var allow = true;
        var configured = fixture.Host();
        await using var host = await TcpStoreHost.StartAsync(configured with
        {
            AllowConnectionLogin = server, DefaultAccessPolicy = null,
            AuthorizeIdentity = (user, name, mask) => Volatile.Read(ref allow) && configured.AuthorizeIdentity!(user, name, mask)
        });
        var calls = 0;
        var options = fixture.Client(host, "admin") with
        {
            UseConnectionLogin = client, CredentialsProvider = new UsernamePasswordCredentialsProvider("admin", token =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult(Password);
            })
        };
        await using var first = OpenTyped(options);
        var row = await first.SaveAsync(new RemotePerson { Name = "first" });
        var initial = calls;
        Assert.IsTrue(initial > 0);
        await using (var second = OpenTyped(fixture.Client(host, "admin")))
        {
            var edit = (await second.GetByRecordIdAsync(row.Envelope!.EnvelopeCacheKey))!;
            edit.Name = "updated";
            await second.SaveAsync(edit);
        }
        Assert.AreEqual("updated", (await first.GetByRecordIdAsync(row.Envelope!.EnvelopeCacheKey))!.Name);
        Assert.AreEqual("updated", (await first.QuerySingleAsync(_ => true)).Name);
        Assert.AreEqual(initial + (server && client ? 0 : 2), calls);
        Volatile.Write(ref allow, false);
        var rejected = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await first.QuerySingleAsync(_ => true));
        Assert.AreEqual(RemoteErrorCode.Unauthorized, rejected.Code);
        var beforeReconnect = calls;
        Volatile.Write(ref allow, true);
        Assert.AreEqual("updated", (await first.QuerySingleAsync(_ => true)).Name);
        Assert.AreEqual(beforeReconnect + 1, calls, "Rejection closes the connection. A new one requires a password.");
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    [DataRow(false, true)]
    public async Task ConnectionLogin_RejectsRevokedAccountOrPasswordChangeBeforeNextLease(bool disable, bool inline)
    {
        await using var fixture = await Fixture.Open(_root);
        var admin = await fixture.Provider.AuthenticateAsync(await fixture.Credentials("admin").GetCredentialsAsync());
        var alice = await fixture.Provider.CreateAsync("alice", Password, admin);
        var actor = await fixture.Provider.AuthenticateAsync(await fixture.Credentials("alice").GetCredentialsAsync());
        await using var host = await TcpStoreHost.StartAsync(fixture.Host() with { AllowConnectionLogin = true });
        int count = 0;
        await using var db = OpenTyped(fixture.Client(host, "alice") with
        {
            UseConnectionLogin = true, UseInlineReads = inline, CredentialsProvider = new UsernamePasswordCredentialsProvider("alice", _ =>
            {
                count++;
                return ValueTask.FromResult(Password);
            })
        });
        var row = await db.SaveAsync(new RemotePerson { Name = "private" });
        var logins = count;
        if (disable) await fixture.Provider.SetDisabledAsync(alice.Subject, true, admin);
        else await fixture.Provider.ChangePasswordAsync(Password, Password + ".changed", actor);
        var error = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () =>
            await db.GetByRecordIdAsync(row.Envelope!.EnvelopeCacheKey));
        Assert.AreEqual(RemoteErrorCode.Unauthorized, error.Code);
        Assert.AreEqual(logins, count, "A rejected continuation must not trigger automatic reauthentication.");
    }

    [TestMethod]
    public void ConnectionLogin_AdvertisesOnlyOneLeaseProtocol()
    {
        Assert.IsNull(RepositoryLeaseProtocol.Offer(false));
        var offer = RepositoryLeaseProtocol.Offer(true);
        if (OperatingSystem.IsAndroid() && !OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            Assert.IsNull(offer);
            return;
        }
        Assert.IsNotNull(offer);
        Assert.HasCount(1, offer);
        Assert.AreEqual(new SslApplicationProtocol("idb-lease/7"), offer[0]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConnectionLogin_ChangingUsersWithinOneFamilyCannotReuseThePreviousLogin(bool inline)
    {
        await using var fixture = await Fixture.Open(_root);
        var admin = await fixture.Provider.AuthenticateAsync(await fixture.Credentials("admin").GetCredentialsAsync());
        Task<AccountIdentity> Member(string name, string family) => fixture.Provider.CreateManagedAccountAsync(
            name, Password, ["database-user"], new() { ["groups"] = [family] }, admin).AsTask();
        var alice = await Member("alice", "family");
        var bob = await Member("bob", "family");
        await Member("other", "separate");
        await using var host = await TcpStoreHost.StartAsync(fixture.Host() with
        {
            DefaultAccessPolicy = new ClaimDataAccessPolicy("groups"), AllowConnectionLogin = true
        });
        var guard = new LoginGuard(alice);
        var credentials = new SwitchingCredentials(fixture.Credentials("alice"));
        await using var original = OpenTyped(fixture.Client(host, "alice") with
        {
            UseConnectionLogin = true, UseInlineReads = inline, AccountSession = guard, CredentialsProvider = credentials
        });
        var row = await original.SaveAsync(new RemotePerson { Name = "original" });
        Assert.IsNotNull(await original.GetByRecordIdAsync(row.Envelope!.EnvelopeCacheKey));
        guard.Current = bob;
        credentials.Inner = fixture.Credentials("bob");
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await original.SaveAsync(new RemotePerson { Name = "forbidden" }));
        await using var member = OpenTyped(fixture.Client(host, "bob") with { UseConnectionLogin = true, UseInlineReads = inline, AccountSession = guard });
        Assert.AreEqual("original", (await member.QuerySingleAsync(_ => true)).Name);
        Assert.IsNotNull(await member.GetByRecordIdAsync(row.Envelope!.EnvelopeCacheKey));
        await using var other = OpenTyped(fixture.Client(host, "other") with { UseConnectionLogin = true, UseInlineReads = inline });
        Assert.IsNull(await other.GetByRecordIdAsync(row.Envelope!.EnvelopeCacheKey));
        Assert.AreEqual(0, (await other.QueryManyAsync(_ => true).ToListAsync()).Count);
    }

    [TestMethod]
    public async Task ConnectionLogin_ReplacementSocketRequiresPasswordBeforeNextWrite()
    {
        await using var fixture = await Fixture.Open(_root);
        var configured = fixture.Host() with { AllowConnectionLogin = true };
        await using var first = await TcpStoreHost.StartAsync(configured);
        var calls = 0;
        var password = Password;
        await using var db = OpenTyped(fixture.Client(first, "admin") with
        {
            UseConnectionLogin = true,
            CredentialsProvider = new UsernamePasswordCredentialsProvider("admin", _ =>
            {
                calls++;
                return ValueTask.FromResult(password);
            })
        });
        await db.SaveAsync(new RemotePerson { Name = "first" });
        var logins = calls;
        var endpoint = first.LocalEndPoint;
        await first.DisposeAsync();
        await using var second = await TcpStoreHost.StartAsync(configured with { ListenEndPoint = endpoint });
        password = "invalid";
        var denied = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () =>
            await db.SaveAsync(new RemotePerson { Name = "rejected" }));
        Assert.AreEqual(RemoteErrorCode.Unauthorized, denied.Code);
        Assert.AreEqual(logins + 1, calls);
        password = Password;
        Assert.AreEqual("first", (await db.QuerySingleAsync(_ => true)).Name);
        Assert.AreEqual(logins + 2, calls);
        await db.SaveAsync(new RemotePerson { Name = "accepted" });
        Assert.AreEqual(logins + 2, calls);
    }

    [TestMethod]
    public async Task ConnectionLogin_AnIdentityReceiptAndScopeCannotResumeOnAnotherConnection()
    {
        await using var fixture = await Fixture.Open(_root);
        await using var host = await TcpStoreHost.StartAsync(fixture.Host() with { AllowConnectionLogin = true });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var hello = new WireMessage
        {
            Kind = WireMessageKind.Hello, CorrelationId = 1, StoreAlias = "people",
            AuthenticationMode = TcpStoreAuthenticationMode.Provider,
            Features = RepositoryFeatures.ConnectionLogin, Capabilities = EncodedStoreCapabilities.All,
            Manifest = TcpRepositoryTests.Manifest(), Limits = new()
        };
        async Task<WireMessage> AdmitAsync(WireMessage admission)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, host.LocalEndPoint.Port, token);
            using var stream = new SslStream(tcp.GetStream(), false, fixture.Certificates.ValidateServer);
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost", ApplicationProtocols = RepositoryLeaseProtocol.Offer(true)
            }, token);
            Assert.IsTrue(RepositoryLeaseProtocol.Negotiated(stream));
            await TransportFrameCodec.WriteAsync(stream, admission, hello.Limits, token);
            var result = await TransportFrameCodec.ReadAsync(stream, hello.Limits, token);
            Assert.IsNotNull(result);
            if (result.Error == RemoteErrorCode.None)
            {
                await TransportFrameCodec.WriteAsync(stream, RepositoryLeaseProtocol.Release(2), hello.Limits, token);
                Assert.IsTrue(RepositoryLeaseProtocol.TryReadRelease(
                    await TransportFrameCodec.ReadAsync(stream, hello.Limits, token), 2, out _));
            }
            return result;
        }
        var credential = await fixture.Credentials("admin").GetCredentialsAsync(token);
        var receipt = await AdmitAsync(hello with { AccessToken = ProviderAuthenticationWire.Encode(credential) });
        Assert.AreEqual(RemoteErrorCode.None, receipt.Error);
        Assert.AreEqual(RepositoryFeatures.ConnectionLogin, receipt.Features);
        Assert.IsNotNull(receipt.AccessToken);
        Assert.IsNotNull(receipt.ScopeIdentity);
        var fresh = hello with { ScopeIdentity = receipt.ScopeIdentity };
        Assert.AreEqual(RemoteErrorCode.AuthenticationRequired, (await AdmitAsync(fresh)).Error);
        Assert.AreEqual(RemoteErrorCode.Unauthorized, (await AdmitAsync(fresh with { AccessToken = receipt.AccessToken })).Error);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConnectionLogin_AccountGuardFailureIsNotRetriedAsAStaleSocket(bool inline)
    {
        await using var fixture = await Fixture.Open(_root);
        var admin = await fixture.Provider.AuthenticateAsync(await fixture.Credentials("admin").GetCredentialsAsync());
        var guard = new LoginGuard(admin.GetAccountIdentity());
        await using var host = await TcpStoreHost.StartAsync(fixture.Host() with { AllowConnectionLogin = true });
        var calls = 0;
        await using var db = OpenTyped(fixture.Client(host, "admin") with
        {
            UseConnectionLogin = true, UseInlineReads = inline, AccountSession = guard,
            CredentialsProvider = new UsernamePasswordCredentialsProvider("admin", _ =>
            {
                calls++;
                return ValueTask.FromResult(Password);
            })
        });
        var id = (await db.SaveAsync(new RemotePerson { Name = "first" })).Envelope!.EnvelopeCacheKey;
        var logins = calls;
        guard.Offline = true;
        await Assert.ThrowsExactlyAsync<EndOfStreamException>(async () => await db.GetByRecordIdAsync(id));
        Assert.AreEqual(logins, calls);
        guard.Offline = false;
        Assert.IsNotNull(await db.GetByRecordIdAsync(id));
        Assert.AreEqual(logins + 1, calls);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConnectionLogin_OriginalExpiryIsAbsoluteAndClientLogoutStopsReuse(bool inline)
    {
        var clock = new LoginClock();
        await using var fixture = await Fixture.Open(_root, clock: clock);
        var admin = await fixture.Provider.AuthenticateAsync(await fixture.Credentials("admin").GetCredentialsAsync());
        var guard = new LoginGuard(admin.GetAccountIdentity());
        await using var host = await TcpStoreHost.StartAsync(fixture.Host() with { AllowConnectionLogin = true });
        var calls = 0;
        await using var db = OpenTyped(fixture.Client(host, "admin") with
        {
            UseConnectionLogin = true, UseInlineReads = inline, AccountSession = guard,
            CredentialsProvider = new UsernamePasswordCredentialsProvider("admin", _ =>
            {
                calls++;
                return ValueTask.FromResult(Password);
            })
        });
        var id = (await db.SaveAsync(new RemotePerson { Name = "visible" })).Envelope!.EnvelopeCacheKey;
        int logins = calls;
        Volatile.Write(ref clock.Seconds, 120);
        Assert.IsNotNull(await db.GetByRecordIdAsync(id));
        Volatile.Write(ref clock.Seconds, 301);
        var rejected = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await db.GetByRecordIdAsync(id));
        Assert.AreEqual(RemoteErrorCode.Unauthorized, rejected.Code);
        Assert.AreEqual(logins, calls);
        Assert.IsNotNull(await db.GetByRecordIdAsync(id)); // explicit new operation authenticates again
        Assert.AreEqual(logins + 1, calls);
        guard.Current = null;
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await db.GetByRecordIdAsync(id));
        Assert.AreEqual(logins + 1, calls);
    }

    [TestMethod]
    public async Task ConnectionLogin_IncompatibleProviderOrInvalidCredentialsCannotResume()
    {
        await using var fixture = await Fixture.Open(_root);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await TcpStoreHost.StartAsync(fixture.Host() with
            { AllowConnectionLogin = true, AuthenticationProvider = new FaultingSessionProvider(fixture.Provider) }));
        await using var host = await TcpStoreHost.StartAsync(fixture.Host() with { AllowConnectionLogin = true });
        var options = fixture.Client(host, "admin") with { UseConnectionLogin = true };
        Assert.ThrowsExactly<ArgumentException>(() => OpenTyped(options with { ReuseRepositoryConnections = false }));
        await using var db = OpenTyped(options with
            { CredentialsProvider = new UsernamePasswordCredentialsProvider("admin", _ => ValueTask.FromResult("invalid")) });
        var rejected = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await db.InitializeAsync());
        Assert.AreEqual(RemoteErrorCode.Unauthorized, rejected.Code);
    }
}
