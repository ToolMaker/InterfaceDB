// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Development.Experiments.BlockStorage.Comparison;
using InterfaceDB.Development.Tests.Shared;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Resident;
using InterfaceDB.Engine.Storage.Transactions;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

[TestClass]
public sealed class ResidentRepositoryTests
{
    private sealed class SessionKey : IKeyProvider
    {
        private readonly byte[] _key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        public ReadOnlyMemory<byte> GetCurrentKey() => _key;
    }

    private static ServiceProvider Build(string root, bool tree, bool resident, bool protobuf,
        IEncryptor cipher, StorageObjectCacheMode cache)
    {
        var policy = StoragePolicy.Default with
        {
            UsePersistentSearchIndexCatalog = false, WatchStorageChanges = false, HydrateOnInitialize = false,
            DurabilityMode = StorageDurabilityMode.Durable, ObjectCacheMode = cache, RepositoryNotifications = new(),
            MaximumStoredObjectBytes = 4 * 1024 * 1024
        };
        var services = new ServiceCollection();
        var config = new ComparisonConfig(root, ContractRepositoryType.None, policy);
        if (protobuf)
        {
            var serializer = new ProtobufSchema<IComparisonItem>().Map<ComparisonItem>("item-v1",
                (1, nameof(ComparisonItem.Id)), (2, nameof(ComparisonItem.Name)),
                (3, nameof(ComparisonItem.Score)), (4, nameof(ComparisonItem.Data))).Build();
            services.AddKeyedSingleton<IObjectSerializer<IComparisonItem>>(config.EnvelopeDICacheKey,
                new EncryptingObjectSerializer<IComparisonItem>(serializer, cipher, policy.MaximumStoredObjectBytes));
        }
        var identity = new ComparisonIdentity();
        var types = new StoredRuntimeTypeAllowlist<IComparisonItem>(typeof(ComparisonItem));
        if (tree && resident)
            services.AddResidentOrderedTreeRepository(config, storageIdentityFactory: identity, encryptor: cipher, runtimeTypeAllowlist: types);
        else if (tree)
            services.AddOrderedTreeRepository(config, storageIdentityFactory: identity, encryptor: cipher, runtimeTypeAllowlist: types);
        else if (resident)
            services.AddResidentBlockRepository(config, storageIdentityFactory: identity, encryptor: cipher, runtimeTypeAllowlist: types);
        else
            services.AddBlockRepository(config, storageIdentityFactory: identity, encryptor: cipher, runtimeTypeAllowlist: types);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(false, true, false)]
    [DataRow(false, false, true)]
    [DataRow(false, true, true)]
    [DataRow(true, false, false)]
    [DataRow(true, true, false)]
    [DataRow(true, false, true)]
    [DataRow(true, true, true)]
    public async Task Repository_RawTransactionRequiresExclusiveOwnershipAndRevalidatesOnReopen(
        bool tree, bool resident, bool rawResident)
    {
        using var root = new ScratchDirectory();
        var directory = Path.Combine(root.Path, tree ? "ordered-tree" : "blocks", "1.0.0");
        // Even a resident owner must exclude a direct writer to its durable backing store.
        if (rawResident && tree)
            await Verify(() => ResidentStorage.ForOrderedTree().OpenAsync(directory, new()));
        else if (rawResident)
            await Verify(() => ResidentStorage.ForBlocks().OpenAsync(directory, new()));
        else if (tree)
            await Verify(() => new OrderedTreeStoreFactory().OpenAsync(directory, new()));
        else
            await Verify(() => new BlockStoreFactory().OpenAsync(directory, new()));

        Task Verify<TStore>(Func<ValueTask<TStore>> open)
            where TStore : IAsyncDisposable, IRecordReader, IAtomicBatchSource<IOwnedRecordBatch> =>
            RecordSessionContract.VerifyRawIndexRecoveryAsync<IComparisonItem, TStore>(
                () => Build(root.Path, tree, resident, false, new EncryptionNone(), StorageObjectCacheMode.MetadataOnly),
                open, Enumerable.Range(0, 3).Select(ComparisonItem.Create), score => row => row.Score == score,
                (store, key) => store.GetAsync(key), async (store, change) =>
                {
                    await using (var rollback = await store.BeginBatchAsync())
                        Assert.IsTrue(await rollback.DeleteAsync(change.RetainKey));
                    await using var commit = await store.BeginBatchAsync();
                    Assert.IsTrue(await commit.DeleteAsync(change.DeleteKey));
                    await commit.SaveAsync(change.InsertKey, change.InsertBody);
                    await commit.CommitAsync();
                });
    }

    [TestMethod]
    [DataRow(false, false, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(true, false, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(false, true, StorageObjectCacheMode.StrongObject)]
    [DataRow(true, true, StorageObjectCacheMode.StrongObject)]
    [DataRow(false, false, StorageObjectCacheMode.WeakObject)]
    [DataRow(true, false, StorageObjectCacheMode.WeakObject)]
    public async Task EncryptedStoreCanSwitchBothWaysWithRevisionsIndexesAndNotifications(
        bool tree, bool protobuf, StorageObjectCacheMode cache)
    {
        using var path = new ScratchDirectory();
        var cipher = new AesGcmEncryptor(new SessionKey());
        long first, last;
        await using (var source = Build(path.Path, tree, false, protobuf, cipher, cache))
        {
            var original = source.GetRequiredService<IEnvelopeMetadataRepository<IComparisonItem>>();
            await original.InitializeAsync();
            var saved = await original.SaveWithExtensionMetadataAsync(ComparisonItem.Create(1), null, new byte[] { 6, 7 });
            first = saved.Envelope!.RevisionTimestampUtcMicroseconds;
        }
        await using (var resident = Build(path.Path, tree, true, protobuf, cipher, cache))
        {
            var repository = resident.GetRequiredService<IRepository<IComparisonItem>>();
            await repository.InitializeAsync();
            var index = resident.GetRequiredKeyedService<IIndexManager<IComparisonItem>>("block-comparison");
            Assert.IsTrue(index.ExplainSearch(r => r.Score == 1).UsesIndexes);
            var edit = await repository.SearchFirstAsync(r => r.Score == 1);
            var stale = await repository.SearchFirstAsync(r => r.Score == 1);
            Assert.AreNotSame(stale, edit);
            Assert.AreEqual(first, edit!.Envelope!.RevisionTimestampUtcMicroseconds);
            edit.Score = 101;
            edit.Data[0] = 42;
            Assert.IsNull(await repository.SearchFirstAsync(r => r.Score == 101));
            Assert.AreEqual((byte)1, (await repository.SearchFirstAsync(r => r.Score == 1))!.Data[0]);
            var saved = await repository.SaveAsync(edit);
            last = saved.Envelope!.RevisionTimestampUtcMicroseconds;
            Assert.IsGreaterThan(first, last);
            await Assert.ThrowsAsync<WriteConflictException<IComparisonItem>>(async () => await repository.SaveAsync(stale!));
            Assert.IsNull(await repository.SearchFirstAsync(r => r.Score == 1));

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var notices = resident.GetRequiredService<IRepositoryNotifications<IComparisonItem>>();
            var seen = new List<int>();
            using var subscription = notices.SubscribeCreated(item =>
            {
                seen.Add(item.Score);
                item.Data[0] = 99;
                return ValueTask.CompletedTask;
            }, receiveOwnWrites: true);
            await subscription.Ready.WaitAsync(timeout.Token);
            await repository.SaveManyAsync(Enumerable.Range(2, 5).Select(ComparisonItem.Create), timeout.Token);
            await subscription.WaitForIdleAsync(timeout.Token);
            CollectionAssert.AreEquivalent(Enumerable.Range(2, 5).ToArray(), seen.ToArray());
            Assert.AreEqual((byte)2, (await repository.SearchFirstAsync(r => r.Score == 2))!.Data[0]);
        }
        await using var destination = Build(path.Path, tree, false, protobuf, cipher, cache);
        var reopened = destination.GetRequiredService<IRepository<IComparisonItem>>();
        await reopened.InitializeAsync();
        var result = await reopened.SearchFirstAsync(r => r.Score == 101);
        Assert.AreEqual(last, result!.Envelope!.RevisionTimestampUtcMicroseconds);
        CollectionAssert.AreEqual(new byte[] { 6, 7 }, result.Envelope.ExtensionMetadata);
        Assert.AreEqual((byte)42, result.Data[0]);
        Assert.IsNotNull(await reopened.SearchFirstAsync(r => r.Score == 6));
    }
}
