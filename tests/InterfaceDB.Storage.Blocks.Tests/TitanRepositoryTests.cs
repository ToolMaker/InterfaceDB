// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Development.Experiments.BlockStorage.Comparison;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Encryption;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

[TestClass]
public sealed class TitanRepositoryTests
{
    private static StoragePolicy Policy => StoragePolicy.Default with
    {
        MaxReadConcurrency = 8, UsePersistentSearchIndexCatalog = false,
        DurabilityMode = StorageDurabilityMode.Durable, WatchStorageChanges = false,
        RepositoryNotifications = new(), HydrateOnInitialize = false
    };

    [TestMethod]
    [DataRow(0, 8)]
    [DataRow(32, 300)]
    public async Task InvalidReadAndFlushLimitsAreRejected(int flush, int reads)
    {
        using var root = new ScratchDirectory();
        var options = new BlockStoreOptions { MaximumPutsPerFlush = flush, MaximumParallelReads = reads };
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () =>
        {
            await using var store = await new BlockStoreFactory().OpenAsync(root.Path, options);
        });
        Assert.IsFalse(Directory.EnumerateFileSystemEntries(root.Path).Any());
    }

    [TestMethod]
    [DataRow(StorageObjectCacheMode.MetadataOnly)]
    [DataRow(StorageObjectCacheMode.StrongObject)]
    [DataRow(StorageObjectCacheMode.WeakObject)]
    public async Task TypedLocalReadsSeeTheCommittedVersionWhileTheWriterFlushes(
        StorageObjectCacheMode cache)
    {
        using var root = new ScratchDirectory();
        using var files = new SharedFlushTests.ControlledFlush();
        var services = new ServiceCollection();
        var policy = Policy with { ObjectCacheMode = cache };
        var config = new ComparisonConfig(root.Path, ContractRepositoryType.Blocks, policy);
        services.AddKeyedSingleton<IDurableFileSystem>(config.EnvelopeDICacheKey, files);
        services.AddTitanRepository(config, new(), policy, new ComparisonIdentity(),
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
    [DataRow(false)]
    [DataRow(true)]
    public async Task IndependentCommitOptionsSurviveKeyedRegistration(bool tree)
    {
        using var root = new ScratchDirectory();
        var services = new ServiceCollection();
        var block = new BlockStoreOptions();
        var ordered = new OrderedTreeStoreOptions();
        var kind = tree ? ContractRepositoryType.OrderedTree : ContractRepositoryType.Blocks;
        foreach (var key in new[] { "original", "inherited", "explicit", "limited" })
        {
            var policy = key is "inherited" or "explicit" ? Policy with { CommitMethod = CommitMethod.Automatic }
                : key == "limited" ? Policy with { MaxReadConcurrency = 2 } : Policy;
            var config = new ComparisonConfig(Path.Combine(root.Path, key), kind, policy, key);
            if (tree)
                services.AddOrderedTreeRepository(config,
                    key == "explicit" ? ordered with { CommitMethod = CommitMethod.Conservative } : ordered,
                    policy, new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
            else
                services.AddTitanRepository(config,
                    key == "explicit" ? block with { CommitMethod = CommitMethod.Conservative } : block,
                    policy, new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        }

        await using var sp = services.BuildServiceProvider();
        if (tree)
        {
            OrderedTreeStoreOptions Options(string key) => sp.GetRequiredKeyedService<OrderedTreeStoreOptions>(key);
            Assert.AreSame(ordered, Options("original"));
            Assert.AreEqual(CommitMethod.Automatic, Options("inherited").CommitMethod);
            Assert.AreEqual(CommitMethod.Conservative, Options("explicit").CommitMethod);
            Assert.AreEqual(ordered with { MaximumParallelReads = 2 }, Options("limited"));
        }
        else
        {
            BlockStoreOptions Options(string key) => sp.GetRequiredKeyedService<BlockStoreOptions>(key);
            Assert.AreSame(block, Options("original"));
            Assert.AreEqual(CommitMethod.Automatic, Options("inherited").CommitMethod);
            Assert.AreEqual(CommitMethod.Conservative, Options("explicit").CommitMethod);
            Assert.AreEqual(block with { MaximumParallelReads = 2 }, Options("limited"));
        }
    }

    [TestMethod]
    public async Task TitanAndBlockRegistrationsRespectIndependentPolicies()
    {
        using var root = new ScratchDirectory();
        var services = new ServiceCollection();
        var options = new BlockStoreOptions { BlockSize = 8192 };
        foreach (var key in new[] { "blocks", "titan", "small" })
        {
            var policy = key == "small" ? Policy with { MaxReadConcurrency = 1 } : Policy;
            var config = new ComparisonConfig(Path.Combine(root.Path, key), ContractRepositoryType.Blocks, policy, key);
            if (key == "blocks")
                services.AddBlockRepository(config, options, policy, new ComparisonIdentity(),
                    runtimeTypeAllowlist: new(typeof(ComparisonItem)));
            else
                services.AddTitanRepository(config, options, policy, new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        }
        await using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        Assert.AreEqual(options, sp.GetRequiredKeyedService<BlockStoreOptions>("blocks"));
        Assert.AreEqual(options, sp.GetRequiredKeyedService<BlockStoreOptions>("titan"));
        Assert.AreEqual(1, sp.GetRequiredKeyedService<BlockStoreOptions>("small").MaximumParallelReads);
        var a = sp.GetRequiredKeyedService<IRepository<IComparisonItem>>("small");
        var b = sp.GetRequiredKeyedService<IRepository<IComparisonItem>>("titan");
        await a.InitializeAsync();
        await b.InitializeAsync();
        await a.SaveAsync(ComparisonItem.Create(1));
        Assert.IsNull(await b.QueryFirstAsync(_ => true));
    }

    [TestMethod]
    [DataRow(4096)]
    [DataRow(8192)]
    [DataRow(16384)]
    public async Task ReopenPreservesEncryptedRecordsAndConcurrencyChecks(int blockSize)
    {
        using var root = new ScratchDirectory();
        ServiceProvider Open()
        {
            var policy = Policy with { ObjectCacheMode = StorageObjectCacheMode.StrongObject };
            var services = new ServiceCollection();
            var config = new ComparisonConfig(root.Path, ContractRepositoryType.Blocks, policy);
            services.AddTitanRepository(config, new() { BlockSize = blockSize }, policy,
                new ComparisonIdentity(), new AesGcmEncryptor(new Keys()), new(typeof(ComparisonItem)));
            return services.BuildServiceProvider();
        }
        long revision;
        await using (var initial = Open())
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
        await using (var edit = Open())
        {
            var repo = edit.GetRequiredService<IRepository<IComparisonItem>>();
            await repo.InitializeAsync();
            var first = (await repo.SearchFirstAsync(x => x.Score == 5))!;
            Assert.AreEqual(revision, first.Envelope!.RevisionTimestampUtcMicroseconds);
            CollectionAssert.AreEqual(new byte[] { 3, 4 }, first.Envelope.ExtensionMetadata);
            Assert.AreEqual((byte)55, first.Data[^1]);
            first.Score = 20;
            await repo.SaveAsync(first);
            await repo.DeleteAsync((await repo.SearchFirstAsync(x => x.Score == 6))!);
        }
        await using var check = Open();
        var reopened = check.GetRequiredService<IRepository<IComparisonItem>>();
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
    public async Task RecordLimitRejectsEntireExplicitBatch()
    {
        using var root = new ScratchDirectory();
        var options = new BlockStoreOptions { MaximumRecords = 3 };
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
