// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Claims;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [StorageAccess(StorageAccessMode.User)] private interface IPrivate { }
    [StorageAccess(StorageAccessMode.Shared)] private interface IShared { }
    [StorageAccess(StorageAccessMode.Membership, "Family")] private interface IFamily { }
    private interface IInheritedPrivate : IPrivate { }
    private interface IConflict : IPrivate, IShared { }
    private interface INoAccessDeclaration { }
    private interface IConflictWithOwnership : IPrivate { [StorageAccessClaim("owner")] string Owner { get; } }

    private static AuthenticatedIdentity SignIn(string authority, string user, params string[] families) =>
        new(new ClaimsPrincipal(new ClaimsIdentity("directory")), DateTimeOffset.UtcNow.AddMinutes(5), "external",
            new SecurityIdentity(authority, user,
                new Dictionary<string, IReadOnlyCollection<string>> { ["Family"] = families }));

    [TestMethod]
    public void StorageAccess_ResolvesInheritedModesAndRejectsConflictsAndInvalidDeclarations()
    {
        Assert.AreEqual(StorageAccessMode.User, StorageAccessPolicy.For<IInheritedPrivate>().Mode);
        Assert.ThrowsExactly<InvalidOperationException>(() => StorageAccessPolicy.For<IConflict>());
        Assert.ThrowsExactly<InvalidOperationException>(() => StorageAccessPolicy.For<IConflictWithOwnership>());
        Assert.ThrowsExactly<InvalidOperationException>(() => StorageAccessPolicy.For<INoAccessDeclaration>());
        Assert.ThrowsExactly<ArgumentException>(() => new StorageAccessAttribute(StorageAccessMode.User, "family"));
        Assert.ThrowsExactly<ArgumentException>(() => new StorageAccessAttribute(StorageAccessMode.Membership, " "));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new StorageAccessAttribute((StorageAccessMode)0));
        var services = new ServiceCollection().AddStorageAccessPolicy<IPrivate>("private")
            .AddStorageAccessPolicy<IFamily>("family");
        Assert.ThrowsExactly<InvalidOperationException>(() => services.AddStorageAccessPolicy<IShared>("private"));
        using var root = services.BuildServiceProvider();
        Assert.AreSame(StorageAccessPolicy.For<IPrivate>(), root.GetRequiredKeyedService<IDataAccessPolicy>("private"));
        Assert.AreSame(StorageAccessPolicy.For<IFamily>(), root.GetRequiredKeyedService<IDataAccessPolicy>("family"));
        Assert.IsNotNull(root.GetRequiredService<IPartitionKeyIndexFactory>());
    }

    [TestMethod]
    public void StorageAccess_UsesProviderIdentityWithNoTokenFieldsAndFreezesMemberships()
    {
        var values = new[] { "north", "south" };
        var user = SignIn("authority", "1", values);
        values[0] = "wrong";
        Assert.IsFalse(user.Principal.Claims.Any());
        Assert.AreEqual(new AccountIdentity("authority", "1"), user.GetAccountIdentity());
        var current = new DataAccessContext(user, "people", null, EncodedStoreCapabilities.Read);
        Assert.IsNull((user with { Principal = SignIn("authority", "2").Principal }).SecurityIdentity);
        Assert.AreSame(user.SecurityIdentity, (user with { ExpiresAt = DateTimeOffset.UtcNow }).SecurityIdentity);
        var other = current with { Identity = SignIn("authority", "2", "north") };
        var anotherAuthority = current with { Identity = SignIn("another", "1", "north") };
        var perUser = StorageAccessPolicy.For<IPrivate>();
        var family = StorageAccessPolicy.For<IFamily>();
        var shared = StorageAccessPolicy.For<IShared>();
        foreach (var policy in new[] { perUser, family, shared })
        {
            Assert.IsNull(policy.Authorize(current with { Identity = null }));
            Assert.IsNull(policy.Authorize(current with { RequestedScope = "wrong" }));
            Assert.AreNotEqual(policy.Authorize(other), policy.Authorize(anotherAuthority));
        }
        Assert.AreEqual(DataAccessScope.Partitioned("authority", "1"), perUser.Authorize(current));
        Assert.AreNotEqual(perUser.Authorize(other), perUser.Authorize(current));
        Assert.AreEqual(shared.Authorize(other), shared.Authorize(current));
        Assert.AreNotEqual(shared.Authorize(other), DataAccessScope.Unrestricted);
        Assert.IsNull(family.Authorize(current), "Ambiguous memberships require a selection.");
        Assert.IsNull(family.Authorize(current with { Identity = SignIn("authority", "1") }));
        Assert.IsNull(family.Authorize(current with { RequestedScope = "North" }));
        Assert.AreEqual(family.Authorize(other), family.Authorize(current with { RequestedScope = "north" }));
        Assert.AreNotEqual(family.Authorize(other), family.Authorize(current with { RequestedScope = "south" }));
    }

    [TestMethod]
    [DataRow(StorageAccessMode.User)]
    [DataRow(StorageAccessMode.Membership)]
    [DataRow(StorageAccessMode.Shared)]
    public async Task StorageAccess_DirectoryWithoutJwtAuthenticatesAccountsAndRechecksTheirAccess(StorageAccessMode mode)
    {
        var directory = new DirectoryAuthentication();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var registration = mode switch
        {
            StorageAccessMode.User => TcpStoreRegistration.ForContract<IPrivate>("people", Manifest(), store),
            StorageAccessMode.Membership => TcpStoreRegistration.ForContract<IFamily>("people", Manifest(), store),
            _ => TcpStoreRegistration.ForContract<IShared>("people", Manifest(), store)
        };
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, AuthenticationProvider = directory, TokenValidator = null,
            Stores = [registration], AuthorizeIdentity = (identity, _, _) => identity.SecurityIdentity is not null
        });
        TcpStoreClientOptions Login(string user) => Options(host, "unused").Connection with
        {
            TokenProvider = null, AuthenticationMode = TcpStoreAuthenticationMode.Provider, CredentialsProvider = new DirectoryLogin(user)
        };
        await using (var alice = await TcpEncodedEnvelopeStore.ConnectAsync(Login("alice")))
        {
            Assert.AreEqual(new AccountIdentity(DirectoryAuthentication.Authority, "alice"), alice.AccountIdentity);
            await alice.PutAsync("same", [3]);
        }
        await using (var bob = await TcpEncodedEnvelopeStore.ConnectAsync(Login("bob")))
            Assert.AreEqual(mode != StorageAccessMode.User, await bob.GetAsync("same") is not null);
        await using (var carol = await TcpEncodedEnvelopeStore.ConnectAsync(Login("carol")))
        {
            Assert.AreEqual(mode == StorageAccessMode.Shared, await carol.GetAsync("same") is not null);
            directory.Valid = false;
            var ex = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await carol.GetAsync("same"));
            Assert.AreEqual(RemoteErrorCode.Unauthorized, ex.Code);
        }
    }

    [TestMethod]
    public async Task StorageAccess_HostRejectsDowngradeAndClientRequiresMatchingRepositoryBeforeReading()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var typed = TcpStoreRegistration.ForContract<IPrivate>("people", Manifest(), store);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await TcpStoreHost.StartAsync(HostOptions(store) with
        { Stores = [typed with { AccessPolicy = UnrestrictedDataAccessPolicy.Instance }] }));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            AuthenticationMode = TcpStoreAuthenticationMode.MutualTls, TokenValidator = null, AuthorizeIdentity = null,
            AuthorizeClient = (_, _) => true, Stores = [typed]
        }));
        foreach (var wrong in new IDataAccessPolicy?[] { null, StorageAccessPolicy.For<IShared>(), StorageAccessPolicy.For<IFamily>() })
        {
            await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { DefaultAccessPolicy = wrong });
            await using var client = new TcpRepository<IPrivateNote>(NoteOptions(host, "alice"));
            var denial = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await client.InitializeAsync());
            Assert.AreEqual(RemoteErrorCode.Unauthorized, denial.Code);
        }
        Assert.AreEqual(0, (await store.EnumerateAsync(10)).Records!.Length);
    }

    [TestMethod]
    public async Task StorageAccess_TypedJwtAndLegacySubjectStoreUseExactlyTheSameKeys()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using (var legacy = await Host(store))
        {
            await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(Options(legacy, Token("alice")).Connection);
            await client.PutAsync("prior", [1, 2]);
        }
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            DefaultAccessPolicy = null, Stores = [TcpStoreRegistration.ForContract<IPrivateNote>("people", Manifest(), store)]
        });
        await using (var checkedClient = await TcpEncodedEnvelopeStore.ConnectAsync(Options(host, Token("alice")).Connection))
        {
            CollectionAssert.AreEqual(new byte[] { 1, 2 }, await checkedClient.GetAsync("prior"));
            await checkedClient.DeleteAsync("prior");
        }
        await using var alice = new TcpRepository<IPrivateNote>(NoteOptions(host, "alice"));
        await using var bob = new TcpRepository<IPrivateNote>(NoteOptions(host, "bob"));
        await alice.SaveAsync(new PrivateNote { Name = "alice" });
        Assert.IsNull(await bob.QueryFirstAsync(_ => true));
        await bob.SaveAsync(new PrivateNote { Name = "bob" });
        Assert.AreEqual("alice", (await alice.QuerySingleAsync(_ => true)).Name);
        Assert.AreEqual("bob", (await bob.QuerySingleAsync(_ => true)).Name);
        Assert.AreNotEqual(await alice.GetCacheIdentityAsync(), await bob.GetCacheIdentityAsync());
    }

    [TestMethod]
    public async Task StorageAccess_UserSubscriptionAndDeltaOnlyFollowTheLoggedInAccount()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            DefaultAccessPolicy = null, Stores = [TcpStoreRegistration.ForContract<IPrivateNote>("people", Manifest(), store)]
        });
        await using var subscriber = new TcpRepository<IPrivateNote>(NoteOptions(host, "alice"));
        await using var alice = new TcpRepository<IPrivateNote>(NoteOptions(host, "alice"));
        await using var bob = new TcpRepository<IPrivateNote>(NoteOptions(host, "bob"));
        var initial = await subscriber.ReadDeltaAsync(null, []);
        var empty = await subscriber.ReadDeltaAsync(initial.Cursor, []);
        Assert.AreEqual(0, empty.DeletedPhysicalKeys.Count);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hints = 0;
        await using var subscription = subscriber.SubscribeChanges(() =>
        {
            (Interlocked.Increment(ref hints) == 1 ? registered : updated).TrySetResult();
            return ValueTask.CompletedTask;
        });
        await registered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await bob.SaveAsync(new PrivateNote { Name = "bob", Score = 9 });
        var afterBob = await subscriber.ReadDeltaAsync(empty.Cursor, []);
        Assert.AreEqual(0, afterBob.Records.Count);
        Assert.AreEqual(0, afterBob.DeletedPhysicalKeys.Count);
        Assert.AreEqual(1, Volatile.Read(ref hints));
        await alice.SaveAsync(new PrivateNote { Name = "alice", Score = 4 });
        await updated.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var afterAlice = await subscriber.ReadDeltaAsync(afterBob.Cursor, []);
        Assert.AreEqual("alice", afterAlice.Records.Single().Name);
        Assert.AreEqual(2, Volatile.Read(ref hints));
    }

    [TestMethod]
    public async Task StorageAccess_MappedJwtMembershipAndExplicitSharedStoreRemainDistinct()
    {
        using var validator = new JwtAccessTokenValidator(new()
        {
            Authorities = [new()
            {
                Id = "authority", Issuer = Issuer, Audiences = ["interfacedb-storage"],
                SigningKeys = [new RsaSecurityKey(_key.ExportParameters(false)) { KeyId = "test-key" }],
                MembershipMappings = new Dictionary<string, string> { ["Family"] = "family_id" }
            }]
        });
        await using var family = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "family"));
        await using var shared = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "shared"));
        await using var host = await TcpStoreHost.StartAsync(HostOptions(family) with
        {
            TokenValidator = validator, DefaultAccessPolicy = null,
            AuthorizeIdentity = (identity, _, _) => identity.SecurityIdentity?.UserId != "denied",
            Stores = [TcpStoreRegistration.ForContract<IFamily>("family", Manifest(), family),
                      TcpStoreRegistration.ForContract<IShared>("shared", Manifest(), shared)]
        });
        TcpStoreClientOptions Login(string alias, string user, params string[] memberships) =>
            Options(host, Token(user, additionalClaims: new() { ["family_id"] = memberships, ["Family"] = "fake" })).Connection
                with { StoreAlias = alias };
        foreach (var alias in new[] { "family", "shared" })
        {
            await using (var a = await TcpEncodedEnvelopeStore.ConnectAsync(Login(alias, "a", "1")))
                await a.PutAsync("same", [5]);
            await using (var b = await TcpEncodedEnvelopeStore.ConnectAsync(Login(alias, "b", "1")))
                CollectionAssert.AreEqual(new byte[] { 5 }, await b.GetAsync("same"));
            await using (var c = await TcpEncodedEnvelopeStore.ConnectAsync(Login(alias, "c", "2")))
                Assert.AreEqual(alias == "shared", await c.GetAsync("same") is not null);
            var denied = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () =>
                await TcpEncodedEnvelopeStore.ConnectAsync(Login(alias, "denied", "1")));
            Assert.AreEqual(RemoteErrorCode.Unauthorized, denied.Code);
        }
        var missing = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () =>
            await TcpEncodedEnvelopeStore.ConnectAsync(Login("family", "empty") with { RequestedScope = "fake" }));
        Assert.AreEqual(RemoteErrorCode.Unauthorized, missing.Code);
    }

    private TcpRepositoryOptions<IPrivateNote> NoteOptions(TcpStoreHost host, string actor) => new()
    {
        Contract = new NoteConfig(), RuntimeTypes = new(typeof(PrivateNote)), Connection = Options(host, Token(actor)).Connection
    };
    private sealed class NoteConfig : IDbContractConfigDto<IPrivateNote>
    {
        public string EnvelopeDICacheKey => "notes";
        public string ContractName => "PrivateNote";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? DataRoot => null;
        public string? ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => ContractRepositoryType.Remote;
        public StoragePolicy? StoragePolicy => null;
    }
}
