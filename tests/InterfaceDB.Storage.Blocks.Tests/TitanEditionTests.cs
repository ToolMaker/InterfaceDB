using InterfaceDB.Development.Experiments.BlockStorage.Comparison;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Encryption;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

[TestClass]
public sealed class TitanEditionTests
{
    private static StoragePolicy Policy => StoragePolicy.Default with
    {
        MaxReadConcurrency = 8, UsePersistentSearchIndexCatalog = false,
        DurabilityMode = StorageDurabilityMode.Durable, WatchStorageChanges = false,
        RepositoryNotifications = new(), HydrateOnInitialize = false
    };

    [TestMethod]
    public void OptInProfileOnlyChangesAdmissions()
    {
        var options = new BlockStoreOptions { BlockSize = 4096, MaximumRecords = 1300, MaximumBatchRecords = 256 };
        var original = options with { };
        Assert.AreSame(options, options.ForEdition(TitanEdition.Full));
        var limited = options.ForEdition(TitanEdition.Community);
        Assert.AreEqual(original, options);
        Assert.AreEqual(options with { Edition = TitanEdition.Community }, limited);
        Assert.AreEqual(options, limited.ForEdition(TitanEdition.Full));
        var smaller = options with { MaximumParallelReads = 1, CacheBytes = 0, MaximumPutsPerFlush = 1 };
        Assert.AreEqual(smaller with { Edition = TitanEdition.Community }, smaller.ForEdition(TitanEdition.Community));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.ForEdition((TitanEdition)123));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            (options with { MaximumPutsPerFlush = 0 }).ForEdition(TitanEdition.Community));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            (options with { MaximumParallelReads = 300 }).ForEdition(TitanEdition.Community));
    }

    [TestMethod]
    [DataRow(TitanEdition.Full, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(TitanEdition.Community, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(TitanEdition.Full, StorageObjectCacheMode.StrongObject)]
    [DataRow(TitanEdition.Community, StorageObjectCacheMode.WeakObject)]
    public async Task TypedLocalReadsSeeTheCommittedVersionWhileTheWriterFlushes(
        TitanEdition edition, StorageObjectCacheMode cache)
    {
        using var root = new ScratchDirectory();
        using var files = new SharedFlushTests.ControlledFlush();
        var services = new ServiceCollection();
        var policy = Policy with { ObjectCacheMode = cache };
        var config = new ComparisonConfig(root.Path, ContractRepositoryType.Blocks, policy);
        services.AddKeyedSingleton<IDurableFileSystem>(config.EnvelopeDICacheKey, files);
        services.AddTitanRepository(config, edition, new(), policy, new ComparisonIdentity(),
            runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        await using var sp = services.BuildServiceProvider();
        var repository = sp.GetRequiredKeyedService<IRepository<IComparisonItem>>(config.EnvelopeDICacheKey);
        await repository.InitializeAsync();
        var record = await repository.SaveAsync(ComparisonItem.Create(7));
        var key = record.Envelope!.EnvelopeCacheKey;
        var revision = record.Envelope.RevisionTimestampUtcMicroseconds;
        record.Score = 77;
        files.Arm();
        var write = Task.Run(async () => await repository.SaveAsync(record));
        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            await files.InFlight.Task.WaitAsync(timeout);
            var read = await Task.Run(async () => await repository.QueryFirstByStorageKeyAsync(key)).WaitAsync(timeout);
            Assert.AreEqual(7, read!.Score);
            Assert.AreEqual(revision, read.Envelope!.RevisionTimestampUtcMicroseconds);
            var search = await Task.Run(async () => await repository.SearchFirstAsync(x => x.Score == 7)).WaitAsync(timeout);
            Assert.AreEqual(7, search!.Score);
            Assert.IsFalse(write.IsCompleted);
        }
        finally { files.Release.Set(); }
        var saved = await write.WaitAsync(timeout);
        Assert.IsGreaterThan(revision, saved.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.IsNull(await repository.SearchFirstAsync(x => x.Score == 7));
        Assert.AreEqual(77, (await repository.QueryFirstByStorageKeyAsync(key))!.Score);
    }

    [TestMethod]
    public async Task TwoEditionsAndExistingRegistrationRespectIndependentPolicies()
    {
        using var root = new ScratchDirectory();
        var services = new ServiceCollection();
        var options = new BlockStoreOptions { BlockSize = 8192 };
        foreach (var key in new[] { "legacy", "full", "community", "small" })
        {
            var policy = key == "small" ? Policy with { MaxReadConcurrency = 1 } : Policy;
            var config = new ComparisonConfig(Path.Combine(root.Path, key), ContractRepositoryType.Blocks, policy, key);
            if (key == "legacy")
                services.AddBlockRepository(config, options, policy, new ComparisonIdentity(),
                    runtimeTypeAllowlist: new(typeof(ComparisonItem)));
            else
                services.AddTitanRepository(config, key == "full" ? TitanEdition.Full : TitanEdition.Community,
                    options, policy, new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        }
        await using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        Assert.AreEqual(options, sp.GetRequiredKeyedService<BlockStoreOptions>("legacy"));
        Assert.AreEqual(options, sp.GetRequiredKeyedService<BlockStoreOptions>("full"));
        Assert.AreEqual(options with { Edition = TitanEdition.Community }, sp.GetRequiredKeyedService<BlockStoreOptions>("community"));
        Assert.AreEqual(1, sp.GetRequiredKeyedService<BlockStoreOptions>("small").MaximumParallelReads);
        var a = sp.GetRequiredKeyedService<IRepository<IComparisonItem>>("community");
        var b = sp.GetRequiredKeyedService<IRepository<IComparisonItem>>("full");
        await a.InitializeAsync();
        await b.InitializeAsync();
        await a.SaveAsync(ComparisonItem.Create(1));
        Assert.IsNull(await b.QueryFirstAsync(_ => true));
    }

    [TestMethod]
    [DataRow(4096)]
    [DataRow(8192)]
    [DataRow(16384)]
    public async Task CommunityAndFullCanOpenEachOthersEncryptedData(int blockSize)
    {
        using var root = new ScratchDirectory();
        ServiceProvider Open(TitanEdition edition)
        {
            var policy = Policy with { ObjectCacheMode = StorageObjectCacheMode.StrongObject };
            var services = new ServiceCollection();
            var config = new ComparisonConfig(root.Path, ContractRepositoryType.Blocks, policy);
            services.AddTitanRepository(config, edition, new() { BlockSize = blockSize }, policy,
                new ComparisonIdentity(), new AesGcmEncryptor(new Keys()), new(typeof(ComparisonItem)));
            return services.BuildServiceProvider();
        }
        long revision;
        await using (var initial = Open(TitanEdition.Community))
        {
            var repo = initial.GetRequiredService<IEnvelopeMetadataRepository<IComparisonItem>>();
            await repo.InitializeAsync();
            var item = ComparisonItem.Create(5);
            item.Data = new byte[20_000];
            item.Data[^1] = 55;
            var saved = await repo.SaveWithExtensionMetadataAsync(item, null, [3, 4]);
            revision = saved.Envelope!.RevisionTimestampUtcMicroseconds;
            await repo.SaveManyAsync([ComparisonItem.Create(6), ComparisonItem.Create(7)]);
        }
        await using (var full = Open(TitanEdition.Full))
        {
            var repo = full.GetRequiredService<IRepository<IComparisonItem>>();
            await repo.InitializeAsync();
            var first = (await repo.SearchFirstAsync(x => x.Score == 5))!;
            Assert.AreEqual(revision, first.Envelope!.RevisionTimestampUtcMicroseconds);
            CollectionAssert.AreEqual(new byte[] { 3, 4 }, first.Envelope.ExtensionMetadata);
            Assert.AreEqual((byte)55, first.Data[^1]);
            first.Score = 20;
            await repo.SaveAsync(first);
            await repo.DeleteAsync((await repo.SearchFirstAsync(x => x.Score == 6))!);
        }
        await using var community = Open(TitanEdition.Community);
        var reopened = community.GetRequiredService<IRepository<IComparisonItem>>();
        await reopened.InitializeAsync();
        Assert.IsNull(await reopened.SearchFirstAsync(x => x.Score == 6));
        Assert.IsNotNull(await reopened.SearchFirstAsync(x => x.Score == 7));
        var current = (await reopened.SearchFirstAsync(x => x.Score == 20))!;
        Assert.IsTrue(current.Envelope!.RevisionTimestampUtcMicroseconds > revision);
        var stale = (await reopened.SearchFirstAsync(x => x.Score == 20))!;
        current.Name = "edited";
        Assert.AreNotEqual(stale.Name, current.Name);
        await reopened.SaveAsync(current);
        stale.Name = "stale";
        await Assert.ThrowsAsync<WriteConflictException<IComparisonItem>>(() => reopened.SaveAsync(stale).AsTask());
    }

    [TestMethod]
    public async Task CommunityNeverSplitsAnExplicitBatch()
    {
        using var root = new ScratchDirectory();
        var options = new BlockStoreOptions { MaximumRecords = 3 }.ForEdition(TitanEdition.Community);
        var factory = new BlockStoreFactory();
        await using (var store = await factory.OpenAsync(root.Path, options))
        {
            await using var batch = await store.BeginBatchAsync();
            await batch.SaveAsync("one", new byte[] { 1 });
            await batch.SaveAsync("two", new byte[] { 2 });
            await batch.CommitAsync();
            Assert.AreEqual(1L, store.Statistics.Commits);
            await using var rejected = await store.BeginBatchAsync();
            await rejected.SaveAsync("three", new byte[] { 3 });
            await rejected.SaveAsync("four", new byte[] { 4 });
            await Assert.ThrowsAsync<BlockStoreAdmissionException>(() => rejected.CommitAsync().AsTask());
            Assert.AreEqual(1L, store.Statistics.Commits);
        }
        await using var reopened = await factory.OpenAsync(root.Path, new BlockStoreOptions());
        Assert.AreEqual(2, await reopened.CountAsync());
        Assert.IsNull(await reopened.GetAsync("three"));
        Assert.IsNull(await reopened.GetAsync("four"));
    }

    private sealed class Keys : IKeyProvider
    {
        public ReadOnlyMemory<byte> GetCurrentKey() => Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    }
}
