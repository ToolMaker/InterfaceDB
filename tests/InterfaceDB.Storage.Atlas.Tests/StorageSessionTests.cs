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
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.Atlas.Sessions;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Transactions;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Embedded;
using InterfaceDB.Repositories.Envelopes;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Storage.Atlas;

public sealed partial class AtlasCoreProviderTests
{
    [TestMethod]
    public async Task StorageSession_NonOwningViewForwardsAllCapabilitiesAndLimits()
    {
        using var root = new ProviderTemporaryDirectory();
        var config = new ProviderConfig(root.Path);
        await using var provider = BuildProvider(config, ProviderOptions());
        var owner = provider.GetRequiredKeyedService<IEnvelopeRepository<IAtlasProviderRecord>>(config.EnvelopeDICacheKey);
        var view = provider.GetRequiredService<IEnvelopeRepository<IAtlasProviderRecord>>();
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
        services.AddAtlasCoreRepository<IAtlasProviderRecord>(config, ProviderOptions(), config.StoragePolicy, new ProviderIdentityFactory());
        services.AddObjectChangeTracking<IAtlasProviderRecord>(mode, config.EnvelopeDICacheKey);
        await using var provider = services.BuildServiceProvider();
        var db = provider.GetRequiredService<IRepository<IAtlasProviderRecord>>();
        var stored = await db.SaveAsync(new AtlasProviderRecord { Id = "tracked", Name = "A", Score = 2 });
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
            var db = provider.GetRequiredService<IRepository<IAtlasProviderRecord>>();
            var rows = await db.SaveManyAsync(Enumerable.Range(0, 3).Select(i =>
                new AtlasProviderRecord { Id = "object" + i, Name = new string('x', 17001), Score = i }));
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
        var reopened = reader.GetRequiredService<IRepository<IAtlasProviderRecord>>();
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
        await using var session = await AtlasCoreSessionFactory.Instance.OpenAsync(root.Path, new());
        await RecordSessionContract.VerifyComparisonAsync(session);
    }

    [TestMethod]
    [DataRow(AtlasCoreTransactionProtocol.ParticipantCommitJournal)]
    [DataRow(AtlasCoreTransactionProtocol.MutationWriteAheadLog)]
    public async Task StorageSession_SharedTransactionTracksCommitRollbackAndDisposal(AtlasCoreTransactionProtocol protocol)
    {
        using var root = new ProviderTemporaryDirectory();
        var reader = new WindowProbe();
        var options = new AtlasCoreOptions { TransactionProtocol = protocol, PhysicalReader = reader };
        await using (var store = await AtlasCoreStore.OpenAsync(root.Path, options))
        {
            await RecordSessionContract.VerifyTransactionAsync<IAtlasCoreTransaction>(
                () => store.BeginTransactionAsync(), (tx, bytes) => tx.SaveAsync("key", bytes), () => store.GetAsync("key"));
        }
        await using var reopened = await AtlasCoreStore.OpenAsync(root.Path, options);
        var calls = reader.Calls;
        CollectionAssert.AreEqual(new byte[] { 1 }, await reopened.GetAsync("key"));
        Assert.IsGreaterThan(calls, reader.Calls);
    }

    [TestMethod]
    public void StorageSession_AtlasHasNoSegmentCoreEngineDependency()
    {
        Assert.IsFalse(typeof(AtlasCoreStore).Assembly.GetReferencedAssemblies()
            .Any(reference => reference.Name == "InterfaceDB.Storage.SegmentCore"));
    }

    [TestMethod]
    public async Task StorageSession_KeepsAtomicityOwnershipAndWindowContract()
    {
        using var root = new ProviderTemporaryDirectory();
        await RecordSessionContract.VerifyAsync<AtlasCoreRecord>(
            async () => await AtlasCoreSessionFactory.Instance.OpenAsync(root.Path, ProviderOptions().StoreOptions),
            static item => item.Key, static item => item.Payload);
    }

    [TestMethod]
    public async Task StorageSession_PublicTransactionsCannotTakeBufferOwnership()
    {
        using var root = new ProviderTemporaryDirectory();
        await using var store = await AtlasCoreStore.OpenAsync(root.Path, ProviderOptions().StoreOptions);
        await using var transaction = await store.BeginTransactionAsync();
        Assert.IsFalse(transaction is IOwnedRecordBatch);
    }

    [TestMethod]
    public async Task StorageSession_ResolvesFactoryByDatabaseAndDisposesOnShutdown()
    {
        using var root = new ProviderTemporaryDirectory();
        var config = new ProviderConfig(root.Path);
        var services = new ServiceCollection();
        var keyed = new TrackingSessionFactory();
        var fallback = new TrackingSessionFactory();
        services.AddSingleton<IStorageSessionFactory<AtlasCoreOptions, IAtlasCoreSession>>(fallback);
        services.AddKeyedSingleton<IStorageSessionFactory<AtlasCoreOptions, IAtlasCoreSession>>(config.EnvelopeDICacheKey, keyed);
        services.AddAtlasCoreRepository<IAtlasProviderRecord>(config, ProviderOptions(), config.StoragePolicy, new ProviderIdentityFactory());
        await using (var provider = services.BuildServiceProvider())
        {
            var repository = provider.GetRequiredService<IRepository<IAtlasProviderRecord>>();
            await repository.InitializeAsync();
            await repository.InitializeAsync();
            Assert.AreEqual(1, keyed.Opened);
            Assert.AreEqual(0, fallback.Opened);
        }

        // A leaked session would still hold the exclusive writer lease.
        Assert.IsNotNull(keyed.Directory);
        await using var reopened = await AtlasCoreSessionFactory.Instance.OpenAsync(keyed.Directory, ProviderOptions().StoreOptions);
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
        services.AddAtlasCoreRepository<IAtlasProviderRecord>(config, ProviderOptions(), config.StoragePolicy, new ProviderIdentityFactory());
        await using var provider = services.BuildServiceProvider();
        var envelopes = provider.GetRequiredService<IEnvelopeRepository<IAtlasProviderRecord>>();
        var batch = (IBatchedEnvelopeRepository<IAtlasProviderRecord>)envelopes;
        var saved = await envelopes.WriteManyAsync(CreateRecords(12));
        var keys = saved.Select(item => item.Envelope!.EnvelopeCacheKey).Reverse().ToArray();
        var results = await batch.GetPhysicalManyAsync(keys);
        CollectionAssert.AreEqual(keys, results.Select(item => item.EnvelopeCacheKey).ToArray());
        Assert.IsGreaterThan(0, keyed.Calls);
        Assert.AreEqual(0, fallback.Calls);

        keyed.ShortRead = true;
        await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => batch.GetPhysicalManyAsync(keys).AsTask());
        var beforeVerification = keyed.Calls;
        var maintenance = provider.GetRequiredService<IAtlasCoreRepositoryMaintenance<IAtlasProviderRecord>>();
        Assert.IsTrue((await maintenance.VerifyIntegrityAsync()).IsValid);
        Assert.AreEqual(beforeVerification, keyed.Calls);
        keyed.ShortRead = false;
        Assert.AreEqual(keys.Length, (await batch.GetPhysicalManyAsync(keys)).Count);
    }

    private sealed class TrackingSessionFactory : IStorageSessionFactory<AtlasCoreOptions, IAtlasCoreSession>
    {
        public int Opened { get; private set; }
        public string? Directory { get; private set; }

        public ValueTask<IAtlasCoreSession> OpenAsync(string directory, AtlasCoreOptions options, CancellationToken cancellationToken)
        {
            Directory = directory;
            Opened++;
            return AtlasCoreSessionFactory.Instance.OpenAsync(directory, options, cancellationToken);
        }
    }
}
