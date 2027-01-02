// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.Serialization;
using InterfaceDB.Contracts;
using InterfaceDB.Development.Experiments.BlockStorage.Comparison;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

[TestClass]
public sealed partial class BlockRepositoryTests
{
    private static StoragePolicy Policy(StorageObjectCacheMode mode = StorageObjectCacheMode.MetadataOnly) => StoragePolicy.Default with
    {
        UsePersistentSearchIndexCatalog = false, WatchStorageChanges = false, HydrateOnInitialize = false,
        DurabilityMode = StorageDurabilityMode.Durable, ObjectCacheMode = mode,
        RepositoryNotifications = new(), MaximumStoredObjectBytes = 4 * 1024 * 1024
    };

    private static ServiceProvider Build(bool tree, string root, StoragePolicy policy, string format = "messagepack", bool encrypted = false,
        string databaseKey = "block-comparison", IDurableFileSystem? fileSystem = null, BlockStoreOptions? options = null,
        ISegmentWindowReader? reader = null, ChangeTrackingMode? tracking = null)
    {
        var services = new ServiceCollection();
        if (tracking.HasValue) services.AddObjectChangeTracking<IComparisonItem>(tracking.Value, databaseKey);
        var config = new ComparisonConfig(root, ContractRepositoryType.None, policy, databaseKey);
        if ((fileSystem is not null || reader is not null) && tree)
            services.AddKeyedSingleton<IStorageSessionFactory<OrderedTreeStoreOptions, IOrderedTreeStore>>(
                databaseKey, new OrderedTreeStoreFactory(fileSystem, reader));
        else if (fileSystem is not null || reader is not null)
            services.AddKeyedSingleton<IStorageSessionFactory<BlockStoreOptions, IBlockStore>>(databaseKey, new BlockStoreFactory(fileSystem, reader));
        IEncryptor cipher = encrypted ? new AesGcmEncryptor(new FixedKey()) : new EncryptionNone();
        if (format == "protobuf")
        {
            IRevisionObjectSerializer<IComparisonItem> serializer = new ProtobufSchema<IComparisonItem>()
                .Map<ComparisonItem>("item-v1",
                    (1, nameof(ComparisonItem.Id)),
                    (2, nameof(ComparisonItem.Name)),
                    (3, nameof(ComparisonItem.Score)),
                    (4, nameof(ComparisonItem.Data)))
                .Build();
            services.AddKeyedSingleton<IObjectSerializer<IComparisonItem>>(databaseKey, encrypted
                ? new EncryptingObjectSerializer<IComparisonItem>(serializer, cipher, 4 * 1024 * 1024) : serializer);
        }
        if (tree)
            services.AddOrderedTreeRepository(config, options: options is null ? null : new()
            {
                MaximumRecordBytes = options.MaximumRecordBytes, MaximumKeyBytes = options.MaximumKeyBytes,
                MaximumBatchBytes = options.MaximumBatchBytes
            }, storagePolicy: policy, storageIdentityFactory: new ComparisonIdentity(),
                encryptor: cipher, runtimeTypeAllowlist: new(typeof(ComparisonItem), typeof(AlternateItem)));
        else
            services.AddBlockRepository(config, options: options, storagePolicy: policy, storageIdentityFactory: new ComparisonIdentity(),
                encryptor: cipher, runtimeTypeAllowlist: new(typeof(ComparisonItem), typeof(AlternateItem)));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    [TestMethod]
    [DataRow(false, StorageObjectCacheMode.MetadataOnly, false, "messagepack")]
    [DataRow(true, StorageObjectCacheMode.MetadataOnly, false, "messagepack")]
    [DataRow(false, StorageObjectCacheMode.StrongObject, false, "messagepack")]
    [DataRow(true, StorageObjectCacheMode.StrongObject, false, "messagepack")]
    [DataRow(false, StorageObjectCacheMode.WeakObject, false, "messagepack")]
    [DataRow(true, StorageObjectCacheMode.WeakObject, false, "messagepack")]
    [DataRow(false, StorageObjectCacheMode.StrongObject, true, "messagepack")]
    [DataRow(true, StorageObjectCacheMode.StrongObject, true, "messagepack")]
    [DataRow(false, StorageObjectCacheMode.StrongObject, false, "protobuf")]
    [DataRow(true, StorageObjectCacheMode.StrongObject, false, "protobuf")]
    [DataRow(false, StorageObjectCacheMode.WeakObject, true, "protobuf")]
    [DataRow(true, StorageObjectCacheMode.WeakObject, true, "protobuf")]
    public async Task CommittedCopiesRevisionConflictsMetadataAndIndexesWorkAcrossReopen(
        bool tree, StorageObjectCacheMode mode, bool encrypted, string format)
    {
        using var root = new ScratchDirectory();
        long revision;
        var policy = Policy(mode);
        await using (var provider = Build(tree, root.Path, policy, format, encrypted))
        {
            var repository = provider.GetRequiredService<IEnvelopeMetadataRepository<IComparisonItem>>();
            Assert.AreEqual(tree ? ContractRepositoryType.OrderedTree : ContractRepositoryType.Blocks, repository.RepositoryType);
            Assert.IsTrue(((IRepositoryReadProfile)repository).SupportsDetachedReads);
            await repository.InitializeAsync();
            var original = await repository.SaveWithExtensionMetadataAsync(ComparisonItem.Create(6), null, new byte[] { 5, 6 });
            Assert.IsTrue(original.Envelope!.RevisionTimestampUtcMicroseconds > 0);
            var edit = await repository.SearchFirstAsync(r => r.Score == 6);
            var stale = await repository.SearchFirstAsync(r => r.Score == 6);
            Assert.IsNotNull(edit);
            Assert.IsNotNull(stale);
            Assert.AreNotSame(edit, stale);
            edit.Name = "unsaved";
            edit.Score = 100;
            edit.Data[0] = 200;
            var stillCommitted = await repository.SearchFirstAsync(r => r.Score == 6);
            Assert.IsNotNull(stillCommitted);
            Assert.AreEqual("Name-006", stillCommitted.Name);
            Assert.AreEqual((byte)6, stillCommitted.Data[0]);
            Assert.IsNull(await repository.SearchFirstAsync(r => r.Score == 100));
            var committed = await repository.SaveAsync(edit);
            revision = committed.Envelope!.RevisionTimestampUtcMicroseconds;
            Assert.IsTrue(revision > original.Envelope.RevisionTimestampUtcMicroseconds);
            stale.Name = "stale write";
            await Assert.ThrowsAsync<WriteConflictException<IComparisonItem>>(() => repository.SaveAsync(stale).AsTask());
            Assert.IsNull(await repository.SearchFirstAsync(r => r.Score == 6));
            Assert.IsNotNull(await repository.SearchFirstAsync(r => r.Score == 100));
        }
        await using var reopened = Build(tree, root.Path, policy, format, encrypted);
        var reopenedRepository = reopened.GetRequiredService<IRepository<IComparisonItem>>();
        await reopenedRepository.InitializeAsync();
        var index = reopened.GetRequiredKeyedService<IIndexManager<IComparisonItem>>("block-comparison");
        Assert.IsTrue(index.ExplainSearch(r => r.Score >= 50 && r.Score < 150).UsesIndexes);
        Assert.IsTrue(index.ExplainSearch(r => r.Name.StartsWith("Name-00", StringComparison.Ordinal)).UsesIndexes);
        var loaded = await reopenedRepository.SearchFirstAsync(r => r.Score == 100);
        Assert.IsNotNull(loaded);
        Assert.AreEqual("unsaved", loaded.Name);
        Assert.AreEqual(revision, loaded.Envelope!.RevisionTimestampUtcMicroseconds);
        CollectionAssert.AreEqual(new byte[] { 5, 6 }, loaded.Envelope.ExtensionMetadata);
        Assert.AreEqual((byte)200, loaded.Data[0]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SaveInsideQueryDoesNotDeadlockAndBulkWritesUpdateIndexes(bool tree)
    {
        using var root = new ScratchDirectory();
        await using var provider = Build(tree, root.Path, Policy());
        var repository = provider.GetRequiredService<IRepository<IComparisonItem>>();
        await repository.InitializeAsync();
        await repository.SaveManyAsync(Enumerable.Range(0, 20).Select(ComparisonItem.Create));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var count = 0;
        await foreach (var item in repository.QueryManyAsync(_ => true, timeout.Token))
        {
            item.Score += 100;
            await repository.SaveAsync(item, timeout.Token);
            count++;
        }
        Assert.AreEqual(20, count);
        count = 0;
        await foreach (var _ in repository.SearchManyAsync(r => r.Score >= 100, timeout.Token)) count++;
        Assert.AreEqual(20, count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PubSubDeliversCommittedCopiesAndDisposalDeregisters(bool tree)
    {
        using var root = new ScratchDirectory();
        await using var provider = Build(tree, root.Path, Policy());
        var repository = provider.GetRequiredService<IRepository<IComparisonItem>>();
        await repository.InitializeAsync();
        var notices = provider.GetRequiredService<IRepositoryNotifications<IComparisonItem>>();
        var received = new List<IComparisonItem>();
        var subscription = notices.SubscribeCreated(item => { received.Add(item); return ValueTask.CompletedTask; }, receiveOwnWrites: true);
        await subscription.Ready.WaitAsync(TimeSpan.FromSeconds(5));
        await repository.SaveAsync(ComparisonItem.Create(1));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await subscription.WaitForIdleAsync(timeout.Token);
        Assert.AreEqual(1, received.Count);
        received[0].Name = "subscriber edit";
        Assert.AreEqual("Name-001", (await repository.SearchFirstAsync(r => r.Score == 1))!.Name);
        subscription.Dispose();
        await subscription.Completion.WaitAsync(timeout.Token);
        await repository.SaveAsync(ComparisonItem.Create(2));
        Assert.AreEqual(1, received.Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MultipleKeyedRepositoriesHaveIndependentStores(bool tree)
    {
        using var root = new ScratchDirectory();
        var services = new ServiceCollection();
        foreach (var key in new[] { "one", "two" })
        {
            var config = new ComparisonConfig(System.IO.Path.Combine(root.Path, key), ContractRepositoryType.None, Policy(), key);
            if (tree) services.AddOrderedTreeRepository(config, storageIdentityFactory: new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
            else services.AddBlockRepository(config, storageIdentityFactory: new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        }
        await using var provider = services.BuildServiceProvider();
        var one = provider.GetRequiredKeyedService<IRepository<IComparisonItem>>("one");
        var two = provider.GetRequiredKeyedService<IRepository<IComparisonItem>>("two");
        await one.InitializeAsync();
        await two.InitializeAsync();
        await one.SaveAsync(ComparisonItem.Create(1));
        Assert.IsNull(await two.SearchFirstAsync(r => r.Score == 1));
        Assert.IsNotNull(await one.SearchFirstAsync(r => r.Score == 1));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FaultedStoreCannotServeCachedObjectsAfterUncertainCommit(bool tree)
    {
        using var root = new ScratchDirectory();
        var files = new ToggleFlush();
        await using var provider = Build(tree, root.Path, Policy(StorageObjectCacheMode.StrongObject), fileSystem: files);
        var repository = provider.GetRequiredService<IRepository<IComparisonItem>>();
        await repository.InitializeAsync();
        await repository.SaveAsync(ComparisonItem.Create(1));
        Assert.IsNotNull(await repository.SearchFirstAsync(r => r.Score == 1));
        files.Fail = true;
        await Assert.ThrowsAsync<IOException>(() => repository.SaveAsync(ComparisonItem.Create(2)).AsTask());
        await Assert.ThrowsAsync<IOException>(() => repository.SearchFirstAsync(r => r.Score == 1).AsTask());
        var envelopes = provider.GetRequiredService<IEnvelopeRepository<IComparisonItem>>();
        Assert.Throws<IOException>(() => ((ICachedEnvelopeSource<IComparisonItem>)envelopes).EnumerateCachedObjects().ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DifferentImplementationTypesSurviveReopenAndTypedSearch(bool tree)
    {
        using var root = new ScratchDirectory();
        await using (var provider = Build(tree, root.Path, Policy()))
        {
            var repository = provider.GetRequiredService<IRepository<IComparisonItem>>();
            await repository.InitializeAsync();
            await repository.SaveManyAsync([ComparisonItem.Create(1), new AlternateItem
            {
                Id = "alternate", Name = "Second implementation", Score = 2, Data = [7, 8]
            }]);
        }
        await using var reopened = Build(tree, root.Path, Policy());
        var loaded = reopened.GetRequiredService<IRepository<IComparisonItem>>();
        await loaded.InitializeAsync();
        var alternate = await loaded.SearchFirstAsync<AlternateItem>(r => r.Score == 2);
        Assert.IsNotNull(alternate);
        CollectionAssert.AreEqual(new byte[] { 7, 8 }, alternate.Data);
        Assert.IsInstanceOfType<ComparisonItem>(await loaded.SearchFirstAsync(r => r.Score == 1));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ValidLargeSearchResultsAreNotLimitedByTheWriteBatchBudget(bool tree)
    {
        using var root = new ScratchDirectory();
        await using var provider = Build(tree, root.Path, Policy(), options: new()
        {
            MaximumRecordBytes = 2 * 1024 * 1024, MaximumKeyBytes = 64, MaximumBatchBytes = 4 * 1024 * 1024
        });
        var repository = provider.GetRequiredService<IRepository<IComparisonItem>>();
        await repository.InitializeAsync();
        for (var i = 0; i < 10; i++)
        {
            var item = ComparisonItem.Create(i);
            item.Data = new byte[600_000];
            item.Data[0] = (byte)i;
            await repository.SaveAsync(item);
        }
        var count = 0;
        await foreach (var item in repository.SearchManyAsync(r => r.Score >= 0))
        {
            Assert.AreEqual(600_000, item.Data.Length);
            Assert.AreEqual((byte)item.Score, item.Data[0]);
            count++;
        }
        Assert.AreEqual(10, count);
    }

    [TestMethod]
    public void RegistrationRejectsUnsupportedFeaturesAndCannotReplaceConfiguredProvider()
    {
        using var root = new ScratchDirectory();
        Assert.Throws<NotSupportedException>(() => new ServiceCollection().AddBlockRepository(
            new ComparisonConfig(root.Path, ContractRepositoryType.None, StoragePolicy.Default)));
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddBlockRepository(
            new ComparisonConfig(root.Path, ContractRepositoryType.SegmentCore, Policy())));
        Assert.Throws<NotSupportedException>(() => new ServiceCollection().AddOrderedTreeRepository(
            new ComparisonConfig(root.Path, ContractRepositoryType.None, StoragePolicy.Default)));
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddOrderedTreeRepository(
            new ComparisonConfig(root.Path, ContractRepositoryType.Blocks, Policy())));
    }

    [TestMethod]
    [DataRow(false, "messagepack")]
    [DataRow(false, "protobuf")]
    [DataRow(true, "messagepack")]
    [DataRow(true, "protobuf")]
    public async Task OfflinePackingPreservesEncryptedMetadataRevisionsAndKeyedProvider(bool tree, string serializer)
    {
        using var root = new ScratchDirectory();
        var policy = Policy(StorageObjectCacheMode.StrongObject);
        long revision = 0;
        const string name = "block-comparison";
        await using (var provider = Build(tree, root.Path, policy, serializer, encrypted: true))
        {
            var repository = provider.GetRequiredService<IEnvelopeMetadataRepository<IComparisonItem>>();
            await repository.InitializeAsync();
            var item = await repository.SaveWithExtensionMetadataAsync(ComparisonItem.Create(6), null, new byte[] { 8, 9 });
            for (var i = 0; i < 10; i++)
            {
                item.Name = $"revision-{i}";
                item = await repository.SaveAsync(item);
            }
            revision = item.Envelope!.RevisionTimestampUtcMicroseconds;
        }
        await using (var maintenance = Build(tree, root.Path, policy, serializer, encrypted: true))
        {
            var directory = Path.Combine(root.Path, tree ? "ordered-tree" : "blocks", "1.0.0");
            var result = tree
                ? await maintenance.GetRequiredKeyedService<IOfflineCompactor<OrderedTreeStoreOptions>>(name).CompactAsync(directory, new())
                : await maintenance.GetRequiredKeyedService<IOfflineCompactor<BlockStoreOptions>>(name).CompactAsync(directory, new());
            Assert.IsTrue(result.Replaced);
        }
        await using var reopened = Build(tree, root.Path, policy, serializer, encrypted: true);
        var db = reopened.GetRequiredService<IRepository<IComparisonItem>>();
        await db.InitializeAsync();
        var read = await db.SearchFirstAsync(r => r.Name == "revision-9");
        Assert.IsNotNull(read);
        Assert.AreEqual(revision, read.Envelope!.RevisionTimestampUtcMicroseconds);
        CollectionAssert.AreEqual(new byte[] { 8, 9 }, read.Envelope.ExtensionMetadata);
        read.Name = "after";
        var updated = await db.SaveAsync(read);
        Assert.IsTrue(updated.Envelope!.RevisionTimestampUtcMicroseconds > revision);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProtectedStorageKeepsVerifiedCopiesAndChecksFreshReadsAfterCompaction(bool tree)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            Assert.Inconclusive("This test uses the Windows or Linux file witness.");
        using var root = new ScratchDirectory();
        using var witness = new ScratchDirectory();
        var path = Path.Combine(witness.Path, "anchor");
        var policy = Policy(StorageObjectCacheMode.StrongObject) with { RollbackAnchor = FileRecordRollbackAnchor.Create(path) };
        await using (var provider = Build(tree, root.Path, policy, encrypted: true))
        {
            var db = provider.GetRequiredService<IRepository<IComparisonItem>>();
            await db.InitializeAsync();
            var committed = await db.SaveAsync(ComparisonItem.Create(6));
            Assert.AreEqual(6, (await db.QueryFirstByStorageKeyAsync(committed.Id))!.Score);
            Assert.IsFalse(((IRepositoryReadProfile)db).SupportsDetachedReads);
        }

        var directory = Path.Combine(root.Path, tree ? "ordered-tree" : "blocks", "1.0.0");
        // A physical repack may only reuse the exact bytes covered by the witness.
        await using (var provider = Build(tree, root.Path, policy, encrypted: true))
        {
            var db = provider.GetRequiredService<IRepository<IComparisonItem>>();
            await db.InitializeAsync();
            var item = await db.QueryFirstByStorageKeyAsync("item-00000006");
            Assert.IsNotNull(item);
            item.Name = "new version";
            await db.SaveAsync(item);
        }
        var result = tree
            ? await new OrderedTreeStoreFactory().CompactAsync(directory, new())
            : await new BlockStoreFactory().CompactAsync(directory, new());
        Assert.IsTrue(result.Replaced);

        var reopenedPolicy = policy with { RollbackAnchor = FileRecordRollbackAnchor.Open(path) };
        await using var reopened = Build(tree, root.Path, reopenedPolicy, encrypted: true);
        var verified = reopened.GetRequiredService<IRepository<IComparisonItem>>();
        await verified.InitializeAsync();
        var loaded = await verified.QueryFirstByStorageKeyAsync("item-00000006");
        Assert.IsNotNull(loaded);
        Assert.AreEqual("new version", loaded.Name);
        var source = (ICommittedEnvelopeSnapshotSource<IComparisonItem>)reopened
            .GetRequiredService<IEnvelopeRepository<IComparisonItem>>();
        Assert.IsNotNull(await source.CaptureCommittedAsync(loaded.Envelope!, int.MaxValue));

        // A strong cache holds an already verified snapshot. A fresh capture
        // and a new mutation must still consult the independent witness.
        File.Delete(path);
        loaded.Name = "unsaved";
        Assert.AreEqual("new version", (await verified.QueryFirstByStorageKeyAsync(loaded.Id))!.Name);
        await Assert.ThrowsAsync<System.Security.Cryptography.CryptographicException>(
            () => source.CaptureCommittedAsync(loaded.Envelope!, int.MaxValue).AsTask());
        await Assert.ThrowsAsync<System.Security.Cryptography.CryptographicException>(
            () => verified.SaveAsync(loaded).AsTask());
    }

    [TestMethod]
    public async Task SeparateProviderRegistrationsKeepSameKeysIndependentAtSameRoot()
    {
        using var root = new ScratchDirectory();
        var services = new ServiceCollection();
        services.AddBlockRepository(new ComparisonConfig(root.Path, ContractRepositoryType.Blocks, Policy(), "blocks"),
            storageIdentityFactory: new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        services.AddOrderedTreeRepository(new ComparisonConfig(root.Path, ContractRepositoryType.OrderedTree, Policy(), "tree"),
            storageIdentityFactory: new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        await using var provider = services.BuildServiceProvider();
        var blocks = provider.GetRequiredKeyedService<IRepository<IComparisonItem>>("blocks");
        var tree = provider.GetRequiredKeyedService<IRepository<IComparisonItem>>("tree");
        await blocks.InitializeAsync();
        await tree.InitializeAsync();
        await blocks.SaveAsync(ComparisonItem.Create(4));
        var other = ComparisonItem.Create(4);
        other.Name = "in tree";
        await tree.SaveAsync(other);
        Assert.AreEqual("Name-004", (await blocks.QueryFirstByStorageKeyAsync(other.Id))!.Name);
        Assert.AreEqual("in tree", (await tree.QueryFirstByStorageKeyAsync(other.Id))!.Name);
    }

    private sealed class FixedKey : IKeyProvider
    {
        public ReadOnlyMemory<byte> GetCurrentKey() => Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    }

    public sealed class AlternateItem : IComparisonItem
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public int Score { get; set; }
        public byte[] Data { get; set; } = [];
        [IgnoreDataMember]
        public IObjectEnvelope<IComparisonItem>? Envelope { get; private set; }
    }

    private sealed class ToggleFlush : IDurableFileSystem
    {
        public bool Fail;
        public string DirectoryFlushStrategy => DurableFileSystem.Instance.DirectoryFlushStrategy;
        public void FlushFile(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
        {
            if (Fail) throw new IOException("Injected block commit failure.");
            DurableFileSystem.Instance.FlushFile(handle);
        }
        public void FlushDirectory(string directoryPath) => DurableFileSystem.Instance.FlushDirectory(directoryPath);
        public void PublishFile(string temporaryPath, string finalPath) => DurableFileSystem.Instance.PublishFile(temporaryPath, finalPath);
        public void ReplaceFile(string temporaryPath, string finalPath) => DurableFileSystem.Instance.ReplaceFile(temporaryPath, finalPath);
    }
}
