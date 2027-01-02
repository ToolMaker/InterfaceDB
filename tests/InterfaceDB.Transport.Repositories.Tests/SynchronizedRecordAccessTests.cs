// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net;
using System.Text;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Managed;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private static readonly TcpRecordFields<IRemotePerson> SyncFields =
        new TcpRecordFields<IRemotePerson>("sync-test-v1", () => new RemotePerson())
            .Editable(p => p.Name).ReadOnly(p => p.Score);
    private static readonly TcpRecordIdentity<IRemotePerson> SyncIdentity =
        new("person-id-v1", p => p.Name, key => new RemotePerson { Name = key });

    private sealed class PersonRecordRules : ITcpRecordWritePolicy<IRemotePerson>
    {
        internal bool PermitDelete { get; set; } = true;
        public bool PrepareSave(DataAccessContext context, string recordId, IRemotePerson? current, IRemotePerson candidate)
        {
            candidate.Score = (current?.Score ?? 41) + 1;
            return context.Identity?.SecurityIdentity is not null && candidate.Name == (recordId == "physical-9" ? "member" : recordId);
        }

        public bool AllowDelete(DataAccessContext context, string recordId, IRemotePerson current)
            => PermitDelete && current.Name == (recordId == "physical-9" ? "member" : recordId);
    }

    private static TcpStoreRegistration SyncRegistration(IEncodedEnvelopeStore store, CompatibilityManifest manifest,
        PersonRecordRules? rules = null) => new TcpStoreRegistration("people", manifest, store)
        { AccessPolicy = new SubjectDataAccessPolicy() }
        .WithSynchronizedRecordAccess(new PersonConfig(),
            new BinaryObjectSerializer<IRemotePerson>(runtimeTypeAllowlist: new(typeof(RemotePerson))),
            SyncFields, rules ?? new(), SyncIdentity);

    private ValueTask<TcpStoreHost> SyncHost(IEncodedEnvelopeStore store, PersonRecordRules? rules = null)
        => TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [SyncRegistration(store, Manifest(), rules)] });

    private TcpRepository<IRemotePerson> SyncRemote(TcpStoreHost host, string subject = "parent-a")
        => new(Options(host, Token(subject)).WithSynchronizedRecordAccess(SyncFields, SyncIdentity));

    [TestMethod]
    [DataRow(RepositoryReadPreference.LocalFirst)]
    [DataRow(RepositoryReadPreference.RemoteFirst)]
    public async Task RecordAccess_CompositionUsesConfirmedValuesAndAuthorizedDeletion(RepositoryReadPreference mode)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var rules = new PersonRecordRules();
        await using var host = await SyncHost(store, rules);
        await using var remote = SyncRemote(host);
        await using var cache = Cache("cache");
        await using var repository = Compose(cache, remote, mode);
        var result = await repository.SaveAsync(new RemotePerson { Name = "person", Score = 1234 });
        if (mode == RepositoryReadPreference.RemoteFirst) Assert.AreEqual(42, result.Score);
        var sync = await repository.SynchronizeAsync();
        Assert.IsTrue(sync.IsSuccessful, FailureText(sync));
        Assert.AreEqual(42, (await Local(cache).QuerySingleAsync(_ => true)).Score);
        await using (var other = SyncRemote(host, "parent-b"))
            Assert.IsNull(await other.QueryFirstAsync(_ => true));
        var current = await repository.QuerySingleAsync(_ => true);
        current.Score = -1;
        await repository.SaveAsync(current);
        sync = await repository.SynchronizeAsync();
        Assert.IsTrue(sync.IsSuccessful, FailureText(sync));
        Assert.AreEqual(43, (await Local(cache).QuerySingleAsync(_ => true)).Score);
        Assert.AreEqual(43, (await remote.QuerySingleAsync(_ => true)).Score);
        var latest = await repository.QuerySingleAsync(_ => true);
        Assert.IsTrue(await repository.DeleteAsync(latest));
        sync = await repository.SynchronizeAsync();
        Assert.IsTrue(sync.IsSuccessful, FailureText(sync));
        Assert.IsNull(await repository.QueryFirstAsync(_ => true));
        await using var listener = Cache("listener");
        await using var observing = Compose(listener, remote, RepositoryReadPreference.RemoteFirst);
        Assert.IsNull(await observing.QueryFirstAsync(_ => true));
    }

    [TestMethod]
    public async Task RecordAccess_DeletedViewKeepsOnlyLogicalIdEvenForAnExistingDifferentPhysicalKey()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await SyncHost(store);
        await using var remote = SyncRemote(host);
        var saved = await remote.SaveWithExtensionMetadataAsync(new RemotePerson { Name = "member" },
            "physical-9", null, new InterfaceDB.Repositories.Envelopes.EnvelopeWriteCondition(0, ExpectedMissing: true));
        var firstReceipt = saved.Envelope!.ExtensionMetadata;
        var edit = await remote.SaveAsync(saved);
        Assert.AreEqual(43, edit.Score);
        Assert.IsFalse(firstReceipt!.AsSpan().SequenceEqual(edit.Envelope!.ExtensionMetadata));
        await using var cache = Cache("marker");
        await using var repository = Compose(cache, remote, RepositoryReadPreference.RemoteFirst);
        var original = await repository.QuerySingleAsync(_ => true);
        Assert.AreEqual("member", original.Name);
        Assert.IsTrue(await repository.DeleteAsync(original));
        var options = Options(host, Token("parent-a")).WithSynchronizedRecordAccess(SyncFields, SyncIdentity);
        await using (var wire = await TcpEncodedEnvelopeStore.ConnectAsync(options.Connection))
        {
            var deleted = (await wire.GetAsync("physical-9"))!;
            ReadOnlyMemory<byte> marker = deleted.AsMemory(TcpRecordProtocol.HeaderBytes);
            var receipt = RecordReceipt.Read(ref marker);
            Assert.IsTrue(receipt.Deleted);
            Assert.AreNotEqual(Guid.Empty, receipt.OperationId);
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes("member"), marker.ToArray());
        }
        Assert.IsNull(await repository.QueryFirstAsync(_ => true));
        var recreated = await repository.SaveAsync(new RemotePerson { Name = "member", Score = 999 });
        Assert.AreEqual(42, recreated.Score, "Recreation must run insert rules and discard prior protected values.");
        Assert.AreEqual("physical-9", (await remote.QuerySingleAsync(_ => true)).Envelope!.EnvelopeCacheKey);
    }

    [TestMethod]
    public async Task RecordAccess_SynchronizedDeleteNeedsPermissionAndCannotBeReopenedAsDirect()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using (var host = await SyncHost(store))
        await using (var remote = SyncRemote(host))
        {
            var created = await Seed(remote, "item", 0);
            var options = Options(host, Token("parent-a")).WithSynchronizedRecordAccess(SyncFields, SyncIdentity);
            var restricted = options.Connection with { RequiredCapabilities = EncodedStoreCapabilities.All & ~EncodedStoreCapabilities.Delete };
            await using var wire = await TcpEncodedEnvelopeStore.ConnectAsync(restricted);
            await wire.ExecuteAsync(new() { Command = EncodedStoreCommand.ReserveRevisions, PageSize = 1 });
            var receipt = new RecordReceipt(Guid.NewGuid(), true);
            var mutation = new EncodedMutation("item", receipt.Attach("item"u8.ToArray()))
                {
                    ExpectedRevision = created.Envelope!.RevisionTimestampUtcMicroseconds,
                    IdentityProof = TcpRecordProtocol.ReadProof((await wire.GetAsync("item"))!)
                };
            // An ordinary update cannot carry the deletion marker. The dedicated command also needs Delete.
            var update = new EncodedStoreRequest { Command = EncodedStoreCommand.CommitRecords, Mutations = [mutation] };
            var invalid = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await wire.ExecuteAsync(update));
            Assert.AreEqual(RemoteErrorCode.InvalidRequest, invalid.Code);
            var denied = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () =>
                await wire.ExecuteAsync(update with { Command = EncodedStoreCommand.CommitTombstones }));
            Assert.AreEqual(RemoteErrorCode.UnsupportedCapability, denied.Code);
            var bytes = await wire.GetAsync("item");
            Assert.AreEqual(created.Envelope.RevisionTimestampUtcMicroseconds, TcpRecordProtocol.Reference("item", bytes!).Revision);
        }
        var direct = new TcpStoreRegistration("people", Manifest(), store)
            .WithRecordAccess(new PersonConfig(), Serializer(), SyncFields, new PersonRecordRules());
        await using var restarted = await TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [direct] });
        await using var reader = new TcpRepository<IRemotePerson>(Options(restarted, Token("parent-a")).WithRecordAccess(SyncFields));
        var incompatible = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await reader.QueryFirstAsync(_ => true));
        Assert.AreEqual(RemoteErrorCode.StorageFailure, incompatible.Code);
    }

    [TestMethod]
    public async Task RecordAccess_SignedVersionUpgradePreservesPendingEditsAndUsesNewHostValues()
    {
        var port = FreeSetupPort();
        var masterPath = Path.Combine(_root, "master");
        var cache = Path.Combine(_root, "cache");
        var config1 = new VersionPersonConfig("1.0.0");
        var config2 = new VersionPersonConfig("2.0.0");
        var first = Setup(provider: "segment-core");
        var second = Setup(provider: "segment-core", manifest: Manifest2());
        ValueTask<TcpStoreHost> Start(VersionedTcpStore master, ManagedClientSetup setup, VersionPersonConfig contract)
        {
            var binding = (master.Registration with { Manifest = setup.Manifest, AccessPolicy = new SubjectDataAccessPolicy() })
                .WithSynchronizedRecordAccess(contract, Serializer(), SyncFields, new PersonRecordRules(), SyncIdentity);
            var signed = ManagedSetupRegistration.ForSynchronizedRecords(setup, binding, _ => true);
            var registry = new ManagedSetupRegistry([signed], TcpManagedSetupAuthority.Audience(SetupConnection(port)),
                new RsaManagedSetupSigner(_key), TimeSpan.FromDays(1));
            return TcpStoreHost.StartAsync(registry.Configure(HostOptions(master.Registration.Store) with
            { Stores = [], AuthorizeIdentity = null, ListenEndPoint = new(IPAddress.Loopback, port), MaximumConnections = 32 }));
        }
        var v1 = new TcpRepositoryOptions<IRemotePerson>
        {
            Connection = SetupConnection(port) with { StoreAlias = "people", Manifest = first.Manifest },
            Contract = config1, RuntimeTypes = new(typeof(RemotePerson), typeof(PersonMigration))
        };
        var v2 = v1 with { Contract = config2, Connection = v1.Connection with { Manifest = second.Manifest } };
        ManagedRepositoryModel<IRemotePerson>[] models = [ManagedRepositoryModel<IRemotePerson>.FromTcp(v1.WithSynchronizedRecordAccess(SyncFields, SyncIdentity)),
            ManagedRepositoryModel<IRemotePerson>.FromTcp(v2.WithSynchronizedRecordAccess(SyncFields, SyncIdentity))];
        LocalRemoteRepository<IRemotePerson> Open() => LocalRemoteRepositoryFactory.CreateFromServer(Authority(port),
            models, Providers(), cache, "parent-a", new PersonMapper(), [new PersonMigration()], TimeSpan.FromMilliseconds(50));
        await using (var master = await VersionedTcpStore.OpenAsync(masterPath, "people", [StoreV1()]))
        await using (var host = await Start(master, first, config1))
        await using (var managed = Open())
        {
            await managed.InitializeAsync();
            await Until(() => Task.FromResult(managed.Connection.State == RepositoryConnectionState.Online));
            Assert.AreEqual(42, (await managed.SaveAsync(new RemotePerson { Name = "item" })).Score);
            // Remote-first acknowledges the server before pub/sub fills the cache. Complete the
            // refresh before simulating loss of connectivity, so the local edit has a known base.
            Assert.AreEqual(42, (await managed.QuerySingleAsync(_ => true)).Score);
            await host.DisposeAsync();
            await Until(() => Task.FromResult(managed.Connection.IsDowntime));
            var pending = await managed.QuerySingleAsync(_ => true);
            pending.Score = 1000;
            await managed.SaveAsync(pending);
        }
        await using var upgraded = await VersionedTcpStore.OpenAsync(masterPath, "people", [StoreV1(), StoreV2()]);
        await using var next = await Start(upgraded, second, config2);
        await using var reopened = Open();
        await reopened.InitializeAsync();
        await Until(() => Task.FromResult(reopened.RunningVersion == "2.0.0" && reopened.Connection.State == RepositoryConnectionState.Online));
        // V1 saved 42. The trusted migration adds 10. The pending edit increments the counter once.
        Assert.AreEqual(53, (await reopened.QuerySingleAsync(_ => true)).Score);
        await using var peer = new TcpRepository<IRemotePerson>(v2.WithSynchronizedRecordAccess(SyncFields, SyncIdentity));
        Assert.AreEqual(53, (await peer.QuerySingleAsync(_ => true)).Score);
    }

    [TestMethod]
    public async Task RecordAccess_OfflineCreateThenDeleteOnlyReplaysItsId()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await SyncHost(store);
        await using var remote = SyncRemote(host);
        await using var cache = Cache("offline");
        await using var repository = Compose(cache, remote, RepositoryReadPreference.LocalFirst);
        var created = await repository.SaveAsync(new RemotePerson { Name = "temporary", Score = 4123 });
        Assert.IsTrue(await repository.DeleteAsync(created));
        var result = await repository.SynchronizeAsync();
        Assert.IsTrue(result.IsSuccessful, FailureText(result));
        Assert.AreEqual(1, result.PeerCommits);
        Assert.IsNull(await repository.QueryFirstAsync(_ => true));
        var marker = await remote.QuerySingleAsync(_ => true);
        Assert.AreEqual("temporary", marker.Name);
        Assert.AreEqual(0, marker.Score);
    }

    [TestMethod]
    public async Task RecordAccess_RefusedTombstoneLeavesCommittedValueAndPendingEdit()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var rules = new PersonRecordRules { PermitDelete = false };
        await using var host = await SyncHost(store, rules);
        await using var remote = SyncRemote(host);
        await using var cache = Cache("cache");
        await using var repository = Compose(cache, remote, RepositoryReadPreference.LocalFirst);
        await repository.SaveAsync(new RemotePerson { Name = "person" });
        Assert.IsTrue((await repository.SynchronizeAsync()).IsSuccessful);
        await repository.DeleteAsync(await repository.QuerySingleAsync(_ => true));
        Assert.AreEqual(1, (await repository.SynchronizeAsync()).Failures.Count);
        await using var listener = Cache("listener");
        await using var observing = Compose(listener, remote, RepositoryReadPreference.RemoteFirst);
        Assert.AreEqual(42, (await observing.QuerySingleAsync(_ => true)).Score);
        rules.PermitDelete = true;
        Assert.AreEqual(1, (await repository.SynchronizeAsync()).Acknowledgements);
        Assert.IsNull(await observing.QueryFirstAsync(_ => true));
    }

    [TestMethod]
    public async Task RecordAccess_LostAcknowledgementUsesReceiptWithoutRepeatingWrite()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var dropped = new DropAcknowledgement(store);
        await using var host = await SyncHost(dropped);
        await using var remote = SyncRemote(host);
        await using var cache = Cache("ack");
        await using var repository = Compose(cache, remote, RepositoryReadPreference.LocalFirst);
        await repository.SaveAsync(new RemotePerson { Name = "person", Score = 8 });
        Assert.AreEqual(1, (await repository.SynchronizeAsync()).Failures.Count);
        var reconciled = await repository.SynchronizeAsync();
        Assert.IsTrue(reconciled.IsSuccessful, FailureText(reconciled));
        Assert.AreEqual(0, reconciled.PeerCommits);
        Assert.AreEqual(1, reconciled.Acknowledgements);
        Assert.AreEqual(1, dropped.Mutations);
        Assert.AreEqual(42, (await repository.QuerySingleAsync(_ => true)).Score);
    }

    [TestMethod]
    [DataRow("file", RepositoryReadPreference.LocalFirst)]
    [DataRow("segment-core", RepositoryReadPreference.RemoteFirst)]
    [DataRow("atlas", RepositoryReadPreference.RemoteFirst)]
    public async Task RecordAccess_SignedSetupBindsSchemaAndSurvivesOfflineReplay(string provider, RepositoryReadPreference preference)
    {
        var port = FreeSetupPort();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "master"));
        var setup = Setup(provider: provider, mode: preference);
        var registration = SyncRegistration(store, setup.Manifest);
        Assert.ThrowsExactly<ArgumentException>(() => ManagedSetupRegistration.ForSynchronizedRecords(
            setup with { Manifest = setup.Manifest with { EnvelopeFormat = "other" } }, registration, _ => true));
        var profile = ManagedSetupRegistration.ForSynchronizedRecords(setup, registration,
            identity => identity.Principal.FindFirst("sub")?.Value == "parent-a");
        var registry = new ManagedSetupRegistry([profile], TcpManagedSetupAuthority.Audience(SetupConnection(port)),
            new RsaManagedSetupSigner(_key), TimeSpan.FromDays(1));
        ValueTask<TcpStoreHost> Start() => TcpStoreHost.StartAsync(registry.Configure(HostOptions(store) with
        { Stores = [], AuthorizeIdentity = null, ListenEndPoint = new(IPAddress.Loopback, port), MaximumConnections = 32 }));
        await using var host = await Start();
        var options = Options(host, Token("parent-a")).WithSynchronizedRecordAccess(SyncFields, SyncIdentity);
        Assert.AreEqual(options.Connection.Manifest.EnvelopeFormat, profile.Client.Manifest.EnvelopeFormat);
        LocalRemoteRepository<IRemotePerson> Open() => LocalRemoteRepositoryFactory.CreateFromServer(Authority(port),
            [ManagedRepositoryModel<IRemotePerson>.FromTcp(options)], Providers(), Path.Combine(_root, "cache"),
            "parent-a", new PersonMapper(), retryDelay: TimeSpan.FromMilliseconds(50));
        // Seed a committed record before going offline. Its detached update must survive
        // a host restart (new proof key), alongside the original offline insert case.
        await using (var seed = new TcpRepository<IRemotePerson>(options with
            { Connection = options.Connection with { Manifest = profile.Client.Manifest } }))
            await Seed(seed, "existing", 0);
        await using (var managed = Open())
        {
            await managed.InitializeAsync();
            await Until(() => Task.FromResult(managed.Connection.State == RepositoryConnectionState.Online));
            var existing = await managed.QuerySingleAsync(person => person.Name == "existing");
            Assert.AreEqual(42, existing.Score);
            await host.DisposeAsync();
            await Until(() => Task.FromResult(managed.Connection.IsDowntime));
            existing.Score = 701;
            await managed.SaveAsync(existing);
            await managed.SaveAsync(new RemotePerson { Name = "person", Score = 700 });
        }
        await using var next = await Start();
        await using var reopened = Open();
        await reopened.InitializeAsync();
        await Until(async () => reopened.Connection.State == RepositoryConnectionState.Online
            && (await reopened.QueryFirstAsync(p => p.Name == "person"))?.Score == 42
            && (await reopened.QueryFirstAsync(p => p.Name == "existing"))?.Score == 43);
        Assert.AreEqual(preference, reopened.EffectiveReadPreference);
        await using var peer = new TcpRepository<IRemotePerson>(options with
        { Connection = options.Connection with { Manifest = profile.Client.Manifest } });
        Assert.AreEqual(42, (await peer.QuerySingleAsync(p => p.Name == "person")).Score);
        Assert.AreEqual(43, (await peer.QuerySingleAsync(p => p.Name == "existing")).Score);
    }

    private sealed class PrivateRecordRules : ITcpRecordWritePolicy<IPrivateNote>
    {
        public bool PrepareSave(DataAccessContext context, string recordId, IPrivateNote? current, IPrivateNote candidate)
            => candidate.Name == recordId && candidate.Score >= 0;
        public bool AllowDelete(DataAccessContext context, string recordId, IPrivateNote current) => false;
    }

    [TestMethod]
    [DataRow("file")]
    [DataRow("segment-core")]
    [DataRow("atlas")]
    public async Task RecordAccess_ManagedCacheUsesItsOwnKeysAndCannotRotateHostKeys(string provider)
    {
        var port = FreeSetupPort();
        var manifest = InterfaceManifest<IPrivateNote>();
        var setup = Setup(provider: provider, manifest: manifest);
        var fields = new TcpRecordFields<IPrivateNote>("private-v1", () => new PrivateNote())
            .Editable(item => item.Name).Editable(item => item.Score);
        var identity = new TcpRecordIdentity<IPrivateNote>("name-v1", item => item.Name, id => new PrivateNote { Name = id });
        var serverKeys = new TestScopeKeys();
        var deviceKeys = new TestScopeKeys();
        var contract = new VersionedPrivateNotes("1.0.0");
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "master"));
        var registration = new TcpStoreRegistration(setup.RemoteAlias, manifest, store)
            .WithSynchronizedRecordAccess(contract, new BinaryObjectSerializer<IPrivateNote>(runtimeTypeAllowlist: new(typeof(PrivateNote))),
                fields, new PrivateRecordRules(), identity, serverKeys);
        var registry = new ManagedSetupRegistry([ManagedSetupRegistration.ForSynchronizedRecords(setup, registration, _ => true)],
            TcpManagedSetupAuthority.Audience(SetupConnection(port)), new RsaManagedSetupSigner(_key), TimeSpan.FromDays(1));
        await using var host = await TcpStoreHost.StartAsync(registry.Configure(HostOptions(store) with
            { Stores = [], AuthorizeIdentity = null, ListenEndPoint = new(IPAddress.Loopback, port), DefaultAccessPolicy = null }));
        var options = new TcpRepositoryOptions<IPrivateNote>
        {
            Connection = SetupConnection(port, "alice") with { Manifest = manifest },
            Contract = contract, RuntimeTypes = new(typeof(PrivateNote))
        }.WithSynchronizedRecordAccess(fields, identity);
        var cache = Path.Combine(_root, "device");
        var model = ManagedRepositoryModel<IPrivateNote>.FromTcp(options) with { ScopedKeys = deviceKeys };
        LocalRemoteRepository<IPrivateNote> Open() => LocalRemoteRepositoryFactory.CreateFromServer(
            Authority(port, contract: manifest.ContractIdentity, subject: "alice"), [model], [NoteProvider(provider)],
            cache, "alice", new NoteMapper(), retryDelay: TimeSpan.FromMilliseconds(100));
        const string name = "private-device-record";
        await using (var managed = Open())
        {
            await managed.InitializeAsync();
            await Until(() => Task.FromResult(managed.Connection.State == RepositoryConnectionState.Online));
            await managed.SaveAsync(new PrivateNote { Name = name, Score = 57 });
            await Until(async () => (await managed.QueryFirstAsync(n => n.Name == name))?.Score == 57);
        }
        Assert.AreEqual(serverKeys.Lookups.First().Partition, deviceKeys.Lookups.First().Partition);
        if (provider == "file")
        {
            var payload = await File.ReadAllBytesAsync(Directory.EnumerateFiles(cache, "*.mpk", SearchOption.AllDirectories).Single());
            Assert.AreEqual(-1, payload.AsSpan().IndexOf(Encoding.UTF8.GetBytes(name)));
        }
        deviceKeys.Rotate();
        await using (var maintenance = Open())
        {
            await Assert.ThrowsAsync<NotSupportedException>(async () =>
                await maintenance.MigrateKeysAsync(RepositoryKeyMigrationTarget.RemoteStore));
            Assert.AreEqual(new EncryptionRotationResult(1, 1, 0),
                await maintenance.MigrateKeysAsync(RepositoryKeyMigrationTarget.LocalCache));
        }
        deviceKeys.Keys.Remove("initial");
        Assert.AreEqual("initial", serverKeys.GetActiveKeyId());
        await using var reopened = Open();
        await reopened.InitializeAsync();
        await Until(async () => reopened.Connection.State == RepositoryConnectionState.Online
            && (await reopened.QueryFirstAsync(item => item.Name == name))?.Score == 57);
    }
}
