// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using InterfaceDB.Serialization.Protobuf;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ServerSearch_ProjectedRefreshReadsOnlyChangesAndCurrentMatches(bool protobuf)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new RecordTestStore(storage);
        var indexes = new SearchFactoryProbe();
        var manifest = Manifest() with { EnvelopeFormat = ProtobufObjectSerializer<IRemotePerson>.EnvelopeFormat };
        var codec = CreateProtobufSerializer(true);
        var registration = protobuf
            ? new TcpStoreRegistration("people", manifest, store).WithRecordAccess(new PersonConfig(), codec, ProfileFields, new ProfileRules())
            : ProfileRegistration(store);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            Stores = [registration.WithServerSearch(new() { ReuseStableProjectedIndexes = true, IndexFactory = indexes })]
        });
        var options = protobuf ? WithSerializer(host, codec, manifest).WithRecordAccess(ProfileFields) : Profiles(host);
        await using var writer = new TcpRepository<IRemotePerson>(options);
        var input = await writer.SaveManyAsync(Enumerable.Range(0, 6).Select(i => new RemotePerson { Name = "item" + i }));
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        store.Completed = calls.Enqueue;
        Assert.IsNotNull(await writer.SearchFirstAsync(p => p.Name == "item1"));
        Assert.IsTrue(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
        Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.GetMany));
        var created = indexes.Created.Count;
        Assert.AreEqual(2, created);
        calls.Clear();
        await using var reader = new TcpRepository<IRemotePerson>(options);
        var warm = await reader.SearchFirstAsync(p => p.Name == "item2");
        Assert.IsNotNull(warm);
        Assert.IsTrue(calls.Any(c => c.Command == EncodedStoreCommand.Changes));
        Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
        Assert.AreEqual(1, calls.Where(c => c.Command == EncodedStoreCommand.GetMany).Sum(c => c.Keys!.Length));
        calls.Clear();
        Assert.IsNull(await reader.SearchFirstAsync(p => p.Name == "absent"));
        Assert.IsFalse(calls.Any(c => c.Command is EncodedStoreCommand.Enumerate or EncodedStoreCommand.GetMany));

        warm.Name = "updated";
        await reader.SaveAsync(warm); // A fresh proof on a retained hit must authorize a subsequent edit.
        await writer.DeleteAsync(input.First());
        await writer.SaveAsync(new RemotePerson { Name = "new" });
        calls.Clear();
        var all = await writer.SearchManyAsync(p => p.Score == 42).ToListAsync();
        CollectionAssert.AreEquivalent(new[] { "item1", "updated", "item3", "item4", "item5", "new" },
            all.Select(p => p.Name).ToArray());
        Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
        Assert.AreEqual(4, calls.Where(c => c.Command == EncodedStoreCommand.GetMany).Sum(c => c.Keys!.Length),
            "The new and changed rows have already been projected on this lease.");
        Assert.AreEqual(created, indexes.Created.Count);
        Assert.IsNull(await reader.SearchFirstAsync(p => p.Name == "item2"));
        Assert.IsNull(await reader.SearchFirstAsync(p => p.Name == "item0"));
        Assert.IsNotNull(await reader.SearchFirstAsync(p => p.Name == "updated"));
        Assert.IsNotNull(await reader.SearchFirstAsync(p => p.Name == "new"));
    }

    [TestMethod]
    [DataRow(false, 4)]
    [DataRow(true, 0)]
    [DataRow(true, 1)]
    public async Task ServerSearch_ProjectedRebuildsOnMissingHistoryOrDisabledReuse(bool reuse, int limit)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new RecordTestStore(storage);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            Stores = [ProfileRegistration(store).WithServerSearch(new()
                { ReuseStableProjectedIndexes = reuse, MaximumCachedPartitions = limit })]
        });
        await using var db = new TcpRepository<IRemotePerson>(Profiles(host));
        var row = await db.SaveAsync(new RemotePerson { Name = "before" });
        Assert.IsNotNull(await db.SearchFirstAsync(p => p.Name == "before"));
        row.Name = "after";
        await db.SaveAsync(row);
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        store.Completed = request =>
        {
            calls.Enqueue(request);
            if (request.Command == EncodedStoreCommand.Changes) throw new NotSupportedException();
        };
        Assert.IsNull(await db.SearchFirstAsync(p => p.Name == "before"));
        Assert.IsNotNull(await db.SearchFirstAsync(p => p.Name == "after"));
        Assert.AreEqual(2, calls.Count(c => c.Command == EncodedStoreCommand.Enumerate));
        Assert.AreEqual(reuse && limit != 0 ? 2 : 0, calls.Count(c => c.Command == EncodedStoreCommand.Changes));
    }

    [TestMethod]
    public async Task ServerSearch_ProjectedEvictsAndRebuildsOnlyWithinTheAuthorizedScope()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root, retainedChangeCount: 1);
        var store = new RecordTestStore(storage);
        var factory = new SearchFactoryProbe();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            Stores = [ProfileRegistration(store).WithServerSearch(new()
                { ReuseStableProjectedIndexes = true, MaximumCachedPartitions = 1, IndexFactory = factory, IndexRepositoryFactory = factory })]
        });
        await using var alice = new TcpRepository<IRemotePerson>(Profiles(host, "alice"));
        await using var bob = new TcpRepository<IRemotePerson>(Profiles(host, "bob"));
        var old = await alice.SaveAsync(new RemotePerson { Name = "alice" });
        await bob.SaveAsync(new RemotePerson { Name = "bob" });
        Assert.IsNotNull(await alice.SearchFirstAsync(p => p.Name == "alice"));
        var created = factory.Created.Count;
        Assert.IsNull(await bob.SearchFirstAsync(p => p.Name == "alice"));
        Assert.IsNotNull(await bob.SearchFirstAsync(p => p.Name == "bob"));
        Assert.IsNull(await alice.SearchFirstAsync(p => p.Name == "bob"));
        Assert.AreEqual(3 * created, factory.Created.Count);
        Assert.AreEqual(3, factory.Repositories, "Alice, Bob, then Alice again after eviction.");
        await alice.DeleteAsync(old);
        await alice.SaveAsync(new RemotePerson { Name = "new1" });
        await alice.SaveAsync(new RemotePerson { Name = "new2" });
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        store.Completed = calls.Enqueue;
        var records = await alice.SearchManyAsync(p => p.Score >= 0).ToListAsync();
        CollectionAssert.AreEquivalent(new[] { "new1", "new2" }, records.Select(r => r.Name).ToArray());
        Assert.IsTrue(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
        calls.Clear();
        Assert.IsNull(await alice.SearchFirstAsync(p => p.Name == "alice"));
        Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ServerSearch_MissedDeleteRequiresHostApprovalAndFreshAuthorization(bool decline)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new SearchBatchStore(storage);
        var access = new FieldAccess { Allowed = 2 };
        var policy = new DeclineRemoteRecovery();
        var registration = SearchRegistration(adapter, new()
        {
            QueryAccessPolicy = access,
            IndexRecoveryPolicy = decline ? policy : null
        });
        await using var host = await TcpStoreHost.StartAsync(HostOptions(adapter) with { Stores = [registration] });
        await using var reader = Client(host, "alice");
        var row = await reader.SaveAsync(new RemotePerson { Name = "old" });
        Assert.IsNotNull(await reader.SearchFirstAsync(x => x.Name == "old"));
        await reader.DeleteAsync(row);
        var pages = adapter.Pages;
        adapter.OmitChanges = true;
        await Rejected(decline ? RemoteErrorCode.StorageFailure : RemoteErrorCode.Unauthorized,
            async () => await reader.SearchFirstAsync(x => x.Name == "old"));
        Assert.AreEqual(decline ? 1 : 0, policy.Attempts);
        Assert.HasCount(decline ? 2 : 3, access.Requests);
        Assert.AreEqual(pages, adapter.Pages);
    }

    [TestMethod]
    public async Task ServerSearch_MissedDeleteOnLaterFrameCannotRestartTheSearch()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new SearchBatchStore(storage);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(adapter) with { Stores = [SearchRegistration(adapter)] });
        var options = Options(host, Token("alice"));
        await using var reader = new TcpRepository<IRemotePerson>(options with
            { Connection = options.Connection with { Limits = new() { MaximumPageItems = 1 } } });
        await reader.SaveManyAsync([new RemotePerson { Name = "old", Score = 1 }, new RemotePerson { Name = "old", Score = 2 }]);
        var prior = await reader.SearchManyAsync(x => x.Name == "old").ToListAsync();
        await reader.DeleteAsync(prior[^1]);
        var pages = adapter.Pages;
        adapter.OmitChanges = true;
        await Rejected(RemoteErrorCode.StorageFailure, async () =>
        {
            await foreach (var item in reader.SearchManyAsync(x => x.Name == "old")) Assert.Fail("Partial result.");
        });
        Assert.AreEqual(pages, adapter.Pages);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ServerSearch_MissedChangeRebuildsOnceInTheSameScope(bool projected, bool delete)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new SearchBatchStore(storage);
        var registration = projected
            ? ProfileRegistration(adapter).WithServerSearch(new() { ReuseStableProjectedIndexes = true })
            : SearchRegistration(adapter);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(adapter) with { Stores = [registration] });
        await using var db = new TcpRepository<IRemotePerson>(projected ? Profiles(host) : Options(host, Token("alice")));
        var row = await db.SaveAsync(new RemotePerson { Name = "old" });
        Assert.IsNotNull(await db.SearchFirstAsync(x => x.Name == "old"));
        if (delete) await db.DeleteAsync(row);
        else
        {
            row.Name = "new";
            await db.SaveAsync(row);
        }
        var pages = adapter.Pages;
        adapter.OmitChanges = true;
        Assert.IsNull(await db.SearchFirstAsync(x => x.Name == "old"));
        Assert.AreEqual(!delete, await db.SearchFirstAsync(x => x.Name == "new") is not null);
        Assert.AreEqual(pages + 1, adapter.Pages);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ServerSearch_ProjectedRejectsStaleOrMissingMatchesAndDiscardsTheIndex(bool missing)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new SearchBatchStore(storage);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(adapter) with
        {
            Stores = [ProfileRegistration(adapter).WithServerSearch(new() { ReuseStableProjectedIndexes = true })]
        });
        await using var db = new TcpRepository<IRemotePerson>(Profiles(host));
        var row = await db.SaveAsync(new RemotePerson { Name = "old" });
        Assert.IsNotNull(await db.SearchFirstAsync(p => p.Name == "old"));
        Assert.IsNotNull(await db.SearchFirstAsync(p => p.Name == "old"));
        var stale = adapter.LastPayload;
        Assert.IsNotNull(stale);
        row.Name = "new";
        await db.SaveAsync(row);
        Assert.IsNotNull(await db.SearchFirstAsync(p => p.Name == "new"));
        Assert.IsNotNull(await db.SearchFirstAsync(p => p.Name == "new"));
        Assert.AreEqual(stale.Length, adapter.LastPayload!.Length);
        if (missing) adapter.Drop = true;
        else adapter.Replay = stale;
        await Rejected(RemoteErrorCode.StorageFailure, async () => await db.SearchFirstAsync(p => p.Name == "new"));
        adapter.Drop = false;
        adapter.Replay = null;
        var pages = adapter.Pages;
        Assert.IsNotNull(await db.SearchFirstAsync(p => p.Name == "new"));
        Assert.IsTrue(adapter.Pages > pages);
    }

    [TestMethod]
    public async Task ServerSearch_ProjectedRetentionRejectsUnstableAndEncryptedStorage()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var registration = new TcpStoreRegistration("people", Manifest(), store);
        var options = new TcpSearchOptions { ReuseStableProjectedIndexes = true };
        var plain = new BinaryObjectSerializer<IRemotePerson>(runtimeTypeAllowlist: new(typeof(RemotePerson)));
        var encrypted = new EncryptingObjectSerializer<IRemotePerson>(plain, new AesGcmEncryptor(new SerializerKey()), 4096);
        var fields = registration.WithRecordAccess(new PersonConfig(), encrypted, ProfileFields, new ProfileRules());
        Assert.IsNotNull(fields.WithServerSearch());
        Assert.ThrowsExactly<ArgumentException>(() => fields.WithServerSearch(options));
        Assert.ThrowsExactly<ArgumentException>(() => registration.WithRecordAccess(new PersonConfig(),
            CreateProtobufSerializer(), ProfileFields, new ProfileRules()).WithServerSearch(options));
        Assert.ThrowsExactly<ArgumentException>(() => registration.WithServerSearch(new PersonConfig(), plain, options));
        var scoped = registration.WithRecordAccess(new TestNoteConfig<IFamilyNote>(),
            new BinaryObjectSerializer<IFamilyNote>(runtimeTypeAllowlist: new(typeof(FamilyNote))),
            new TcpRecordFields<IFamilyNote>("family-v1", () => new FamilyNote()).Editable(p => p.Name),
            new FamilyRecordRules(), new TestKeyDirectory());
        Assert.ThrowsExactly<ArgumentException>(() => scoped.WithServerSearch(options));
    }

    [TestMethod]
    public async Task ServerSearch_ProjectedSharesOneIndexPerApprovedGroupButKeepsProofsPerAccount()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new RecordTestStore(storage);
        var factory = new SearchFactoryProbe();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            DefaultAccessPolicy = new ClaimDataAccessPolicy("groups"),
            Stores = [ProfileRegistration(store).WithServerSearch(new()
                { ReuseStableProjectedIndexes = true, MaximumCachedPartitions = 2, IndexFactory = factory })]
        });
        TcpRepository<IRemotePerson> Open(string user, string group) =>
            new(GroupOptions(host, user, ["north", "south"], group).WithRecordAccess(ProfileFields));
        await using var north = Open("alice", "north");
        await using var south = Open("alice", "south");
        await using var shared = Open("bob", "north");
        var first = await Seed(north, "same", 0);
        var second = await Seed(south, "same", 0);
        first.Name = "north";
        second.Name = "south";
        await north.SaveAsync(first);
        await south.SaveAsync(second);
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        store.Completed = calls.Enqueue;
        Assert.IsNotNull(await north.SearchFirstAsync(p => p.Name == "north"));
        var created = factory.Created.Count;
        Assert.IsNull(await south.SearchFirstAsync(p => p.Name == "north"));
        Assert.IsNotNull(await south.SearchFirstAsync(p => p.Name == "south"));
        Assert.IsNull(await north.SearchFirstAsync(p => p.Name == "south"));
        Assert.IsTrue(created > 0);
        Assert.AreEqual(2 * created, factory.Created.Count);
        calls.Clear();
        Assert.IsNotNull(await shared.SearchFirstAsync(p => p.Name == "north"));
        var aliceHit = await north.SearchFirstAsync(p => p.Name == "north");
        var bobHit = await shared.SearchFirstAsync(p => p.Name == "north");
        Assert.IsNotNull(aliceHit);
        Assert.IsNotNull(bobHit);
        Assert.AreEqual(aliceHit.Envelope!.Revision, bobHit.Envelope!.Revision);
        Assert.AreEqual(2 * created, factory.Created.Count, "A login must not own a separate search index.");
        Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
        await Rejected(RemoteErrorCode.Unauthorized, async () => await shared.SaveAsync(aliceHit));
        await Rejected(RemoteErrorCode.Unauthorized, async () => await shared.DeleteAsync(aliceHit));
        bobHit.Name = "updated";
        await shared.SaveAsync(bobHit);
        Assert.IsNotNull(await north.SearchFirstAsync(p => p.Name == "updated"));
        Assert.IsNull(await south.SearchFirstAsync(p => p.Name == "updated"));
        Assert.IsNull(await north.SearchFirstAsync(p => p.Name == "north"));
        Assert.IsNotNull(await south.SearchFirstAsync(p => p.Name == "south"));
        Assert.AreEqual(2 * created, factory.Created.Count);
    }

    [TestMethod]
    public async Task ServerSearch_SharedProjectionSurvivesChangingLoginsButNeverGrantsAccess()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new RecordTestStore(storage);
        var factory = new SearchFactoryProbe();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            DefaultAccessPolicy = UnrestrictedDataAccessPolicy.Instance,
            Stores = [ProfileRegistration(store).WithServerSearch(new()
                { ReuseStableProjectedIndexes = true, MaximumCachedPartitions = 1, IndexFactory = factory, IndexRepositoryFactory = factory })]
        });
        await using (var writer = new TcpRepository<IRemotePerson>(Profiles(host)))
            await writer.SaveAsync(new RemotePerson { Name = "shared" });
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        store.Completed = calls.Enqueue;
        foreach (var subject in new[] { "alice", "bob", "carol", "alice" })
        {
            var token = Token(subject, additionalClaims: new() { ["jti"] = Guid.NewGuid().ToString("N") });
            await using var reader = new TcpRepository<IRemotePerson>(Options(host, token).WithRecordAccess(ProfileFields));
            Assert.IsNotNull(await reader.SearchFirstAsync(p => p.Name == "shared"));
            Assert.IsNull(await reader.SearchFirstAsync(p => p.Score > 42));
        }
        Assert.AreEqual(1, calls.Count(c => c.Command == EncodedStoreCommand.Enumerate));
        Assert.AreEqual(2, factory.Created.Count, "One index for Name and one for Score across all logins.");
        Assert.AreEqual(1, factory.Repositories, "One shared data partition across changing credentials.");
        calls.Clear();
        foreach (var defect in new[] { "expired", "scope", "audience" })
        {
            var options = Options(host, Token("alice", defect)).WithRecordAccess(ProfileFields);
            await using var denied = new TcpRepository<IRemotePerson>(options);
            await Rejected(RemoteErrorCode.Unauthorized, async () => await denied.SearchFirstAsync(p => p.Name == "shared"));
        }
        Assert.IsTrue(calls.IsEmpty);
    }

    [TestMethod]
    public async Task ServerSearch_ProjectedWarmMissEnforcesSnapshotLimits()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            Stores = [ProfileRegistration(store).WithServerSearch(new() { ReuseStableProjectedIndexes = true })]
        });
        var options = Profiles(host);
        await using var normal = new TcpRepository<IRemotePerson>(options);
        await normal.SaveManyAsync([new RemotePerson { Name = "one" }, new RemotePerson { Name = "two" }]);
        foreach (var reduced in new[] { options with { MaximumSnapshotRecords = 1 }, options with { MaximumSnapshotBytes = 16 } })
        {
            Assert.IsNotNull(await normal.SearchFirstAsync(p => p.Name == "one"));
            await using var small = new TcpRepository<IRemotePerson>(reduced);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await small.SearchFirstAsync(p => p.Name == "none"));
        }
        Assert.IsNotNull(await normal.SearchFirstAsync(p => p.Name == "two"));
    }

    private sealed class SearchMetadataStore(IEncodedEnvelopeStore inner) : IEncodedEnvelopeStore
    {
        public EncodedStoreCapabilities Capabilities => inner.Capabilities;
        internal volatile string? Fault;
        internal int Scans;
        public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken token = default)
        {
            var result = await inner.ExecuteAsync(request, token);
            if (request.Command == EncodedStoreCommand.Enumerate) Interlocked.Increment(ref Scans);
            if (request.Command == EncodedStoreCommand.Changes && Fault == "cursor")
                return result with { Payload = [] };
            if (request.Command == EncodedStoreCommand.Get && request.Key!.EndsWith(RepositoryRevisionStore.ClockKey, StringComparison.Ordinal))
            {
                if (Fault == "missing") return new();
                if (Fault == "lower") return new() { Found = true, Payload = RepositoryRevisionStore.EncodeClock(1) };
            }
            return result;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestMethod]
    [DataRow("cursor")]
    [DataRow("missing")]
    [DataRow("lower")]
    public async Task ServerSearch_ProjectedWarmMissStillRequiresValidHistoryAndClock(string fault)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new SearchMetadataStore(storage);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(adapter) with
        {
            Stores = [ProfileRegistration(adapter).WithServerSearch(new() { ReuseStableProjectedIndexes = true })]
        });
        await using var db = new TcpRepository<IRemotePerson>(Profiles(host));
        await db.SaveAsync(new RemotePerson { Name = "present" });
        Assert.IsNotNull(await db.SearchFirstAsync(p => p.Name == "present"));
        int scans = Volatile.Read(ref adapter.Scans);
        adapter.Fault = fault;
        await Rejected(RemoteErrorCode.StorageFailure, async () => await db.SearchFirstAsync(p => p.Name == "absent"));
        Assert.AreEqual(scans, Volatile.Read(ref adapter.Scans), "A metadata failure must not trigger a fallback scan.");
        adapter.Fault = null;
        Assert.IsNotNull(await db.SearchFirstAsync(p => p.Name == "present"));
        Assert.IsTrue(Volatile.Read(ref adapter.Scans) > scans, "A failed refresh cannot leave the old index available.");
    }
}
