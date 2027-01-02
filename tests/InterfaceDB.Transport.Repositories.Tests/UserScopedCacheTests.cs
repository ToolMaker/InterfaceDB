// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net;
using InterfaceDB.Contracts;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Accounts;
using InterfaceDB.Networking.Tcp.Managed;
using InterfaceDB.Networking.Tcp.Managed.Atlas;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private sealed class NoteMapper : IResilientEntityMapper<IPrivateNote>
    {
        public string GetStorageKey(IPrivateNote entity) => entity.Name;
        public IPrivateNote CreateDetachedCopy(IPrivateNote source) => new PrivateNote { Name = source.Name, Score = source.Score };
        public void CopyValues(IPrivateNote source, IPrivateNote target) { target.Name = source.Name; target.Score = source.Score; }
    }

    private static IManagedLocalRepositoryProvider<IPrivateNote> NoteProvider(string id) => id switch
    {
        "file" => new FileManagedProvider<IPrivateNote>(),
        "segment-core" => new SegmentCoreManagedProvider<IPrivateNote>(),
        "atlas" => new AtlasManagedProvider<IPrivateNote>(),
        _ => throw new ArgumentException("Unexpected provider.")
    };

    private sealed class SignedInAccount(AccountIdentity id) : IClientAccountSession
    {
        internal AccountIdentity? Current { get; set; } = id;
        public ValueTask<AccountIdentity?> GetCurrentAccountAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Current);
    }

    [StorageAccess(StorageAccessMode.Membership, "Family")] private interface IFamilyBoard { }
    [StorageAccess(StorageAccessMode.Shared)] private interface IAccountCatalogue { }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UserScopedCache_ManagedDirectoryApprovalsSeparateLoginsEvenForSharedData(bool shared)
    {
        var port = FreeSetupPort();
        var profile = Setup() with { DataScope = shared ? null : "north" };
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        var registration = shared
            ? ManagedSetupRegistration.ForContract<IAccountCatalogue>(profile, store, _ => true)
            : ManagedSetupRegistration.ForContract<IFamilyBoard>(profile, store, _ => true);
        var registry = new ManagedSetupRegistry([registration], TcpManagedSetupAuthority.Audience(SetupConnection(port)),
            new RsaManagedSetupSigner(_key), TimeSpan.FromHours(1));
        await using var host = await TcpStoreHost.StartAsync(registry.Configure(HostOptions(store) with
        {
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, AuthenticationProvider = new DirectoryAuthentication(),
            TokenValidator = null, AuthorizeIdentity = null, Stores = [], ListenEndPoint = new(IPAddress.Loopback, port)
        }));
        var receipts = new FileManagedSetupReceiptStore(Path.Combine(_root, "signed.json"));
        async Task<TcpManagedSetupAuthority> Login(string user, string? requested = null)
        {
            var login = new DirectoryLogin(user);
            var connection = SetupConnection(port) with
            {
                AuthenticationMode = TcpStoreAuthenticationMode.Provider, TokenProvider = null,
                CredentialsProvider = login, AccountSession = login, RequestedScope = requested
            };
            var authority = new TcpManagedSetupAuthority(connection, profile.Name, profile.Manifest.ContractIdentity,
                new RsaManagedSetupVerifier(_key.ExportSubjectPublicKeyInfo()), receipts);
            authority.RequireAccess((IDeclaredStorageAccess)registration.AccessPolicy);
            await authority.DiscoverAsync();
            return authority;
        }
        var alice = await Login("alice");
        var bob = await Login("bob");
        Assert.AreNotEqual(alice.ApprovedCacheKey("device"), bob.ApprovedCacheKey("device"));
        await using (var writer = await TcpEncodedEnvelopeStore.ConnectAsync(alice.DataConnection(profile.Manifest)))
            await writer.PutAsync("entry", [8]);
        await using (var reader = await TcpEncodedEnvelopeStore.ConnectAsync(bob.DataConnection(profile.Manifest)))
            CollectionAssert.AreEqual(new byte[] { 8 }, await reader.GetAsync("entry"));
        if (shared)
        {
            var carol = await Login("carol");
            await using var reader = await TcpEncodedEnvelopeStore.ConnectAsync(carol.DataConnection(profile.Manifest));
            CollectionAssert.AreEqual(new byte[] { 8 }, await reader.GetAsync("entry"));
        }
        else
        {
            foreach (var login in new[] { ("carol", "north"), ("alice", "south") })
            {
                var error = await Assert.ThrowsExactlyAsync<RemoteStoreException>(() => Login(login.Item1, login.Item2));
                Assert.AreEqual(RemoteErrorCode.Unauthorized, error.Code);
            }
        }
    }

    [TestMethod]
    public async Task UserScopedCache_RequiresMatchingSignedDeclarationBeforeCreatingAnythingOnDevice()
    {
        var port = FreeSetupPort();
        var manifest = InterfaceManifest<IPrivateNote>();
        var profile = Setup(manifest: manifest);
        var cache = Path.Combine(_root, "unopened");
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        var missing = new ManagedSetupRegistration(profile, store, _ => true);
        var typed = ManagedSetupRegistration.ForContract<IPrivateNote>(profile, store, _ => true);
        ManagedSetupRegistry Registry(ManagedSetupRegistration registration) => new([registration],
            TcpManagedSetupAuthority.Audience(SetupConnection(port)), new RsaManagedSetupSigner(_key), TimeSpan.FromHours(1));
        Assert.ThrowsExactly<InvalidOperationException>(() => Registry(typed with { AccessPolicy = UnrestrictedDataAccessPolicy.Instance }));
        Assert.ThrowsExactly<ArgumentException>(() => Registry(typed with { Client = profile with { DataScope = "unknown" } }));
        await using var host = await TcpStoreHost.StartAsync(Registry(missing).Configure(HostOptions(store) with
        { Stores = [], AuthorizeIdentity = null, ListenEndPoint = new(IPAddress.Loopback, port) }));
        var model = ManagedRepositoryModel<IPrivateNote>.FromTcp(new()
        {
            Connection = SetupConnection(port) with { Manifest = manifest },
            Contract = new InterfaceScopeConfig<IPrivateNote>(null, ContractRepositoryType.Remote),
            RuntimeTypes = new(typeof(PrivateNote))
        });
        var authority = Authority(port, contract: manifest.ContractIdentity,
            receipts: new FileManagedSetupReceiptStore(Path.Combine(cache, "receipt")));
        await using var repository = LocalRemoteRepositoryFactory.CreateFromServer(
            authority, [model], [NoteProvider("file")], cache, "same", new NoteMapper());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await repository.InitializeAsync());
        Assert.IsNull(repository.RunningVersion);
        Assert.IsFalse(Directory.Exists(cache));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task UserScopedCache_NativePasswordLoginChecksTheActiveAccountBeforeUsingAnOfflineCache(bool guard)
    {
        const string password = "test-only-password-3859";
        var port = FreeSetupPort();
        var manifest = InterfaceManifest<IPrivateNote>();
        var settings = new LocalAccountOptions
        {
            Authority = "idb-local:managed", AccountMode = DatabaseAccountMode.MultipleAccounts, AttemptsPerMinute = 1000
        };
        await using var credentials = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "credentials"));
        await using var catalogue = await EncryptedDatabaseAccountStore.OpenAsync(credentials,
            new AesGcmEncryptor(new SerializerKey()), settings.Authority);
        using var authentication = new LocalAccountAuthenticationProvider(catalogue, new Pbkdf2PasswordHasher(),
            new ConfiguredAccountCreationPolicy(settings), settings);
        var id = await authentication.ProvisionFirstAccountAsync("alice", password);
        var session = new SignedInAccount(id);
        var connection = SetupConnection(port) with
        {
            Manifest = manifest, AuthenticationMode = TcpStoreAuthenticationMode.Provider, TokenProvider = null,
            CredentialsProvider = new UsernamePasswordCredentialsProvider("alice", _ => ValueTask.FromResult(password)),
            AccountSession = guard ? session : null, ExpectedAccountIdentity = id, ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        var profile = Setup(manifest: manifest, mode: RepositoryReadPreference.LocalFirst);
        var registry = new ManagedSetupRegistry([ManagedSetupRegistration.ForContract<IPrivateNote>(profile, store,
            actor => actor.GetAccountIdentity() == id)], TcpManagedSetupAuthority.Audience(connection),
            new RsaManagedSetupSigner(_key), TimeSpan.FromHours(1));
        await using var host = await TcpStoreHost.StartAsync(registry.Configure(HostOptions(store) with
        {
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, AuthenticationProvider = authentication,
            TokenValidator = null, AuthorizeIdentity = null, Stores = [], ListenEndPoint = new(IPAddress.Loopback, port),
            DefaultAccessPolicy = null, MaximumConnections = 32
        }));
        var options = new TcpRepositoryOptions<IPrivateNote>
        {
            Connection = connection, Contract = new InterfaceScopeConfig<IPrivateNote>(null, ContractRepositoryType.Remote),
            RuntimeTypes = new(typeof(PrivateNote))
        };
        await using (var remote = new TcpRepository<IPrivateNote>(options))
            await remote.SaveWithExtensionMetadataAsync(new PrivateNote { Name = "same", Score = 7 }, "same", null,
                new EnvelopeWriteCondition(0, ExpectedMissing: true));
        var authority = new TcpManagedSetupAuthority(connection, "mobile", manifest.ContractIdentity,
            new RsaManagedSetupVerifier(_key.ExportSubjectPublicKeyInfo()),
            new FileManagedSetupReceiptStore(Path.Combine(_root, "approval.json")));
        await using var repository = LocalRemoteRepositoryFactory.CreateFromServer(authority,
            [ManagedRepositoryModel<IPrivateNote>.FromTcp(options)], [NoteProvider("file")],
            Path.Combine(_root, "cache"), "notes", new NoteMapper(), retryDelay: TimeSpan.FromMilliseconds(100));
        await repository.InitializeAsync();
        await Until(async () => repository.Connection.State == RepositoryConnectionState.Online &&
            (await repository.QueryFirstAsync(_ => true))?.Score == 7);
        await host.DisposeAsync();
        if (!guard)
        {
            try { await repository.QueryFirstAsync(_ => true); Assert.Fail("No account guard means online validation is required."); }
            catch (Exception error) when (TcpRepositoryAvailability.IsUnavailable(error)) { }
            return;
        }
        Assert.AreEqual(7, (await repository.QuerySingleAsync(_ => true)).Score);
        session.Current = null;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await repository.QueryFirstAsync(_ => true));
    }

    // Open the cache independently of the composition API. Querying the signed-in facade alone
    // would not catch a full-server copy masked by a client-side filter.
    private static async Task CheckNoteFiles(IManagedLocalRepositoryProvider<IPrivateNote> provider,
        ManagedRepositoryModel<IPrivateNote> model, string root, int expected)
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IObjectSerializer<IPrivateNote>>(ManagedProviderContext<IPrivateNote>.ServiceKey, model.Serializer);
        provider.Register(services, new(model, root));
        await using var session = services.BuildServiceProvider();
        var cache = session.GetRequiredKeyedService<IRepository<IPrivateNote>>(ManagedProviderContext<IPrivateNote>.ServiceKey);
        await cache.InitializeAsync();
        var values = new List<string>();
        await foreach (var item in cache.QueryManyAsync(_ => true)) values.Add(item.Name + "-" + item.Score);
        CollectionAssert.AreEquivalent(new[] { "same-" + expected }, values);
        Assert.IsTrue(File.Exists(Path.Combine(root, "running-version.json")));
        Assert.IsTrue(File.Exists(Path.Combine(root, "cursor-1.0.0.json")));
    }

    [TestMethod]
    [DataRow("file", RepositoryReadPreference.LocalFirst, false)]
    [DataRow("file", RepositoryReadPreference.RemoteFirst, false)]
    [DataRow("segment-core", RepositoryReadPreference.LocalFirst, false)]
    [DataRow("segment-core", RepositoryReadPreference.RemoteFirst, false)]
    [DataRow("atlas", RepositoryReadPreference.LocalFirst, false)]
    [DataRow("atlas", RepositoryReadPreference.RemoteFirst, false)]
    [DataRow("file", RepositoryReadPreference.LocalFirst, true)]
    [DataRow("segment-core", RepositoryReadPreference.RemoteFirst, true)]
    [DataRow("atlas", RepositoryReadPreference.RemoteFirst, true)]
    public async Task UserScopedCache_OnlySignedInAccountsReachDiskAndOfflineWritesReplayToTheirOwner(
        string providerId, RepositoryReadPreference mode, bool directory)
        => await CheckScopedCache(providerId, mode, directory, applicationSelected: false);

    [TestMethod]
    [DataRow("file")]
    [DataRow("segment-core")]
    [DataRow("atlas")]
    public async Task UserScopedCache_ApplicationSelectedProviderRetainsBothOfflineApprovals(string providerId)
        => await CheckScopedCache(providerId, RepositoryReadPreference.LocalFirst, directory: false, applicationSelected: true);

    [TestMethod]
    [DataRow("file")]
    [DataRow("segment-core")]
    [DataRow("atlas")]
    public async Task UserScopedCache_ExistingEnvelopeEncryptionWorksWithDifferentAccountKeys(string providerId)
        => await CheckScopedCache(providerId, RepositoryReadPreference.RemoteFirst, directory: false, applicationSelected: false, encrypted: true);

    [TestMethod]
    [DataRow("file", false)]
    [DataRow("segment-core", false)]
    [DataRow("atlas", false)]
    [DataRow("segment-core", true)]
    public async Task ManagedKeys_DifferentLoginsGetTheirOwnRecordsAndKeysOnTheSameDevice(string providerId, bool directory)
        => await CheckScopedCache(providerId, RepositoryReadPreference.LocalFirst, directory, applicationSelected: false, scoped: true);

    private async Task CheckScopedCache(string providerId, RepositoryReadPreference mode, bool directory, bool applicationSelected,
        bool encrypted = false, bool scoped = false)
    {
        var port = FreeSetupPort();
        var manifest = InterfaceManifest<IPrivateNote>();
        var profile = Setup(provider: providerId, mode: mode, manifest: manifest);
        var provider = NoteProvider(providerId);
        var cache = Path.Combine(_root, "device");
        var receipts = Path.Combine(_root, "device-approvals.json");
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        var registry = new ManagedSetupRegistry([ManagedSetupRegistration.ForContract<IPrivateNote>(profile, store, _ => true)],
            TcpManagedSetupAuthority.Audience(SetupConnection(port)), new RsaManagedSetupSigner(_key), TimeSpan.FromDays(1));
        var directoryProvider = new DirectoryAuthentication();
        var options = HostOptions(store) with
        {
            Stores = [], AuthorizeIdentity = null, ListenEndPoint = new(IPAddress.Loopback, port), MaximumConnections = 32,
            DefaultAccessPolicy = null
        };
        if (directory) options = options with
        {
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, AuthenticationProvider = directoryProvider, TokenValidator = null
        };
        ValueTask<TcpStoreHost> Start() => TcpStoreHost.StartAsync(registry.Configure(options));
        TcpStoreClientOptions Connection(string user, DirectoryLogin? login = null)
        {
            var connection = SetupConnection(port, user) with { Manifest = manifest };
            if (!directory) return connection;
            login ??= new(user);
            return connection with { AuthenticationMode = TcpStoreAuthenticationMode.Provider,
                TokenProvider = null, CredentialsProvider = login, AccountSession = login };
        }
        // The application supplies these keys. Selecting a scope never provisions a key.
        var encryptors = new[] { "alice", "bob", "carol" }.ToDictionary(user => user,
            _ => encrypted ? (IEncryptor)new AesGcmEncryptor(new SerializerKey()) : new EncryptionNone());
        var rings = encryptors.Keys.ToDictionary(user => user, _ => new TestScopeKeys());
        RepositoryKeyScope Scope(string user) => RepositoryKeyScope.ForApprovedPartition<IPrivateNote>(profile.RemoteAlias,
            manifest, DataAccessScope.Partitioned(directory ? DirectoryAuthentication.Authority : Issuer, user));
        TcpRepositoryOptions<IPrivateNote> Remote(string user) => new()
        {
            Connection = Connection(user), Contract = new InterfaceScopeConfig<IPrivateNote>(null, ContractRepositoryType.Remote),
            RuntimeTypes = new(typeof(PrivateNote)), Encryptor = encryptors[user],
            ScopedKeys = scoped ? new RepositoryKeyRingResolver([(Scope(user), rings[user])]) : null
        };
        ManagedRepositoryModel<IPrivateNote> Model(string user) => ManagedRepositoryModel<IPrivateNote>.FromTcp(Remote(user));
        ManagedRepositoryModel<IPrivateNote> Inspect(string user)
        {
            var model = Model(user);
            if (!scoped) return model;
            var encryption = Scope(user).CreateEncryptor(rings[user]);
            return model with
            {
                Encryptor = encryption, ScopedKeys = null,
                Serializer = new EncryptingObjectSerializer<IPrivateNote>((IRevisionObjectSerializer<IPrivateNote>)model.Serializer,
                    encryption, model.StoragePolicy.MaximumStoredObjectBytes)
            };
        }
        LocalRemoteRepository<IPrivateNote> Open(string user, DirectoryLogin? login = null)
        {
            if (applicationSelected)
                return LocalRemoteRepositoryFactory.CreateWithTcp(provider, [Remote(user)], cache, "same-application-label", new NoteMapper(), mode,
                    retryDelay: TimeSpan.FromMilliseconds(75));
            var authority = new TcpManagedSetupAuthority(Connection(user, login), "mobile", manifest.ContractIdentity,
                new RsaManagedSetupVerifier(_key.ExportSubjectPublicKeyInfo()), new FileManagedSetupReceiptStore(receipts));
            return LocalRemoteRepositoryFactory.CreateFromServer(authority, [Model(user)], [provider], cache,
                "same-application-label", new NoteMapper(), retryDelay: TimeSpan.FromMilliseconds(75));
        }
        async Task SeedNote(string user, string key, int score)
        {
            await using var remote = new TcpRepository<IPrivateNote>(Remote(user));
            await remote.SaveWithExtensionMetadataAsync(new PrivateNote { Name = key, Score = score }, key, null,
                new EnvelopeWriteCondition(0, ExpectedMissing: true));
        }
        async Task CheckServer(string user, int expected)
        {
            await using var remote = new TcpRepository<IPrivateNote>(Remote(user));
            Assert.AreEqual(expected, (await remote.QuerySingleAsync(_ => true)).Score);
        }
        async Task Ready(LocalRemoteRepository<IPrivateNote> repo, int expected)
        {
            await repo.InitializeAsync();
            await Until(async () => repo.Connection.State == RepositoryConnectionState.Online
                && (await repo.QueryFirstAsync(_ => true))?.Score == expected);
            Assert.AreEqual(expected, (await repo.QuerySingleAsync(_ => true)).Score);
        }
        var host = await Start();
        try
        {
            await SeedNote("alice", "same", 11);
            await SeedNote("bob", "same", 22);
            await SeedNote("carol", "never-on-this-device", 33);
            if (encrypted || scoped)
            {
                await using var raw = await TcpEncodedEnvelopeStore.ConnectAsync(Connection("alice"));
                var payload = await raw.GetAsync("same");
                Assert.IsNotNull(payload);
                Assert.IsTrue(payload.AsSpan().StartsWith("IDBE"u8), "Expected an encrypted record on the server.");
            }
            var active = new DirectoryLogin("alice");
            await using (var alice = Open("alice", active))
            {
                await Ready(alice, 11);
                await host.DisposeAsync();
                await Until(() => Task.FromResult(alice.Connection.IsDowntime));
                var edit = await alice.QuerySingleAsync(_ => true);
                edit.Score = 44;
                await alice.SaveAsync(edit);
                Assert.AreEqual(44, (await alice.QuerySingleAsync(_ => true)).Score);
                if (directory)
                {
                    active.User = "bob";
                    await Assert.ThrowsAsync<UnauthorizedAccessException>(
                        async () => await alice.QueryFirstAsync(_ => true));
                }
            }
            var aliceRoot = Directory.GetDirectories(cache).Single();
            await CheckNoteFiles(provider, Inspect("alice"), aliceRoot, 44);
            host = await Start();
            await using (var bob = Open("bob")) await Ready(bob, 22);
            var bobRoot = Directory.GetDirectories(cache).Single(path => path != aliceRoot);
            await CheckNoteFiles(provider, Inspect("bob"), bobRoot, 22);
            await CheckServer("alice", 11);
            await CheckServer("bob", 22);
            await CheckServer("carol", 33);
            await host.DisposeAsync();
            if (directory)
            {
                await using var fresh = Open("alice");
                try { await fresh.InitializeAsync(); Assert.Fail("A new provider session cannot authenticate offline."); }
                catch (Exception error) when (TcpRepositoryAvailability.IsUnavailable(error)) { }
                Assert.IsNull(fresh.RunningVersion, "A fresh provider login always requires online approval.");
            }
            else
            {
                // The last login was Bob. Alice's signed receipt and unsent edit must still be present.
                await using var offlineAlice = Open("alice");
                await offlineAlice.InitializeAsync();
                Assert.AreEqual(44, (await offlineAlice.QuerySingleAsync(_ => true)).Score);
                await using var offlineBob = Open("bob");
                await offlineBob.InitializeAsync();
                Assert.AreEqual(22, (await offlineBob.QuerySingleAsync(_ => true)).Score);
            }
            host = await Start();
            await using (var resumed = Open("alice")) await Ready(resumed, 44);
            await CheckServer("alice", 44);
            await CheckServer("bob", 22);
            await CheckServer("carol", 33);
            Assert.AreEqual(2, Directory.GetDirectories(cache).Length);
            await CheckNoteFiles(provider, Inspect("alice"), aliceRoot, 44);
            await CheckNoteFiles(provider, Inspect("bob"), bobRoot, 22);
        }
        finally { await host.DisposeAsync(); }
    }
}
