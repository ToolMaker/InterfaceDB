// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Development.Tests.Shared;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;
using InterfaceDB.Engine.Storage.SegmentCore.Sessions;
using InterfaceDB.Engine.Storage.Transactions;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Embedded;
using InterfaceDB.Repositories.Envelopes;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Storage.SegmentCore;

public sealed partial class SegmentCoreProviderTests
{
    [TestMethod]
    public async Task StorageSession_NonOwningViewForwardsAllCapabilitiesAndLimits()
    {
        using var root = new ProviderTemporaryDirectory();
        var config = new ProviderConfig(root.Path);
        await using var provider = BuildProvider(config, ProviderOptions());
        var owner = provider.GetRequiredKeyedService<IEnvelopeRepository<IProviderRecord>>(config.EnvelopeDICacheKey);
        var view = provider.GetRequiredService<IEnvelopeRepository<IProviderRecord>>();
        Assert.AreNotSame(owner, view);
        CollectionAssert.AreEquivalent(
            owner.GetType().GetInterfaces().Where(t => t != typeof(IAsyncDisposable) && t != typeof(IDisposable)).ToArray(),
            view.GetType().GetInterfaces());
        var physical = (IConditionalBatchStorage)owner;
        var visible = (IConditionalBatchStorage)view;
        Assert.AreEqual(physical.MaximumConditionalBatchSize, visible.MaximumConditionalBatchSize);
        Assert.AreEqual(physical.MaximumConditionalBatchBytes, visible.MaximumConditionalBatchBytes);
        Assert.AreSame(((IPersistentSearchIndexCatalogRepository)owner).CatalogProtection,
            ((IPersistentSearchIndexCatalogRepository)view).CatalogProtection);
        await view.InitializeAsync();
        await ((IStorageCommitBarrier)view).FlushCommitsAsync();
    }

    [TestMethod]
    [DataRow(ChangeTrackingMode.Boolean)]
    [DataRow(ChangeTrackingMode.Property)]
    public async Task IsChanged_ReloadsOnePhysicalRecordAndPersistsOnlyPendingChanges(ChangeTrackingMode mode)
    {
        using var root = new ProviderTemporaryDirectory();
        var config = new ProviderConfig(root.Path, StoragePolicy.Default);
        var services = new ServiceCollection();
        services.AddSegmentCoreRepository<IProviderRecord>(config, ProviderOptions(), config.StoragePolicy, new ProviderIdentityFactory());
        services.AddObjectChangeTracking<IProviderRecord>(mode, config.EnvelopeDICacheKey);
        await using var provider = services.BuildServiceProvider();
        var db = provider.GetRequiredService<IRepository<IProviderRecord>>();
        var stored = await db.SaveAsync(new ProviderRecord { Id = "tracked", Name = "A", Score = 2 });
        Assert.IsFalse(stored.IsChanged);
        Assert.IsTrue((await stored.PersistChangesAsync()).WasSkipped);
        stored.Score++;
        var restored = await stored.RejectChangesAsync();
        Assert.AreEqual(mode == ChangeTrackingMode.Property, ReferenceEquals(restored, stored));
        Assert.AreEqual(2, restored.Score);
        restored.Score = 8;
        var result = await restored.PersistChangesAsync();
        Assert.IsTrue(result.WasStored, result.Exception?.ToString());
        Assert.IsFalse(result.Entity.IsChanged);
        var hit = (await db.SearchFirstAsync(x => x.Score == 8))!;
        Assert.AreEqual(stored.Envelope!.RecordId, hit.Envelope!.RecordId);
    }

    [TestMethod]
    public async Task SkipUnchanged_AttributedMessagePackRowsOnlyCommitChangedElements()
    {
        using var root = new ProviderTemporaryDirectory();
        var config = new ProviderConfig(root.Path, StoragePolicy.Default);
        long[] expected;
        string[] keys;
        await using (var provider = BuildProvider(config, ProviderOptions()))
        {
            var db = provider.GetRequiredService<IRepository<IProviderRecord>>();
            var rows = await db.SaveManyAsync(Enumerable.Range(0, 3).Select(i =>
                new ProviderRecord { Id = "object" + i, Name = new string('x', 17001), Score = i }));
            keys = rows.Select(x => x.Envelope!.EnvelopeCacheKey).ToArray();
            var before = rows.Select(x => x.Envelope!.RevisionTimestampUtcMicroseconds).ToArray();
            rows[0].Name = new string(rows[0].Name.ToCharArray());
            rows[1].Score = 100;
            rows[2].Score++;
            rows[2].Score--;
            var result = await db.SaveManyAsync(rows);
            expected = result.Select(x => x.Envelope!.RevisionTimestampUtcMicroseconds).ToArray();
            for (int i = 0; i < 3; i++)
            {
                Assert.AreEqual(i != 1, EnvelopeWriteOutcome.IsNoChange(result[i].Envelope));
                Assert.AreEqual(i != 1, expected[i] == before[i]);
            }
            Assert.IsTrue(expected[1] > before[1]);
            // The first indexed read must see the changed row even without an
            // explicit InitializeAsync before either batch.
            Assert.IsNull(await db.SearchFirstAsync(x => x.Score == 1));
            var hit = await db.SearchFirstAsync(x => x.Score == 100);
            Assert.IsNotNull(hit);
            Assert.AreEqual("object1", hit.Id);
        }
        await using var reader = BuildProvider(config, ProviderOptions());
        var reopened = reader.GetRequiredService<IRepository<IProviderRecord>>();
        for (int i = 0; i < 3; i++)
        {
            var row = (await reopened.QueryFirstByStorageKeyAsync(keys[i]))!;
            Assert.AreEqual(i == 1 ? 100 : i, row.Score);
            var same = await reopened.SaveAsync(row);
            Assert.AreEqual(expected[i], same.Envelope!.RevisionTimestampUtcMicroseconds);
            Assert.IsTrue(EnvelopeWriteOutcome.IsNoChange(same.Envelope));
        }
    }

    [TestMethod]
    public async Task StorageSession_CompareVerifiedPayloadWithoutChangingEitherBuffer()
    {
        using var root = new ProviderTemporaryDirectory();
        await using var session = await SegmentCoreSessionFactory.Instance.OpenAsync(root.Path, new());
        await RecordSessionContract.VerifyComparisonAsync(session);
    }

    [TestMethod]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit)]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog)]
    public async Task StorageSession_SharedTransactionTracksCommitRollbackAndDisposal(SegmentCoreTransactionProtocol protocol)
    {
        using var root = new ProviderTemporaryDirectory();
        var reader = new WindowProbe();
        var options = new SegmentCoreOptions { TransactionProtocol = protocol, ReadOptions = new() { PhysicalReader = reader } };
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await RecordSessionContract.VerifyTransactionAsync<ISegmentCoreTransaction>(
                () => store.BeginTransactionAsync(), (tx, bytes) => tx.SaveAsync("key", bytes), () => store.GetAsync("key"));
        }
        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        var calls = reader.Calls;
        CollectionAssert.AreEqual(new byte[] { 1 }, await reopened.GetAsync("key"));
        Assert.IsGreaterThan(calls, reader.Calls);
    }

    [TestMethod]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit)]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog)]
    public async Task StorageSession_CommittedReadFinishesDuringJournalFlush(SegmentCoreTransactionProtocol protocol)
    {
        using var root = new ProviderTemporaryDirectory();
        var disk = new GatedSingleFlush();
        using var release = disk.Release;
        IStorageSessionFactory<SegmentCoreOptions, IWindowedJournalSession> factory = SegmentCoreSessionFactory.Instance;
        var options = new SegmentCoreOptions
        {
            TransactionProtocol = protocol, DurableFileSystem = disk,
            LogOptions = new() { DurabilityStrategy = ObjectLogDurabilityStrategy.ExplicitFlush }
        };
        await using var session = await factory.OpenAsync(root.Path, options);
        await RecordSessionContract.VerifyJournalDuringFlushAsync(session, () => disk.Armed = true, disk.Entered.Task, release);
    }

    [TestMethod]
    public async Task StorageSession_PagedIndexKeepsOldAddressesThroughRebaseAndWindowReads()
    {
        using var root = new ProviderTemporaryDirectory();
        var options = new SegmentCoreOptions
        {
            PrimaryIndexOptions = new() { Mode = SegmentCorePrimaryIndexMode.Paged }
        };
        const int count = 256;
        var keys = Enumerable.Range(0, count).Select(i => $"item-{i:D3}").ToArray();
        var probe = new WindowProbe();
        IStorageSessionFactory<SegmentCoreOptions, IWindowedJournalSession> factory = new SegmentCoreSessionFactory(probe);
        await using (var store = await factory.OpenAsync(root.Path, options))
        {
            await using var batch = await store.BeginBatchAsync();
            for (int i = 0; i < count; i++) await batch.SaveAsync(keys[i], new byte[] { (byte)i });
            await batch.CommitAsync();
            await store.CheckpointAsync();
        }

        await using var reopened = await factory.OpenAsync(root.Path, options);
        using var before = reopened.OpenReadSnapshot();
        await using (var batch = await reopened.BeginBatchAsync())
        {
            await batch.SaveAsync(keys[0], new byte[] { 42 });
            await batch.DeleteAsync(keys[1]);
            await batch.SaveAsync("added", new byte[] { 13 });
            await batch.CommitAsync();
        }
        await reopened.CheckpointAsync();
        string[] window = [.. keys.Reverse(), "added"];
        var ordered = (IOrderedJournalWindow<SegmentCoreRecord>)before;
        // Keep the page-grouping resolver for large paged requests. Planning
        // a declined or over-budget window must not start object-log I/O.
        var calls = probe.Calls;
        Assert.IsNull(await ordered.TryReadCompleteWindowAsync(keys, int.MaxValue, default));
        Assert.IsNull(await ordered.TryReadCompleteWindowAsync(keys.AsMemory(0, 2), 1, default));
        Assert.AreEqual(calls, probe.Calls);
        var pair = await ordered.TryReadCompleteWindowAsync(new[] { keys[1], keys[0] }, 4096, default);
        Assert.IsNotNull(pair);
        CollectionAssert.AreEqual(new byte[] { 1, 0 }, pair.Select(r => r.Payload[0]).ToArray());
        var previous = (await before.ReadManyAsync(window)).ToDictionary(r => r.Key, r => r.Payload);
        Assert.IsGreaterThan(0, probe.Calls);
        Assert.HasCount(count, previous);
        for (int i = 0; i < count; i++) CollectionAssert.AreEqual(new byte[] { (byte)i }, previous[keys[i]]);
        Assert.IsFalse(previous.ContainsKey("added"));
        using var after = reopened.OpenReadSnapshot();
        var current = (await after.ReadManyAsync(window)).ToDictionary(r => r.Key, r => r.Payload);
        Assert.HasCount(count, current);
        Assert.IsFalse(current.ContainsKey(keys[1]));
        CollectionAssert.AreEqual(new byte[] { 42 }, current[keys[0]]);
        CollectionAssert.AreEqual(new byte[] { 13 }, current["added"]);
    }

    [TestMethod]
    public async Task StorageSession_KeepsAtomicityOwnershipAndWindowContract()
    {
        using var root = new ProviderTemporaryDirectory();
        await RecordSessionContract.VerifyAsync<SegmentCoreRecord>(
            async () => await SegmentCoreSessionFactory.Instance.OpenAsync(root.Path, ProviderOptions().StoreOptions),
            static item => item.Key, static item => item.Payload);
    }

    [TestMethod]
    public async Task StorageSession_PublicTransactionsCannotTakeBufferOwnership()
    {
        using var root = new ProviderTemporaryDirectory();
        await using var store = await SegmentCoreStore.OpenAsync(root.Path, ProviderOptions().StoreOptions);
        await using var transaction = await store.BeginTransactionAsync();
        Assert.IsFalse(transaction is IOwnedRecordBatch);
        Assert.IsFalse(transaction is IImmutableJournalBatch);
        byte[] source = [1, 2, 3];
        await transaction.SaveAsync("entry", source);
        Array.Clear(source);
        await transaction.CommitAsync();
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await store.GetAsync("entry"));
    }

    [TestMethod]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit, 0)]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit, 65536)]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog, 0)]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog, 65536)]
    public async Task StorageSession_JournalOnlySharesVerifiedImmutableBytes(SegmentCoreTransactionProtocol protocol, int syncLimit)
    {
        using var root = new ProviderTemporaryDirectory();
        var telemetry = new JournalReadObserver();
        var options = new SegmentCoreOptions
        {
            TransactionProtocol = protocol, ReadOptions = new() { SynchronousPointReadMaximumBytes = syncLimit },
            Telemetry = telemetry
        };
        IStorageSessionFactory<SegmentCoreOptions, IWindowedJournalSession> factory = SegmentCoreSessionFactory.Instance;
        byte[] history = [1, 2, 3], stale = [1, 2, 4], canceled = [4, 5, 6];
        await using (var session = await factory.OpenAsync(root.Path, options))
        {
            var reader = (IVerifiedJournalReader)session;
            Assert.IsNull(await reader.ReadVerifiedAsync("history", history, default));
            await using (var batch = await session.BeginBatchAsync())
            {
                Assert.IsFalse(batch is IOwnedRecordBatch);
                byte[] data = [7, 8, 9];
                await batch.SaveAsync("data", data);
                Array.Clear(data);
                await ((IImmutableJournalBatch)batch).SaveJournalAsync("history", history, default);
                Assert.IsNull(await session.GetAsync("data"));
                Assert.IsNull(await reader.ReadVerifiedAsync("history", history, default));
                await batch.CommitAsync();
            }

            var reads = telemetry.Reads;
            Assert.AreSame(history, await reader.ReadVerifiedAsync("history", history, default));
            Assert.AreEqual(reads + 1, telemetry.Reads);
            var mismatch = await reader.ReadVerifiedAsync("history", stale, default);
            CollectionAssert.AreEqual(history, mismatch);
            Assert.AreNotSame(stale, mismatch);
            Assert.AreNotSame(history, mismatch);
            Array.Clear(mismatch!);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 4 }, stale);
            var normal = await session.GetAsync("history");
            Assert.AreNotSame(history, normal);
            Array.Clear(normal!);
            Assert.AreSame(history, await reader.ReadVerifiedAsync("history", history, default));
            await using (var batch = await session.BeginBatchAsync())
            {
                using var stop = new CancellationTokenSource();
                stop.Cancel();
                var journal = (IImmutableJournalBatch)batch;
                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    journal.SaveJournalAsync("history", canceled, stop.Token).AsTask());
                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    reader.ReadVerifiedAsync("history", history, stop.Token).AsTask());
                await batch.DeleteAsync("data");
                await journal.SaveJournalAsync("history", canceled, default);
                // Uncommitted disposal must preserve both records.
            }
            CollectionAssert.AreEqual(new byte[] { 4, 5, 6 }, canceled);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, history);
        }
        await using var reopened = await factory.OpenAsync(root.Path, options);
        CollectionAssert.AreEqual(new byte[] { 7, 8, 9 }, await reopened.GetAsync("data"));
        Assert.AreSame(history, await ((IVerifiedJournalReader)reopened).ReadVerifiedAsync("history", history, default));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(65536)]
    public async Task StorageSession_MatchingCandidateCannotBypassKeyOrFrameValidation(int syncLimit)
    {
        using var root = new ProviderTemporaryDirectory();
        var candidate = "journal"u8.ToArray();
        StripedObjectLogRecordAddress address;
        await using (var writer = await StripedObjectLogProbeWriter.OpenAsync(root.Path, new() { StripeCount = 2 }))
            address = await writer.AppendAsync("history", candidate);

        var options = new SegmentCoreReadOptions { SynchronousPointReadMaximumBytes = syncLimit };
        using (var reader = new ObjectLogRecordReader(root.Path, options))
        {
            Assert.AreSame(candidate, await reader.ReadPayloadAsync("history", address, default, candidate));
            await Assert.ThrowsAsync<ObjectLogCorruptionException>(() =>
                reader.ReadPayloadAsync("another", address, default, candidate).AsTask());
        }

        // Damage only the commit marker. The payload still exactly matches the candidate.
        var path = SegmentCoreIndependentFiles.Resolve(root.Path, address.Stripe, address.Address.SegmentId);
        using (var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            var offset = address.Address.Offset + address.Address.FrameLength - 1;
            byte[] value = new byte[1];
            Assert.AreEqual(1, RandomAccess.Read(handle, value, offset));
            value[0] ^= 0x80;
            RandomAccess.Write(handle, value, offset);
        }
        using var check = new ObjectLogRecordReader(root.Path, options);
        await Assert.ThrowsAsync<ObjectLogCorruptionException>(() =>
            check.ReadPayloadAsync("history", address, default, candidate).AsTask());
        await Assert.ThrowsAsync<ObjectLogCorruptionException>(() =>
            check.ReadPointAsync("history", address, default, RecordPayloadRead.Compare(candidate)).AsTask());
        await Assert.ThrowsAsync<ObjectLogCorruptionException>(() =>
            check.ReadPointAsync("history", address, default, RecordPayloadRead.Compare([0])).AsTask());
    }

    private sealed class JournalReadObserver : IDatabaseTelemetry
    {
        public bool IsEnabled => true;
        public int Reads;
        public void AdjustGauge(DatabaseGauge gauge, long delta) { }
        public void TryRecord(in DatabaseObservation observation)
        {
            if (observation.Component == DatabaseComponent.SegmentCore && observation.Operation == DatabaseOperation.Read)
                Interlocked.Increment(ref Reads);
        }
    }

    [TestMethod]
    public async Task StorageSession_ResolvesFactoryByDatabaseAndDisposesOnShutdown()
    {
        using var root = new ProviderTemporaryDirectory();
        var config = new ProviderConfig(root.Path);
        var services = new ServiceCollection();
        var keyed = new TrackingSessionFactory();
        var fallback = new TrackingSessionFactory();
        services.AddSingleton<IStorageSessionFactory<SegmentCoreOptions, ISegmentCoreSession>>(fallback);
        services.AddKeyedSingleton<IStorageSessionFactory<SegmentCoreOptions, ISegmentCoreSession>>(config.EnvelopeDICacheKey, keyed);
        services.AddSegmentCoreRepository<IProviderRecord>(config, ProviderOptions(), config.StoragePolicy, new ProviderIdentityFactory());
        await using (var provider = services.BuildServiceProvider())
        {
            var repository = provider.GetRequiredService<IRepository<IProviderRecord>>();
            await repository.InitializeAsync();
            await repository.InitializeAsync();
            Assert.AreEqual(1, keyed.Opened);
            Assert.AreEqual(0, fallback.Opened);
        }

        // A leaked session would still hold the exclusive writer lease.
        Assert.IsNotNull(keyed.Directory);
        await using var reopened = await SegmentCoreSessionFactory.Instance.OpenAsync(keyed.Directory, ProviderOptions().StoreOptions);
        Assert.AreEqual(0, await reopened.CountAsync());
    }

    [TestMethod]
    public async Task StorageSession_CustomWindowReaderIsKeyedAndShortReadsAreRejected()
    {
        using var root = new ProviderTemporaryDirectory();
        var config = new ProviderConfig(root.Path);
        var services = new ServiceCollection();
        var keyed = new WindowProbe();
        var fallback = new WindowProbe();
        services.AddSingleton<ISegmentWindowReader>(fallback);
        services.AddKeyedSingleton<ISegmentWindowReader>(config.EnvelopeDICacheKey, keyed);
        services.AddSegmentCoreRepository<IProviderRecord>(config, ProviderOptions(), config.StoragePolicy, new ProviderIdentityFactory());
        await using var provider = services.BuildServiceProvider();
        var envelopes = provider.GetRequiredService<IEnvelopeRepository<IProviderRecord>>();
        var batch = (IBatchedEnvelopeRepository<IProviderRecord>)envelopes;
        var saved = await envelopes.WriteManyAsync(CreateRecords(12));
        var keys = saved.Select(item => item.Envelope!.EnvelopeCacheKey).Reverse().ToArray();
        var results = await batch.GetPhysicalManyAsync(keys);
        CollectionAssert.AreEqual(keys, results.Select(item => item.EnvelopeCacheKey).ToArray());
        Assert.IsGreaterThan(0, keyed.Calls);
        Assert.AreEqual(0, fallback.Calls);

        keyed.ShortRead = true;
        await Assert.ThrowsExactlyAsync<ObjectLogCorruptionException>(() => batch.GetPhysicalManyAsync(keys).AsTask());
        var beforeVerification = keyed.Calls;
        var maintenance = provider.GetRequiredService<ISegmentCoreRepositoryMaintenance<IProviderRecord>>();
        Assert.IsTrue((await maintenance.VerifyIntegrityAsync()).IsValid);
        Assert.AreEqual(beforeVerification, keyed.Calls);
        keyed.ShortRead = false;
        Assert.AreEqual(keys.Length, (await batch.GetPhysicalManyAsync(keys)).Count);
    }

    private sealed class TrackingSessionFactory : IStorageSessionFactory<SegmentCoreOptions, ISegmentCoreSession>
    {
        public int Opened { get; private set; }
        public string? Directory { get; private set; }

        public ValueTask<ISegmentCoreSession> OpenAsync(string directory, SegmentCoreOptions options, CancellationToken cancellationToken)
        {
            Directory = directory;
            Opened++;
            return SegmentCoreSessionFactory.Instance.OpenAsync(directory, options, cancellationToken);
        }
    }
}
