// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    [TestMethod]
    [DataRow(true, true, 1)]
    [DataRow(false, true, 2)]
    [DataRow(true, false, 2)]
    public async Task DiscoveryLogin_RequiresAgreementAndKeepsBothAdmissions(bool server, bool reuse, int expected)
    {
        await using var fixture = await Fixture.Open(_root);
        var admissions = new System.Collections.Concurrent.ConcurrentQueue<EncodedStoreCapabilities>();
        var settings = fixture.Host();
        await using var host = await TcpStoreHost.StartAsync(settings with
        {
            AllowConnectionLogin = server,
            AuthorizeIdentity = (id, alias, capabilities) =>
            {
                admissions.Enqueue(capabilities);
                return settings.AuthorizeIdentity!(id, alias, capabilities);
            }
        });
        var checks = 0;
        var options = fixture.Client(host, "admin") with
        {
            UseConnectionLogin = true, UseDiscoveryLogin = reuse, UseInlineReads = true,
            CredentialsProvider = new UsernamePasswordCredentialsProvider("admin", _ =>
            {
                Interlocked.Increment(ref checks);
                return ValueTask.FromResult(Password);
            })
        };
        await using var db = OpenTyped(options);
        await db.InitializeAsync();
        Assert.AreEqual(expected, checks);
        Assert.AreEqual(EncodedStoreCapabilities.Read | EncodedStoreCapabilities.DurableCommits, admissions.First());
        Assert.IsTrue(admissions.Any(mask => mask.HasFlag(EncodedStoreCapabilities.Write)));
        var row = await db.SaveAsync(new RemotePerson { Name = "same scope" });
        var loaded = await db.GetByRecordIdAsync(row.Envelope!.EnvelopeCacheKey);
        Assert.AreEqual("same scope", loaded!.Name);
        Assert.AreEqual(expected + (server ? 0 : 2), checks);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DiscoveryLogin_EitherAdmissionCanDeny(bool denyDiscovery)
    {
        await using var fixture = await Fixture.Open(_root);
        var admissions = 0;
        var settings = fixture.Host();
        await using var host = await TcpStoreHost.StartAsync(settings with
        {
            AllowConnectionLogin = true,
            AuthorizeIdentity = (id, alias, capabilities) =>
            {
                Interlocked.Increment(ref admissions);
                var discovery = capabilities == (EncodedStoreCapabilities.Read | EncodedStoreCapabilities.DurableCommits);
                return discovery != denyDiscovery && settings.AuthorizeIdentity!(id, alias, capabilities);
            }
        });
        await using var db = OpenTyped(fixture.Client(host, "admin") with
        {
            UseConnectionLogin = true, UseDiscoveryLogin = true
        });
        var rejection = await Assert.ThrowsExactlyAsync<RemoteStoreException>(
            async () => await db.SaveAsync(new RemotePerson { Name = "denied" }));
        Assert.AreEqual(RemoteErrorCode.Unauthorized, rejection.Code);
        Assert.AreEqual(denyDiscovery ? 1 : 2, admissions);
        Assert.AreEqual(0, (await fixture.Data.EnumerateAsync(10)).Records!.Length);
    }

    [TestMethod]
    public async Task DiscoveryLogin_AccountChangeBeforeFirstDataLeaseClosesSocket()
    {
        await using var fixture = await Fixture.Open(_root);
        var admin = await fixture.Provider.AuthenticateAsync(await fixture.Credentials("admin").GetCredentialsAsync());
        var guard = new SwitchAfterDiscovery(admin.GetAccountIdentity());
        await using var host = await TcpStoreHost.StartAsync(fixture.Host() with { AllowConnectionLogin = true });
        await using var db = OpenTyped(fixture.Client(host, "admin") with
        {
            UseConnectionLogin = true, UseDiscoveryLogin = true, AccountSession = guard
        });
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(
            async () => await db.SaveAsync(new RemotePerson { Name = "denied" }));
        Assert.AreEqual(2, guard.Checks);
        Assert.AreEqual(0, (await fixture.Data.EnumerateAsync(10)).Records!.Length);
    }

    [TestMethod]
    public async Task DiscoveryLogin_CannotBeRequestedWithoutConnectionLogin()
    {
        await using var fixture = await Fixture.Open(_root);
        await using var host = await TcpStoreHost.StartAsync(fixture.Host());
        Assert.ThrowsExactly<ArgumentException>(() => OpenTyped(fixture.Client(host, "admin") with { UseDiscoveryLogin = true }));
    }

    private sealed class SwitchAfterDiscovery(AccountIdentity expected) : IClientAccountSession
    {
        internal int Checks;
        public ValueTask<AccountIdentity?> GetCurrentAccountAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<AccountIdentity?>(Interlocked.Increment(ref Checks) == 1 ? expected : null);
    }
}
