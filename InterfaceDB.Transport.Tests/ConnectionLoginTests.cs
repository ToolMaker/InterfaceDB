using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using Idb.Authentication;
using Idb.Transport;
using Idb.Transport.Repositories;

namespace InterfaceDB.Transport.Tests;

public sealed partial class NativeAccountTransportTests
{
    private static TcpRepository<IRemotePerson> OpenTyped(TcpStoreClientOptions connection) => new(new()
    {
        Connection = connection, Contract = new TcpRepositoryTests.PersonConfig(), RuntimeTypes = new(typeof(RemotePerson))
    });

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
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConnectionLogin_OlderLeaseProtocolsKeepCredentialsOnEachAdmission(bool search)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var certificates = new TestCertificates();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var options = new TcpStoreClientOptions
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, TargetHost = "localhost",
            StoreAlias = "people", Manifest = TcpRepositoryTests.Manifest(),
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, UseConnectionLogin = true, UseInlineReads = true,
            CredentialsProvider = new UsernamePasswordCredentialsProvider("alice", _ => ValueTask.FromResult(Password)),
            ExpectedAccountIdentity = new("trusted", "alice"), ExpectedScopeIdentity = DataAccessScope.Unrestricted.Identity,
            ServerCertificateValidation = certificates.ValidateServer,
            NegotiateServerSearch = search, NegotiateKeyedReads = true
        };
        async Task ServeOlderHostAsync()
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            using var tls = new SslStream(peer.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificates.Server, ApplicationProtocols = RepositoryLeaseProtocol.Offer(true, search)
            }, token);
            Assert.IsFalse(RepositoryLeaseProtocol.SupportsFeatures(tls));
            Assert.AreEqual(search, RepositoryLeaseProtocol.SupportsSearch(tls));
            for (int i = 0; i < 2; i++)
            {
                var hello = await MessagePackFrameCodec.ReadAsync(tls, options.Limits, token);
                Assert.IsNotNull(hello);
                Assert.AreEqual(RepositoryFeatures.None, hello.Features);
                Assert.AreEqual("password", ProviderAuthenticationWire.Decode(hello.AccessToken).Scheme);
                await MessagePackFrameCodec.WriteAsync(tls, new()
                {
                    Kind = WireMessageKind.HelloResult, CorrelationId = 1, AuthenticationMode = TcpStoreAuthenticationMode.Provider,
                    ScopeIdentity = options.ExpectedScopeIdentity, Limits = options.Limits, Manifest = options.Manifest,
                    AccessToken = System.Text.Json.JsonSerializer.Serialize(options.ExpectedAccountIdentity),
                    Response = search ? TcpSearchProtocol.Advertisement : null, Capabilities = hello.Capabilities
                }, options.Limits, token);
                Assert.AreEqual(RepositoryLeaseProtocol.Release(2), await MessagePackFrameCodec.ReadAsync(tls, options.Limits, token));
                await MessagePackFrameCodec.WriteAsync(tls, RepositoryLeaseProtocol.Released(2, i == 0 ? 5000 : 0), options.Limits, token);
            }
        }
        var serving = ServeOlderHostAsync();
        using var sessions = new TcpRepositorySessions();
        for (int i = 0; i < 2; i++)
        {
            await using var lease = await sessions.OpenAsync(options, token);
            Assert.AreEqual(search, lease.SupportsServerSearch);
            Assert.IsFalse(lease.SupportsKeyedReads);
            await lease.CompleteAsync(token);
        }
        await serving;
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
                TargetHost = "localhost", ApplicationProtocols = RepositoryLeaseProtocol.Offer(true, features: true)
            }, token);
            Assert.IsTrue(RepositoryLeaseProtocol.SupportsFeatures(stream));
            await MessagePackFrameCodec.WriteAsync(stream, admission, hello.Limits, token);
            var result = await MessagePackFrameCodec.ReadAsync(stream, hello.Limits, token);
            Assert.IsNotNull(result);
            if (result.Error == RemoteErrorCode.None)
            {
                await MessagePackFrameCodec.WriteAsync(stream, RepositoryLeaseProtocol.Release(2), hello.Limits, token);
                Assert.IsTrue(RepositoryLeaseProtocol.TryReadRelease(
                    await MessagePackFrameCodec.ReadAsync(stream, hello.Limits, token), 2, out _));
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
