// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.Binary;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private readonly struct CheckpointScalars(object?[] expected, Type[] types) : ISequenceEncoder, ISequenceDecoder<object?[]>
    {
        public void Encode<TWriter>(ref TWriter writer) where TWriter : ISequenceWriter, allows ref struct
            => TcpCheckpointScalars.Write(ref writer, expected);

        public object?[] Decode<TReader>(ref TReader reader) where TReader : ISequenceReader, allows ref struct
        {
            var result = TcpCheckpointScalars.Read(ref reader, types);
            Assert.IsTrue(reader.End);
            return result;
        }
    }

    [TestMethod]
    public void ServerSearch_LocalCheckpoint_RoundTripsEveryApprovedScalarWithoutObjectMetadata()
    {
        var utc = new DateTime(2026, 12, 23, 19, 30, 1, DateTimeKind.Utc).AddTicks(542);
        object?[] expected =
        [
            null, "", "κόσμος🌍e\u0301", 321, int.MinValue, (short)-2, (ushort)65535, (byte)56, (sbyte)-120, 'ü',
            long.MinValue, uint.MaxValue, ulong.MaxValue, false, true, float.MaxValue, float.NaN, double.NegativeInfinity,
            0.3333333333333333333333333333m, decimal.MaxValue, TimeSpan.MinValue, utc, DateTime.SpecifyKind(utc, DateTimeKind.Local),
            DateTime.SpecifyKind(utc, DateTimeKind.Unspecified), new DateTimeOffset(utc).ToOffset(TimeSpan.FromHours(5.5)), Guid.NewGuid()
        ];
        var types = expected.Select(v => v?.GetType() ?? typeof(string)).ToArray();
        Assert.IsTrue(types.All(SearchScalar.Supported));
        using var buffer = new CheckpointBuffer(8192);
        var schema = new CheckpointScalars(expected, types);
        SerializerRegistration.Sequences.Write(buffer, schema);
        var actual = SerializerRegistration.Sequences.Read<CheckpointScalars, object?[]>(buffer.Written.ToArray(), schema);
        CollectionAssert.AreEqual(expected, actual);
        for (int i = 0; i < expected.Length; i++)
        {
            if (expected[i] is DateTime date) Assert.AreEqual(date.Kind, ((DateTime)actual[i]!).Kind);
            if (expected[i] is DateTimeOffset offset) Assert.IsTrue(offset.EqualsExact((DateTimeOffset)actual[i]!));
        }
        Assert.ThrowsExactly<InvalidDataException>(() => buffer.GetMemory(8192));
    }

    private static TcpSearchIndexPersistence Checkpoints(ITcpSearchIndexStore store, byte[] key,
        ConcurrentQueue<TcpSearchIndexCheckpointEvent> events) => new()
    {
        Store = store, KeyProvider = new IdentitySigningKeys(key), DatasetVersion = "directory-v1",
        SearchIndexStartup = IndexStartupStrategy.ValidateAndRepair,
        WriteBehindInterval = TimeSpan.FromHours(1), OnCheckpoint = events.Enqueue
    };

    private ValueTask<TcpStoreHost> IndexedHost(IEncodedEnvelopeStore store, TcpSearchIndexPersistence local,
        bool projected = false) => TcpStoreHost.StartAsync(HostOptions(store) with
    {
        Stores = [projected ? ProfileRegistration(store).WithServerSearch(new()
            { LocalIndex = local, ReuseStableProjectedIndexes = true }) : SearchRegistration(store, new() { LocalIndex = local })]
    });

    private TcpRepository<IRemotePerson> IndexedClient(TcpStoreHost host, string user, bool projected)
        => projected ? new(Profiles(host, user)) : Client(host, user);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ServerSearch_LocalSegmentCore_RestartReusesOnlyAuthorizedIndexAndIssuesCurrentProofs(bool projected)
    {
        var data = Path.Combine(_root, "people");
        var cache = Path.Combine(_root, "indexes");
        var key = RandomNumberGenerator.GetBytes(32);
        var events = new ConcurrentQueue<TcpSearchIndexCheckpointEvent>();
        const string privateValue = "unique-private-value-945281";
        await using (var backing = await SegmentCoreSearchIndexStore.OpenAsync(cache))
        await using (var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(data))
        await using (var host = await IndexedHost(storage, Checkpoints(backing, key, events), projected))
        {
            await using var alice = IndexedClient(host, "alice", projected);
            await using var bob = IndexedClient(host, "bob", projected);
            await alice.SaveManyAsync([new RemotePerson { Name = privateValue }, new RemotePerson { Name = "other" }]);
            await bob.SaveAsync(new RemotePerson { Name = "bob-only" });
            Assert.IsNotNull(await alice.SearchFirstAsync(row => row.Name == privateValue));
            Assert.IsNull(await bob.SearchFirstAsync(row => row.Name == privateValue));
        }
        Assert.AreEqual(2, events.Count(e => e == TcpSearchIndexCheckpointEvent.Saved));
        foreach (var file in Directory.GetFiles(cache, "*", SearchOption.AllDirectories))
        {
            var bytes = await File.ReadAllBytesAsync(file);
            Assert.AreEqual(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(privateValue)));
        }
        events.Clear();
        await using (var backing = await SegmentCoreSearchIndexStore.OpenAsync(cache))
        await using (var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(data))
        {
            var calls = new ConcurrentQueue<EncodedStoreRequest>();
            var store = new RecordTestStore(storage) { Completed = calls.Enqueue };
            await using var host = await IndexedHost(store, Checkpoints(backing, key, events), projected);
            await using var alice = IndexedClient(host, "alice", projected);
            await using var bob = IndexedClient(host, "bob", projected);
            var row = await alice.SearchFirstAsync(r => r.Name == privateValue);
            Assert.IsNotNull(row);
            Assert.IsNull(await bob.SearchFirstAsync(r => r.Name == privateValue));
            Assert.IsNotNull(await bob.SearchFirstAsync(r => r.Name == "bob-only"));
            Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
            Assert.IsTrue(calls.Any(c => c.Command == EncodedStoreCommand.Changes));
            Assert.AreEqual(2, events.Count(e => e == TcpSearchIndexCheckpointEvent.Restored));
            row.Name = "updated";
            await alice.SaveAsync(row);
        }
        Assert.IsFalse(events.Contains(TcpSearchIndexCheckpointEvent.Saved), "An unchanged search must not rewrite the checkpoint.");
    }

    [TestMethod]
    [DataRow(2048, false)]
    [DataRow(2048, true)]
    [DataRow(1, false)]
    [DataRow(1, true)]
    public async Task ServerSearch_LocalCheckpoint_CatchesUpUpdatesDeletesAndInsertsOrRebuilds(int retention, bool projected)
    {
        var cache = new TestCheckpointStore();
        var events = new ConcurrentQueue<TcpSearchIndexCheckpointEvent>();
        var local = Checkpoints(cache, RandomNumberGenerator.GetBytes(32), events);
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root, retainedChangeCount: retention);
        var store = new RecordTestStore(storage);
        await using (var host = await IndexedHost(store, local, projected))
        {
            await using var db = IndexedClient(host, "alice", projected);
            var saved = await db.SaveManyAsync([new RemotePerson { Name = "before" }, new RemotePerson { Name = "gone" }]);
            Assert.IsNotNull(await db.SearchFirstAsync(row => row.Name == "before"));
            // No subsequent search. Its checkpoint intentionally precedes these commits.
            saved[0].Name = "after";
            await db.SaveAsync(saved[0]);
            Assert.IsTrue(await db.DeleteAsync(saved[1]));
            await db.SaveAsync(new RemotePerson { Name = "added" });
        }
        Assert.IsNotNull(cache.Value);
        events.Clear();
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        store.Completed = calls.Enqueue;
        await using (var host = await IndexedHost(store, local, projected))
        {
            await using var db = IndexedClient(host, "alice", projected);
            var records = await db.SearchManyAsync(row => row.Name.StartsWith("a", StringComparison.Ordinal)).ToListAsync();
            CollectionAssert.AreEquivalent(new[] { "after", "added" }, records.Select(r => r.Name).ToArray());
            Assert.IsNull(await db.SearchFirstAsync(row => row.Name == "before"));
            Assert.IsNull(await db.SearchFirstAsync(row => row.Name == "gone"));
            Assert.AreEqual(retention == 1, calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
            Assert.IsTrue(events.Contains(retention == 1 ? TcpSearchIndexCheckpointEvent.Discarded : TcpSearchIndexCheckpointEvent.Restored));
        }
        Assert.IsTrue(events.Contains(TcpSearchIndexCheckpointEvent.Saved));
    }

    private sealed class RecoverySelector : IIndexStartupPolicy
    {
        internal int Calls;
        internal IndexStartupContext Owner;
        public IndexStartupStrategy Select(in IndexStartupContext context)
        {
            Calls++;
            Owner = context;
            return IndexStartupStrategy.ReplayChanges;
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ServerSearch_LocalCheckpoint_StartupChoiceIsResolvedOncePerHost(bool forceRebuild)
    {
        var cache = new TestCheckpointStore();
        var events = new ConcurrentQueue<TcpSearchIndexCheckpointEvent>();
        var selected = new RecoverySelector();
        var local = Checkpoints(cache, RandomNumberGenerator.GetBytes(32), events);
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using (var host = await IndexedHost(storage, local))
        {
            await using var db = Client(host, "alice");
            var saved = await db.SaveManyAsync([new RemotePerson { Name = "keep" }, new RemotePerson { Name = "gone" }]);
            Assert.IsNotNull(await db.SearchFirstAsync(x => x.Name == "gone"));
            Assert.IsTrue(await db.DeleteAsync(saved[1]));
        }

        Assert.IsNotNull(cache.Value);
        events.Clear();
        var priorReads = cache.Reads;
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        var store = new RecordTestStore(storage) { Completed = calls.Enqueue };
        var options = local with
        {
            StartupPolicy = selected,
            SearchIndexStartup = forceRebuild ? IndexStartupStrategy.Rebuild : null
        };
        await using (var host = await IndexedHost(store, options))
        {
            await using var db = Client(host, "alice");
            Assert.IsNull(await db.SearchFirstAsync(x => x.Name == "gone"));
            Assert.IsNotNull(await db.SearchFirstAsync(x => x.Name == "keep"));
            Assert.AreEqual(forceRebuild, calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
            Assert.AreEqual(!forceRebuild, events.Contains(TcpSearchIndexCheckpointEvent.Restored));
            Assert.AreEqual(forceRebuild ? 0 : 1, cache.Reads - priorReads);
            Assert.AreEqual(forceRebuild ? 0 : 1, selected.Calls);
            if (!forceRebuild)
                Assert.AreEqual(new IndexStartupContext(typeof(IRemotePerson), "people", true), selected.Owner);
        }
        Assert.IsTrue(events.Contains(TcpSearchIndexCheckpointEvent.Saved));
    }

    [TestMethod]
    [DataRow("damaged")]
    [DataRow("wrong-key")]
    [DataRow("wrong-dataset")]
    [DataRow("wrong-scope")]
    [DataRow("unavailable")]
    [DataRow("database-replaced")]
    public async Task ServerSearch_LocalCheckpoint_RejectedCopyNeverDeterminesResults(string reason)
    {
        var cache = new TestCheckpointStore();
        var events = new ConcurrentQueue<TcpSearchIndexCheckpointEvent>();
        var local = Checkpoints(cache, RandomNumberGenerator.GetBytes(32), events);
        var data = Path.Combine(_root, "data");
        await using (var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(data))
        await using (var host = await IndexedHost(storage, local))
        {
            await using var db = Client(host, "alice");
            await db.SaveAsync(new RemotePerson { Name = "private" });
            Assert.IsNotNull(await db.SearchFirstAsync(row => row.Name == "private"));
        }
        Assert.IsNotNull(cache.Value);
        if (reason == "damaged") cache.Value[^1] ^= 1;
        if (reason == "wrong-key") local = local with { KeyProvider = new IdentitySigningKeys(RandomNumberGenerator.GetBytes(32)) };
        if (reason == "wrong-dataset") local = local with { DatasetVersion = "directory-v2" };
        if (reason == "unavailable") cache.Unavailable = true;
        if (reason == "database-replaced") data = Path.Combine(_root, "different");
        events.Clear();
        await using (var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(data))
        {
            var calls = new ConcurrentQueue<EncodedStoreRequest>();
            var store = new RecordTestStore(storage) { Completed = calls.Enqueue };
            await using var host = await IndexedHost(store, local);
            await using var db = Client(host, reason == "wrong-scope" ? "bob" : "alice");
            var hit = await db.SearchFirstAsync(row => row.Name == "private");
            Assert.AreEqual(reason is not ("wrong-scope" or "database-replaced"), hit is not null);
            Assert.IsTrue(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
            Assert.IsFalse(events.Contains(TcpSearchIndexCheckpointEvent.Restored));
        }
        Assert.IsTrue(events.Contains(reason == "unavailable" ? TcpSearchIndexCheckpointEvent.WriteFailed : TcpSearchIndexCheckpointEvent.Saved));
    }

    [TestMethod]
    public async Task ServerSearch_LocalCheckpoint_BackgroundWriteDoesNotHoldTheSessionAndDrainsLatestOnStop()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new TestCheckpointStore { Gate = gate.Task };
        var events = new ConcurrentQueue<TcpSearchIndexCheckpointEvent>();
        var local = Checkpoints(cache, RandomNumberGenerator.GetBytes(32), events) with
        {
            WriteBehindInterval = TimeSpan.FromMilliseconds(10)
        };
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using (var host = await IndexedHost(storage, local))
        {
            try
            {
                await using var db = Client(host, "alice");
                var row = await db.SaveAsync(new RemotePerson { Name = "before" });
                Assert.IsNotNull(await db.SearchFirstAsync(person => person.Name == "before"));
                await cache.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                row.Name = "after";
                await db.SaveAsync(row);
                Assert.IsNotNull(await db.SearchFirstAsync(person => person.Name == "after"));
            }
            finally { gate.TrySetResult(); }
        }
        Assert.AreEqual(2, events.Count(e => e == TcpSearchIndexCheckpointEvent.Saved));
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        var store = new RecordTestStore(storage) { Completed = calls.Enqueue };
        await using var reopened = await IndexedHost(store, local);
        await using var reader = Client(reopened, "alice");
        Assert.IsNotNull(await reader.SearchFirstAsync(r => r.Name == "after"));
        Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
        Assert.IsTrue(events.Contains(TcpSearchIndexCheckpointEvent.Restored));
    }

    [TestMethod]
    public async Task ServerSearch_LocalCheckpoint_RejectsTransientViewsAndDisabledRetention()
    {
        await using var data = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var local = Checkpoints(new TestCheckpointStore(), RandomNumberGenerator.GetBytes(32), new());
        var policy = new SubjectDataAccessPolicy();
        var projected = ProfileRegistration(data).WithServerSearch(new() { LocalIndex = local });
        Assert.ThrowsExactly<ArgumentException>(() => projected.Search!.Create(projected, policy));
        var disabled = SearchRegistration(data, new() { LocalIndex = local, MaximumCachedPartitions = 0 });
        Assert.ThrowsExactly<ArgumentException>(() => disabled.Search!.Create(disabled, policy));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ServerSearch_LocalSegmentCore_ReclaimsSupersededCopiesAndReopens(bool restartBetweenWrites)
    {
        const int size = 1024 * 1024;
        var key = new string('C', 64);
        var latest = new byte[size];
        latest[0] = 42;
        var cadence = restartBetweenWrites ? 64L * size : size;
        await using (var cache = await SegmentCoreSearchIndexStore.OpenAsync(_root, maintenanceIntervalBytes: cadence))
        {
            await cache.WriteAsync(key, new byte[size], default);
            if (!restartBetweenWrites) await cache.WriteAsync(key, latest, default);
        }
        if (restartBetweenWrites)
        {
            await using var next = await SegmentCoreSearchIndexStore.OpenAsync(_root, maintenanceIntervalBytes: cadence);
            await next.WriteAsync(key, latest, default);
        }
        var logBytes = Directory.EnumerateFiles(_root, "*.idbseg", SearchOption.AllDirectories)
            .Sum(path => new FileInfo(path).Length);
        Assert.IsTrue(logBytes is >= size and < 2 * size, $"Expected one live value after compaction, saw {logBytes} log bytes.");
        await using var reopened = await SegmentCoreSearchIndexStore.OpenAsync(_root);
        CollectionAssert.AreEqual(latest, await reopened.ReadAsync(key, default));
    }

    [TestMethod]
    public async Task ServerSearch_LocalSegmentCore_BoundedStoreEvictsOnlyDerivedCheckpoints()
    {
        var first = new string('A', 64);
        var second = new string('B', 64);
        await using (var cache = await SegmentCoreSearchIndexStore.OpenAsync(_root, maximumPartitions: 1))
        {
            await cache.WriteAsync(first, [1, 2], default);
            await cache.WriteAsync(first, [3, 4], default);
            CollectionAssert.AreEqual(new byte[] { 3, 4 }, await cache.ReadAsync(first, default));
            await cache.WriteAsync(second, [5, 6], default);
        }
        await using var reopened = await SegmentCoreSearchIndexStore.OpenAsync(_root, maximumPartitions: 1);
        Assert.IsNull(await reopened.ReadAsync(first, default));
        CollectionAssert.AreEqual(new byte[] { 5, 6 }, await reopened.ReadAsync(second, default));
    }

    [TestMethod]
    [DataRow("cursor")]
    [DataRow("missing")]
    [DataRow("lower")]
    public async Task ServerSearch_LocalCheckpoint_RealStorageErrorsRemainFailuresAndForceFreshRead(string fault)
    {
        var events = new ConcurrentQueue<TcpSearchIndexCheckpointEvent>();
        var local = Checkpoints(new TestCheckpointStore(), RandomNumberGenerator.GetBytes(32), events);
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new SearchMetadataStore(storage);
        await using (var host = await IndexedHost(adapter, local, projected: true))
        {
            await using var db = IndexedClient(host, "alice", true);
            await db.SaveAsync(new RemotePerson { Name = "current" });
            Assert.IsNotNull(await db.SearchFirstAsync(row => row.Name == "current"));
        }
        Assert.IsTrue(events.Contains(TcpSearchIndexCheckpointEvent.Saved));
        var scans = adapter.Scans;
        await using var readerHost = await IndexedHost(adapter, local, projected: true);
        await using var reader = IndexedClient(readerHost, "alice", true);
        adapter.Fault = fault;
        await Rejected(RemoteErrorCode.StorageFailure, async () => await reader.SearchFirstAsync(row => row.Name == "absent"));
        Assert.AreEqual(scans, adapter.Scans, "A broken revision clock or cursor must not be hidden by a rebuild.");
        adapter.Fault = null;
        Assert.IsNotNull(await reader.SearchFirstAsync(row => row.Name == "current"));
        Assert.IsTrue(adapter.Scans > scans, "A failed snapshot must be bypassed on the next attempt.");
    }

    [TestMethod]
    public async Task ServerSearch_LocalCheckpoint_FailedPartitionsDoNotDisableRestoresForOtherAccounts()
    {
        var events = new ConcurrentQueue<TcpSearchIndexCheckpointEvent>();
        await using var backing = await SegmentCoreSearchIndexStore.OpenAsync(Path.Combine(_root, "index"));
        var local = Checkpoints(backing, RandomNumberGenerator.GetBytes(32), events);
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "data"));
        var adapter = new SearchMetadataStore(storage);
        var options = HostOptions(adapter) with
        {
            Stores = [SearchRegistration(adapter, new() { LocalIndex = local, MaximumCachedPartitions = 1 })]
        };
        await using (var host = await TcpStoreHost.StartAsync(options))
        {
            await using var db = Client(host, "unaffected");
            await db.SaveAsync(new RemotePerson { Name = "mine" });
            Assert.IsNotNull(await db.SearchFirstAsync(row => row.Name == "mine"));
        }
        events.Clear();
        await using var reopened = await TcpStoreHost.StartAsync(options);
        adapter.Fault = "cursor";
        foreach (var account in new[] { "failure-one", "failure-two" })
        {
            await using var client = Client(reopened, account);
            await Rejected(RemoteErrorCode.StorageFailure, async () => await client.SearchFirstAsync(row => row.Name == "mine"));
        }
        adapter.Fault = null;
        int scans = adapter.Scans;
        await using var unaffected = Client(reopened, "unaffected");
        Assert.IsNotNull(await unaffected.SearchFirstAsync(row => row.Name == "mine"));
        Assert.AreEqual(scans, adapter.Scans);
        Assert.IsTrue(events.Contains(TcpSearchIndexCheckpointEvent.Restored));
    }

    [TestMethod]
    public async Task ServerSearch_LocalCheckpoint_MissingMatchDiscardsBothCopiesBeforeRetry()
    {
        var local = Checkpoints(new TestCheckpointStore(), RandomNumberGenerator.GetBytes(32), new());
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new SearchBatchStore(storage);
        await using (var host = await IndexedHost(adapter, local, projected: true))
        {
            await using var db = IndexedClient(host, "alice", true);
            await db.SaveAsync(new RemotePerson { Name = "current" });
            Assert.IsNotNull(await db.SearchFirstAsync(r => r.Name == "current"));
        }
        var scans = adapter.Pages;
        await using var readerHost = await IndexedHost(adapter, local, projected: true);
        await using var reader = IndexedClient(readerHost, "alice", true);
        adapter.Drop = true;
        await Rejected(RemoteErrorCode.StorageFailure, async () => await reader.SearchFirstAsync(row => row.Name == "current"));
        Assert.AreEqual(scans, adapter.Pages);
        adapter.Drop = false;
        Assert.IsNotNull(await reader.SearchFirstAsync(row => row.Name == "current"));
        Assert.IsTrue(adapter.Pages > scans);
    }

    [TestMethod]
    public async Task ServerSearch_LocalCheckpoint_RotatesWithoutKeepingOldKeyOrRewritingOnEveryRestart()
    {
        var keys = new TestScopeKeys();
        var events = new ConcurrentQueue<TcpSearchIndexCheckpointEvent>();
        var local = Checkpoints(new TestCheckpointStore(), keys.Keys["initial"], events) with { KeyProvider = keys };
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        for (int run = 0; run < 3; run++)
        {
            if (run == 1) keys.Rotate();
            if (run == 2) keys.Keys.Remove("initial");
            events.Clear();
            await using (var host = await IndexedHost(storage, local))
            {
                await using var db = Client(host, "alice");
                if (run == 0) await db.SaveAsync(new RemotePerson { Name = "key-rotation" });
                Assert.IsNotNull(await db.SearchFirstAsync(row => row.Name == "key-rotation"));
            }
            Assert.AreEqual(run > 0, events.Contains(TcpSearchIndexCheckpointEvent.Restored));
            Assert.AreEqual(run < 2, events.Contains(TcpSearchIndexCheckpointEvent.Saved));
        }
    }

    [TestMethod]
    public async Task ServerSearch_LocalCheckpoint_SnapshotLimitsStillApplyOnWarmMiss()
    {
        var local = Checkpoints(new TestCheckpointStore(), RandomNumberGenerator.GetBytes(32), new());
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using (var host = await IndexedHost(storage, local, projected: true))
        {
            await using var db = IndexedClient(host, "alice", true);
            await db.SaveManyAsync([new RemotePerson { Name = "one" }, new RemotePerson { Name = "two" }]);
            Assert.IsNotNull(await db.SearchFirstAsync(row => row.Name == "one"));
        }
        await using var reopened = await IndexedHost(storage, local, projected: true);
        var options = Profiles(reopened, "alice");
        await using var reader = new TcpRepository<IRemotePerson>(options with { MaximumSnapshotRecords = 1 });
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await reader.SearchFirstAsync(row => row.Name == "absent"));
    }

    [TestMethod]
    public async Task ServerSearch_LocalCheckpoint_OversizeCopyStaysInMemoryAndDoesNotAffectWrites()
    {
        var cache = new TestCheckpointStore();
        var events = new ConcurrentQueue<TcpSearchIndexCheckpointEvent>();
        var local = Checkpoints(cache, RandomNumberGenerator.GetBytes(32), events) with { MaximumCheckpointBytes = 1024 };
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using (var host = await IndexedHost(storage, local))
        {
            await using var db = Client(host, "alice");
            await db.SaveManyAsync(Enumerable.Range(0, 30).Select(n => new RemotePerson { Name = $"person{n}", Score = n }));
            Assert.AreEqual(29, (await db.SearchFirstAsync(row => row.Name == "person29"))!.Score);
        }
        Assert.IsNull(cache.Value);
        Assert.IsTrue(events.Contains(TcpSearchIndexCheckpointEvent.WriteFailed));
    }

    // Deliberately ignores the slot. Returning a different partition's bytes must
    // still be safe even if the operator or a store implementation mixed them up.
    private sealed class TestCheckpointStore : ITcpSearchIndexStore
    {
        internal byte[]? Value { get; private set; }
        internal bool Unavailable { get; set; }
        internal Task? Gate { get; init; }
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal int Reads;
        public ValueTask<byte[]?> ReadAsync(string key, CancellationToken token)
        {
            Interlocked.Increment(ref Reads);
            return Unavailable ? throw new IOException() : ValueTask.FromResult(Value);
        }

        public async ValueTask WriteAsync(string key, byte[] encryptedCheckpoint, CancellationToken token)
        {
            if (Unavailable) throw new IOException();
            Started.TrySetResult();
            if (Gate is not null) await Gate.WaitAsync(token);
            Value = encryptedCheckpoint;
        }
    }
}
