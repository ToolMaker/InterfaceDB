// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using InterfaceDB.Contracts;
using InterfaceDB.Contracts.Migrations;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Managed;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    public async Task ManagedKeys_PreviousSharedKeyCannotConvertAnotherAccountsCache()
    {
        var port = FreeSetupPort();
        var manifest = InterfaceManifest<IPrivateNote>();
        var cache = Path.Combine(_root, "device");
        var receipts = Path.Combine(_root, "receipts.json");
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        var setup = Setup(provider: "file", manifest: manifest);
        var registry = new ManagedSetupRegistry([ManagedSetupRegistration.ForContract<IPrivateNote>(setup, store, _ => true)],
            TcpManagedSetupAuthority.Audience(SetupConnection(port)), new RsaManagedSetupSigner(_key), TimeSpan.FromDays(1));
        await using var host = await TcpStoreHost.StartAsync(registry.Configure(HostOptions(store) with
            { Stores = [], AuthorizeIdentity = null, ListenEndPoint = new(IPAddress.Loopback, port), DefaultAccessPolicy = null }));
        var previous = new SerializerKey();
        var target = new TestScopeKeys();
        LocalRemoteRepository<IPrivateNote> Open(string user, bool upgrade = false)
        {
            var options = new TcpRepositoryOptions<IPrivateNote>
            {
                Connection = SetupConnection(port, user) with { Manifest = manifest },
                Contract = new VersionedPrivateNotes("1.0.0"), RuntimeTypes = new(typeof(PrivateNote)),
                Encryptor = upgrade ? new EncryptionNone() : new AesGcmEncryptor(previous),
                ScopedKeys = upgrade ? target : null
            };
            var authority = new TcpManagedSetupAuthority(options.Connection, "mobile", manifest.ContractIdentity,
                new RsaManagedSetupVerifier(_key.ExportSubjectPublicKeyInfo()), new FileManagedSetupReceiptStore(receipts));
            return LocalRemoteRepositoryFactory.CreateFromServer(authority,
                [ManagedRepositoryModel<IPrivateNote>.FromTcp(options)], [NoteProvider("file")], cache, "device", new NoteMapper());
        }
        async Task Create(string user)
        {
            await using var db = Open(user);
            await db.InitializeAsync();
            await Until(() => Task.FromResult(db.Connection.State == RepositoryConnectionState.Online));
            await db.SaveAsync(new PrivateNote { Name = "same", Score = user == "alice" ? 1 : 2 });
            await Until(async () => (await db.QueryFirstAsync(_ => true)) is not null);
        }
        await Create("alice");
        string Payload(string root) => Directory.EnumerateFiles(root, "*.mpk", SearchOption.AllDirectories).Single();
        var alice = Directory.GetDirectories(cache).Single();
        var originalFile = Payload(alice);
        var originalBytes = await File.ReadAllBytesAsync(originalFile);
        await Create("bob");
        var bobFile = Payload(Directory.GetDirectories(cache).Single(path => path != alice));
        var misplaced = Path.Combine(Path.GetDirectoryName(originalFile)!, Path.GetFileName(bobFile));
        var otherBytes = await File.ReadAllBytesAsync(bobFile);
        await File.WriteAllBytesAsync(misplaced, otherBytes);

        await using var change = Open("alice", upgrade: true);
        var rejected = await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await change.MigrateKeysAsync(RepositoryKeyMigrationTarget.LocalCache, previous));
        StringAssert.Contains(rejected.Message, "another account");
        CollectionAssert.AreEqual(otherBytes, await File.ReadAllBytesAsync(misplaced));
        if (misplaced != originalFile)
        {
            CollectionAssert.AreEqual(originalBytes, await File.ReadAllBytesAsync(originalFile));
            File.Delete(misplaced);
        }
        else await File.WriteAllBytesAsync(originalFile, originalBytes);
        Assert.AreEqual(new EncryptionRotationResult(1, 1, 0),
            await change.MigrateKeysAsync(RepositoryKeyMigrationTarget.LocalCache, previous));
    }

    [TestMethod]
    [DataRow("file")]
    [DataRow("segment-core")]
    [DataRow("atlas")]
    public async Task ManagedKeys_FreshDeviceNeverInventsAMigratedCacheThenCanOpenWithScopedEncryption(string providerId)
    {
        var port = FreeSetupPort();
        var manifest = InterfaceManifest<IPrivateNote>();
        var profile = Setup(provider: providerId, manifest: manifest);
        var cache = Path.Combine(_root, "device");
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        var registry = new ManagedSetupRegistry([ManagedSetupRegistration.ForContract<IPrivateNote>(profile, store, _ => true)],
            TcpManagedSetupAuthority.Audience(SetupConnection(port)), new RsaManagedSetupSigner(_key), TimeSpan.FromDays(1));
        await using var host = await TcpStoreHost.StartAsync(registry.Configure(HostOptions(store) with
            { Stores = [], AuthorizeIdentity = null, ListenEndPoint = new(IPAddress.Loopback, port), DefaultAccessPolicy = null }));
        var keys = new TestScopeKeys();
        var options = new TcpRepositoryOptions<IPrivateNote>
        {
            Connection = SetupConnection(port, "alice") with { Manifest = manifest }, ScopedKeys = keys,
            Contract = new VersionedPrivateNotes("1.0.0"), RuntimeTypes = new(typeof(PrivateNote))
        };
        var model = ManagedRepositoryModel<IPrivateNote>.FromTcp(options);
        LocalRemoteRepository<IPrivateNote> Open() => LocalRemoteRepositoryFactory.CreateFromServer(
            Authority(port, contract: manifest.ContractIdentity, subject: "alice"), [model], [NoteProvider(providerId)], cache,
            "alice", new NoteMapper(), retryDelay: TimeSpan.FromMilliseconds(100));
        await using (var fresh = Open())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await fresh.MigrateKeysAsync(RepositoryKeyMigrationTarget.LocalCache));
            Assert.IsNull(fresh.RunningVersion);
            Assert.AreEqual(0, keys.Lookups.Count);
            await fresh.InitializeAsync();
            await Until(() => Task.FromResult(fresh.Connection.State == RepositoryConnectionState.Online));
            Assert.IsNull(await fresh.QueryFirstAsync(_ => true));
        }
        await using (var empty = Open())
            Assert.AreEqual(new EncryptionRotationResult(0, 0, 0),
                await empty.MigrateKeysAsync(RepositoryKeyMigrationTarget.LocalCache));
        // An unreadable local receipt must still block the cache, but should never force
        // remote-only maintenance to open, replace or repair that cache.
        var receipt = Path.Combine(Directory.GetDirectories(cache).Single(), "running-version.json");
        await File.WriteAllTextAsync(receipt, "{}");
        await using var repair = Open();
        Assert.AreEqual(new EncryptionRotationResult(0, 0, 0),
            await repair.MigrateKeysAsync(RepositoryKeyMigrationTarget.RemoteStore));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await repair.MigrateKeysAsync(RepositoryKeyMigrationTarget.LocalCache));
        Assert.AreEqual("{}", await File.ReadAllTextAsync(receipt));
    }

    public sealed class UpgradePrivateNote : IPrivateNote, IMigration
    {
        public string Name { get; set; } = "";
        public int Score { get; set; }
        [IgnoreDataMember] public IObjectEnvelope<IPrivateNote>? Envelope { get; private set; }
        [IgnoreDataMember] public string SourceVersion => "1.0.0";
        [IgnoreDataMember] public string TargetVersion => "2.0.0";
        public bool Up() { Score += 10; return true; }
        public bool Down() => throw new NotSupportedException();
    }

    private sealed class VersionedPrivateNotes(string version) : IDbContractConfigDto<IPrivateNote>
    {
        public string EnvelopeDICacheKey => "notes";
        public string ContractName => "PrivateNote";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? DataRoot => null;
        public string? ActiveVersion => version;
        public ContractRepositoryType RepositoryType => ContractRepositoryType.Remote;
        public InterfaceDB.Engine.Storage.StoragePolicy? StoragePolicy => null;
    }

    [TestMethod]
    [DataRow("file")]
    [DataRow("segment-core")]
    [DataRow("atlas")]
    public async Task ManagedKeys_ServerCanUpgradeWhileOfflineCacheStillNeedsItsPreviousKey(string providerId)
    {
        var port = FreeSetupPort();
        var first = InterfaceManifest<IPrivateNote>();
        var second = first with { ContractVersion = "2.0.0", ContractSchemaHash = "notes-v2" };
        var keys = new TestScopeKeys();
        var types = new StoredRuntimeTypeAllowlist<IPrivateNote>(typeof(PrivateNote), typeof(UpgradePrivateNote));
        var codec = new BinaryObjectSerializer<IPrivateNote>(runtimeTypeAllowlist: types);
        var root = Path.Combine(_root, "master");
        var cache = Path.Combine(_root, "cache");
        TcpRepositoryOptions<IPrivateNote> ClientOptions(CompatibilityManifest manifest) => new()
        {
            Connection = SetupConnection(port, "alice") with { Manifest = manifest }, ScopedKeys = keys,
            Contract = new VersionedPrivateNotes(manifest.ContractVersion), RuntimeTypes = types
        };
        LocalRemoteRepository<IPrivateNote> Open() => LocalRemoteRepositoryFactory.CreateFromServer(
            Authority(port, contract: first.ContractIdentity, subject: "alice"),
            [ManagedRepositoryModel<IPrivateNote>.FromTcp(ClientOptions(first)),
             ManagedRepositoryModel<IPrivateNote>.FromTcp(ClientOptions(second))], [NoteProvider(providerId)], cache,
            "alice", new NoteMapper(), [new UpgradePrivateNote()], TimeSpan.FromMilliseconds(100));
        ValueTask<TcpStoreHost> Start(VersionedTcpStore database, CompatibilityManifest manifest)
        {
            var setup = Setup(provider: providerId, mode: RepositoryReadPreference.LocalFirst, manifest: manifest);
            var store = database.Registration.Store;
            var registry = new ManagedSetupRegistry([ManagedSetupRegistration.ForContract<IPrivateNote>(setup, store, _ => true)],
                TcpManagedSetupAuthority.Audience(SetupConnection(port)), new RsaManagedSetupSigner(_key), TimeSpan.FromDays(1));
            return TcpStoreHost.StartAsync(registry.Configure(HostOptions(store) with
                { Stores = [], AuthorizeIdentity = null, DefaultAccessPolicy = null, ListenEndPoint = new(IPAddress.Loopback, port) }));
        }
        IObjectEnvelope<IPrivateNote> Decode(CompatibilityManifest manifest, string physicalKey, byte[] bytes)
        {
            var scope = RepositoryKeyScope.ForStoredRecord<IPrivateNote>("people", manifest, physicalKey, out var key);
            Assert.AreEqual(keys.Lookups[0].ScopeId, scope.ScopeId);
            var envelope = codec.Deserialize(scope.CreateEncryptor(keys).Decrypt(bytes,
                scope.RecordContext(new VersionedPrivateNotes(manifest.ContractVersion), key)));
            Assert.AreEqual(key, envelope.EnvelopeCacheKey);
            Assert.AreEqual(manifest.ContractVersion, envelope.VersionTag);
            return envelope;
        }
        var v1 = new TcpStoreVersion(first, null, (key, bytes) => Decode(first, key, bytes));
        var v2 = new TcpStoreVersion(second, (previous, physicalKey, bytes, _) =>
        {
            var note = Decode(previous, physicalKey, bytes);
            note.ObjectInstance!.Score += 10;
            note.VersionTag = second.ContractVersion;
            var scope = RepositoryKeyScope.ForStoredRecord<IPrivateNote>("people", second, physicalKey, out var key);
            return ValueTask.FromResult(scope.CreateEncryptor(keys).Encrypt(codec.Serialize(note),
                scope.RecordContext(new VersionedPrivateNotes(second.ContractVersion), key)));
        }, (key, bytes) => Decode(second, key, bytes));
        await using (var database = await VersionedTcpStore.OpenAsync(root, "people", [v1]))
        await using (var host = await Start(database, first))
        await using (var device = Open())
        {
            await using (var remote = new TcpRepository<IPrivateNote>(ClientOptions(first)))
                await remote.SaveWithExtensionMetadataAsync(new PrivateNote { Name = "note", Score = 2 }, "note", null,
                    new EnvelopeWriteCondition(0, ExpectedMissing: true));
            await device.InitializeAsync();
            await Until(async () => device.Connection.State == RepositoryConnectionState.Online
                && (await device.QueryFirstAsync(_ => true))?.Score == 2);
            await host.DisposeAsync();
            await Until(() => Task.FromResult(device.Connection.IsDowntime));
            var edit = await device.QuerySingleAsync(_ => true);
            edit.Score = 7;
            await device.SaveAsync(edit);
        }
        keys.Rotate();
        await using var upgraded = await VersionedTcpStore.OpenAsync(root, "people", [v1, v2]);
        await using var server = await Start(upgraded, second);
        await using var returned = Open();
        Assert.AreEqual(new EncryptionRotationResult(1, 1, 0),
            await returned.MigrateKeysAsync(RepositoryKeyMigrationTarget.LocalCache));
        keys.Keys.Remove("initial");
        await returned.InitializeAsync();
        Assert.AreEqual("2.0.0", returned.RunningVersion);
        await using var final = new TcpRepository<IPrivateNote>(ClientOptions(second));
        await Until(async () => returned.Connection.State == RepositoryConnectionState.Online &&
            (await final.QuerySingleAsync(_ => true)).Score == 17);
        Assert.AreEqual(17, (await returned.QuerySingleAsync(_ => true)).Score);
        Assert.AreEqual(1, keys.Lookups.Select(scope => scope.ScopeId).Distinct().Count());
    }

    [TestMethod]
    [DataRow("file", RepositoryReadPreference.LocalFirst, false)]
    [DataRow("segment-core", RepositoryReadPreference.LocalFirst, false)]
    [DataRow("atlas", RepositoryReadPreference.LocalFirst, false)]
    [DataRow("file", RepositoryReadPreference.RemoteFirst, false)]
    [DataRow("segment-core", RepositoryReadPreference.RemoteFirst, false)]
    [DataRow("atlas", RepositoryReadPreference.RemoteFirst, false)]
    [DataRow("file", RepositoryReadPreference.RemoteFirst, true)]
    [DataRow("segment-core", RepositoryReadPreference.LocalFirst, true)]
    [DataRow("atlas", RepositoryReadPreference.RemoteFirst, true)]
    public async Task ManagedKeys_ConvertPendingEditsAndRemoteSeparatelyThenRotateWithNoDataLoss(
        string providerId, RepositoryReadPreference preference, bool directory)
    {
        var port = FreeSetupPort();
        var manifest = InterfaceManifest<IPrivateNote>();
        var profile = Setup(provider: providerId, mode: preference, manifest: manifest);
        var provider = NoteProvider(providerId);
        var cache = Path.Combine(_root, "device");
        var receipts = Path.Combine(_root, "approvals.json");
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        var registry = new ManagedSetupRegistry([ManagedSetupRegistration.ForContract<IPrivateNote>(profile, store, _ => true)],
            TcpManagedSetupAuthority.Audience(SetupConnection(port)), new RsaManagedSetupSigner(_key), TimeSpan.FromDays(1));
        var hostOptions = HostOptions(store) with
        {
            Stores = [], AuthorizeIdentity = null, ListenEndPoint = new(IPAddress.Loopback, port), MaximumConnections = 32,
            DefaultAccessPolicy = null
        };
        if (directory) hostOptions = hostOptions with
        {
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, AuthenticationProvider = new DirectoryAuthentication(),
            TokenValidator = null
        };
        ValueTask<TcpStoreHost> Start() => TcpStoreHost.StartAsync(registry.Configure(hostOptions));
        var previous = new SerializerKey();
        var old = new AesGcmEncryptor(previous);
        var keys = new TestScopeKeys();
        TcpRepositoryOptions<IPrivateNote> OptionsFor(string account, bool scoped)
        {
            var connection = SetupConnection(port, account) with { Manifest = manifest };
            if (directory)
            {
                var login = new DirectoryLogin(account);
                connection = connection with { AuthenticationMode = TcpStoreAuthenticationMode.Provider,
                    TokenProvider = null, CredentialsProvider = login, AccountSession = login };
            }
            return new()
            {
                Connection = connection, Contract = new InterfaceScopeConfig<IPrivateNote>(null, ContractRepositoryType.Remote),
                RuntimeTypes = new(typeof(PrivateNote)), Encryptor = scoped ? new EncryptionNone() : old,
                ScopedKeys = scoped ? keys : null
            };
        }
        LocalRemoteRepository<IPrivateNote> Open(bool scoped, bool newDevice = false)
        {
            var options = OptionsFor("alice", scoped);
            var authority = new TcpManagedSetupAuthority(options.Connection, "mobile", manifest.ContractIdentity,
                new RsaManagedSetupVerifier(_key.ExportSubjectPublicKeyInfo()),
                new FileManagedSetupReceiptStore(newDevice ? Path.Combine(_root, "second.json") : receipts));
            return LocalRemoteRepositoryFactory.CreateFromServer(authority, [ManagedRepositoryModel<IPrivateNote>.FromTcp(options)],
                [provider], newDevice ? Path.Combine(_root, "second") : cache, newDevice ? "second" : "device",
                new NoteMapper(), retryDelay: TimeSpan.FromMilliseconds(100));
        }
        async Task Seed(string account, int score, string name = "note")
        {
            await using var remote = new TcpRepository<IPrivateNote>(OptionsFor(account, false));
            await remote.SaveWithExtensionMetadataAsync(new PrivateNote { Name = name, Score = score }, name, null,
                new EnvelopeWriteCondition(0, ExpectedMissing: true));
        }
        var local = RepositoryKeyMigrationTarget.LocalCache;
        var server = RepositoryKeyMigrationTarget.RemoteStore;
        var host = await Start();
        try
        {
            await Seed("alice", 7);
            await Seed("alice", 8, "retire");
            await Seed("bob", 91);
            await using (var before = Open(false))
            {
                await before.InitializeAsync();
                await Until(async () => before.Connection.State == RepositoryConnectionState.Online &&
                    (await before.QueryFirstAsync(n => n.Name == "note"))?.Score == 7 &&
                    (await before.QueryFirstAsync(n => n.Name == "retire"))?.Score == 8);
                await host.DisposeAsync();
                await Until(() => Task.FromResult(before.Connection.IsDowntime));
                var pending = await before.QuerySingleAsync(n => n.Name == "note");
                pending.Score = 42;
                await before.SaveAsync(pending);
                await before.DeleteAsync(await before.QuerySingleAsync(n => n.Name == "retire"));
                Assert.IsNull(await before.QueryFirstAsync(n => n.Name == "retire"));
            }
            var root = Directory.GetDirectories(cache).Single();
            var cursor = Path.Combine(root, "cursor-1.0.0.json");
            var activation = Path.Combine(root, "running-version.json");
            var originalCursor = await File.ReadAllBytesAsync(cursor);
            var originalVersion = await File.ReadAllBytesAsync(activation);
            if (directory) host = await Start();

            await using (var change = Open(true))
            {
                await Assert.ThrowsAsync<CryptographicException>(async () =>
                    await change.MigrateKeysAsync(local, new SerializerKey()));
                Assert.AreEqual(new EncryptionRotationResult(2, 2, 0), await change.MigrateKeysAsync(local, previous));
                Assert.AreEqual(new EncryptionRotationResult(2, 0, 2), await change.MigrateKeysAsync(local));
                Assert.IsNull(change.RunningVersion);
                CollectionAssert.AreEqual(originalCursor, await File.ReadAllBytesAsync(cursor));
                CollectionAssert.AreEqual(originalVersion, await File.ReadAllBytesAsync(activation));
                if (!directory)
                {
                    await change.InitializeAsync();
                    Assert.AreEqual(42, (await change.QuerySingleAsync(_ => true)).Score);
                    await Assert.ThrowsAsync<InvalidOperationException>(async () => await change.MigrateKeysAsync(local));
                }
            }
            if (!directory) host = await Start();
            await using (var change = Open(true))
            {
                Assert.AreEqual(new EncryptionRotationResult(2, 2, 0), await change.MigrateKeysAsync(server, previous));
                Assert.AreEqual(new EncryptionRotationResult(2, 0, 2), await change.MigrateKeysAsync(server));
                keys.Rotate();
                Assert.AreEqual(new EncryptionRotationResult(2, 2, 0), await change.MigrateKeysAsync(server));
                Assert.AreEqual(new EncryptionRotationResult(2, 2, 0), await change.MigrateKeysAsync(local));
            }
            keys.Keys.Remove("initial");
            await using var current = Open(true);
            await current.InitializeAsync();
            await using var alice = new TcpRepository<IPrivateNote>(OptionsFor("alice", true));
            await Until(async () => current.Connection.State == RepositoryConnectionState.Online
                && (await alice.QueryFirstByStorageKeyAsync("note"))?.Score == 42
                && (await alice.QueryFirstByStorageKeyAsync("retire"))?.Envelope?.ExtensionMetadata is not null);
            Assert.AreEqual(42, (await current.QuerySingleAsync(_ => true)).Score);
            await using var fresh = Open(true, newDevice: true);
            await fresh.InitializeAsync();
            await Until(async () => fresh.Connection.State == RepositoryConnectionState.Online
                && (await fresh.QueryFirstAsync(n => n.Name == "note"))?.Score == 42);
            Assert.IsNull(await fresh.QueryFirstAsync(n => n.Name == "retire"),
                "A fresh device must honor the offline deletion after key migration and rotation.");
            await using var bob = new TcpRepository<IPrivateNote>(OptionsFor("bob", false));
            Assert.AreEqual(91, (await bob.QuerySingleAsync(_ => true)).Score);
            Assert.AreEqual(1, keys.Lookups.Select(scope => scope.ScopeId).Distinct().Count());
            Assert.AreEqual(1, Directory.GetDirectories(cache).Length);
        }
        finally { await host.DisposeAsync(); }
    }
}
