// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Queries;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class FileEnvelopeRepositoryLifecycleTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FileIndex_PublishesOnceAtCommitIncludingDirectWritesAndPartialBatches(bool notifications)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var services = new ServiceCollection();
            services.AddFileRepository(new TestConfig<IIndexedTestRecord>(root, "file", TestStoragePolicy(false) with
            {
                RaiseNotifications = notifications, SkipUnchangedSaves = true
            }));
            await using var provider = services.BuildServiceProvider();
            var repository = provider.GetRequiredService<IRepository<IIndexedTestRecord>>();
            var writer = provider.GetRequiredService<IObjectWriter<IIndexedTestRecord>>();
            var indexes = provider.GetRequiredService<IIndexManager<IIndexedTestRecord>>();
            await repository.InitializeAsync();
            var source = (ILocalMutationSource)indexes;
            var generation = source.MutationGeneration ?? throw new AssertFailedException("No usable index.");
            var saved = await writer.WriteAsync(new IndexedTestRecord { Id = "direct" });
            Assert.AreEqual(++generation, source.MutationGeneration);
            Assert.IsNotNull(await repository.QueryFirstAsync(x => x.Id == "direct"));
            saved.Id = "latest";
            saved = await repository.SaveAsync(saved);
            Assert.AreEqual(++generation, source.MutationGeneration);
            Assert.IsNull(await repository.QueryFirstAsync(x => x.Id == "direct"));
            Assert.IsNotNull(await repository.QueryFirstAsync(x => x.Id == "latest"));
            saved = await repository.SaveAsync(saved);
            Assert.AreEqual(generation, source.MutationGeneration, "Unchanged saves leave the existing index intact.");
            Assert.IsTrue(await repository.DeleteAsync(saved));
            Assert.AreEqual(++generation, source.MutationGeneration);
            Assert.IsNull(await repository.QueryFirstAsync(x => x.Id == "latest"));

            var failed = await Assert.ThrowsExactlyAsync<StorageBulkOperationException>(async () =>
                await repository.SaveManyAsync([new IndexedTestRecord { Id = "a" }, saved, new IndexedTestRecord { Id = "b" }]));
            CollectionAssert.AreEquivalent(new[] { 0, 2 }, failed.SucceededIndexes.ToArray());
            Assert.AreEqual(generation + 2, source.MutationGeneration);
            Assert.IsNotNull(await repository.QueryFirstAsync(x => x.Id == "a"));
            Assert.IsNotNull(await repository.QueryFirstAsync(x => x.Id == "b"));
            Assert.IsNull(await repository.QueryFirstAsync(x => x.Id == "latest"));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task FileIndex_ObservesExternalChangesAndIgnoresTheLocalWriterEcho()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var changes = new BufferedChangeSource<IIndexedTestRecord>();
            var services = new ServiceCollection();
            services.AddKeyedSingleton<IEnvelopeStorageChangeSource<IIndexedTestRecord>>("view", changes);
            services.AddFileRepository(new TestConfig<IIndexedTestRecord>(root, "view", TestStoragePolicy(true) with
            {
                WatchStorageChanges = true, RaiseNotifications = false
            }));
            await using var provider = services.BuildServiceProvider();
            var repository = provider.GetRequiredService<IRepository<IIndexedTestRecord>>();
            await repository.InitializeAsync();
            var saved = await repository.SaveAsync(new IndexedTestRecord { Id = "first" });
            var path = saved.Envelope!.Location!;
            var source = (ILocalMutationSource)provider.GetRequiredService<IIndexManager<IIndexedTestRecord>>();
            var generation = source.MutationGeneration ?? throw new AssertFailedException("No usable index.");
            var pages = (IPageViewSource)source;
            var view = pages.CurrentView();
            await Observe(new(EnvelopeStorageChangeType.Created, null, path));
            Assert.AreEqual(generation, source.MutationGeneration);
            Assert.AreEqual(view, pages.CurrentView());

            var other = new ServiceCollection();
            other.AddFileRepository(new TestConfig<IIndexedTestRecord>(root, "view", TestStoragePolicy(false)));
            await using var peer = other.BuildServiceProvider();
            var remote = peer.GetRequiredService<IRepository<IIndexedTestRecord>>();
            var edited = await remote.QueryFirstAsync(x => x.Id == "first");
            Assert.IsNotNull(edited);
            edited.Id = "changed";
            edited = await remote.SaveAsync(edited);
            await Observe(new(EnvelopeStorageChangeType.Changed, null, path));
            Assert.IsNull(await repository.QueryFirstAsync(x => x.Id == "first"));
            Assert.IsNotNull(await repository.QueryFirstAsync(x => x.Id == "changed"));
            Assert.AreEqual(++generation, source.MutationGeneration);
            Assert.IsTrue(await remote.DeleteAsync(edited));
            await Observe(new(EnvelopeStorageChangeType.Deleted, path, null));
            Assert.IsNull(await repository.QueryFirstAsync(x => x.Id == "changed"));
            Assert.AreEqual(++generation, source.MutationGeneration);

            async Task Observe(EnvelopeStorageChange change)
            {
                await changes.StartBufferingAsync();
                changes.PublishDuringBootstrap(change);
                await changes.CompleteBootstrapAsync([]);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FileIndex_OnlyCustomWritersRelyOnLifecycleCallbacks(bool customWriter)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var services = new ServiceCollection();
            if (customWriter)
                services.AddKeyedSingleton<IObjectWriter<IIndexedTestRecord>>("file", new RejectingWriter<IIndexedTestRecord>());
            services.AddFileRepository(new TestConfig<IIndexedTestRecord>(root, "file", TestStoragePolicy(false)));
            await using var provider = services.BuildServiceProvider();
            var manager = provider.GetRequiredService<IIndexManager<IIndexedTestRecord>>();
            var envelopes = provider.GetRequiredService<IEnvelopeRepository<IIndexedTestRecord>>();
            await manager.InitializeAsync();
            var source = (ILocalMutationSource)manager;
            var generation = source.MutationGeneration ?? throw new AssertFailedException("No usable index.");
            var observed = new FileObjectEnvelope<IIndexedTestRecord>
            {
                EnvelopeCacheKey = "external", VersionTag = "1.0.0", ObjectInstance = new IndexedTestRecord { Id = "callback" }
            };
            await envelopes.ContractStored(observed);
            Assert.AreEqual(generation + (customWriter ? 1 : 0), source.MutationGeneration);
            await envelopes.ContractDeleted(observed);
            Assert.AreEqual(generation + (customWriter ? 2 : 0), source.MutationGeneration);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task DependencyInjection_FileAliasesPreserveApplicationReaderAndWriterLifetimes()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var services = new ServiceCollection();
            services.AddKeyedTransient<IObjectReader<IIndexedTestRecord>>("custom", (_, _) => new CountingReader());
            var writer = new RejectingWriter<IIndexedTestRecord>();
            services.AddKeyedSingleton<IObjectWriter<IIndexedTestRecord>>("custom", writer);
            services.AddFileRepository(new TestConfig<IIndexedTestRecord>(root, "custom", TestStoragePolicy(false)));
            await using var provider = services.BuildServiceProvider(validateScopes: true);
            var first = provider.GetRequiredService<IReaderAndWriter<IIndexedTestRecord>>();
            var second = provider.GetRequiredService<IReaderAndWriter<IIndexedTestRecord>>();
            Assert.IsInstanceOfType<CountingReader>(first.Reader);
            Assert.AreNotSame(first.Reader, second.Reader);
            Assert.AreNotSame(first.Reader, provider.GetRequiredService<IObjectReader<IIndexedTestRecord>>());
            Assert.AreSame(writer, first.Writer);
            Assert.AreSame(writer, second.Writer);
            Assert.AreSame(writer, provider.GetRequiredService<IObjectWriter<IIndexedTestRecord>>());
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task DependencyInjection_FileServicesAreSharedPerStoreButEnvelopesBelongToEachRecord()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var services = new ServiceCollection();
            services.AddFileRepository(new TestConfig<IIndexedTestRecord>(root, "file", TestStoragePolicy(false)));
            services.AddFileRepository(new TestConfig<IIndexedTestRecord>(Path.Combine(root, "second"), "second", TestStoragePolicy(false)));
            await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
            await using var scope = provider.CreateAsyncScope();
            var pair = provider.GetRequiredKeyedService<IReaderAndWriter<IIndexedTestRecord>>("file");
            Assert.AreSame(pair, scope.ServiceProvider.GetRequiredService<IReaderAndWriter<IIndexedTestRecord>>());
            Assert.AreSame(pair.Reader, provider.GetRequiredService<IObjectReader<IIndexedTestRecord>>());
            Assert.AreSame(pair.Writer, provider.GetRequiredService<IObjectWriter<IIndexedTestRecord>>());
            var other = scope.ServiceProvider.GetRequiredKeyedService<IReaderAndWriter<IIndexedTestRecord>>("second");
            Assert.AreNotSame(pair.Reader, other.Reader);
            Assert.AreNotSame(pair.Writer, other.Writer);
            Assert.AreNotSame(provider.GetRequiredService<IObjectEnvelope<IIndexedTestRecord>>(),
                provider.GetRequiredService<IObjectEnvelope<IIndexedTestRecord>>());
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    [DataRow(StorageObjectCacheMode.MetadataOnly)]
    [DataRow(StorageObjectCacheMode.WeakObject)]
    [DataRow(StorageObjectCacheMode.StrongObject)]
    public async Task BatchedPhysicalReads_PreserveOrderAndKeepMaterializedResultsAlive(
        StorageObjectCacheMode cacheMode)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var config = new TestConfig<IIndexedTestRecord>(root, "batch-read", TestStoragePolicy(false) with
            {
                ObjectCacheMode = cacheMode,
                MaxReadConcurrency = 2
            });
            var keys = new List<string>();
            var services = new ServiceCollection();
            services.AddFileRepository(config);
            await using (var provider = services.BuildServiceProvider())
            {
                var repository = provider.GetRequiredService<IRepository<IIndexedTestRecord>>();
                for (var index = 0; index < 4; index++)
                {
                    var saved = await repository.SaveAsync(new IndexedTestRecord { Id = $"item-{index}" });
                    keys.Add(saved.Envelope!.EnvelopeCacheKey);
                }
            }

            var reopenServices = new ServiceCollection();
            reopenServices.AddFileRepository(config);
            await using var reopenedProvider = reopenServices.BuildServiceProvider();
            var envelopes = reopenedProvider.GetRequiredService<IEnvelopeRepository<IIndexedTestRecord>>();
            await envelopes.InitializeAsync();
            Assert.IsInstanceOfType<IBatchedEnvelopeRepository<IIndexedTestRecord>>(envelopes);
            var batched = (IBatchedEnvelopeRepository<IIndexedTestRecord>)envelopes;
            var results = await batched.GetPhysicalManyAsync([keys[2], "missing", keys[0], keys[2], keys[3]]);
            Assert.AreSame(results[0], results[2], "Duplicate keys should reuse one materialization within the batch.");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            CollectionAssert.AreEqual(
                new[] { "item-2", "item-0", "item-2", "item-3" },
                results.Select(envelope =>
                {
                    Assert.IsTrue(StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var instance));
                    return instance!.Id;
                }).ToArray());

            var held = results[0].ObjectInstance!;
            var again = await batched.GetPhysicalManyAsync([keys[2]]);
            if (cacheMode != StorageObjectCacheMode.MetadataOnly)
            {
                Assert.AreNotSame(held, again[0].ObjectInstance);
                Assert.AreEqual(held.Id, again[0].ObjectInstance!.Id);
            }

            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
                batched.GetPhysicalManyAsync(keys, cancellation.Token).AsTask());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task MetadataRepository_FirstInsertAndLocatedUpdatePersistMetadataAcrossReopen()
    {
        var root = CreateTemporaryDirectory();
        var config = new TestConfig<IIndexedTestRecord>(
            root,
            "metadata-first-insert",
            TestStoragePolicy(hydrateOnInitialize: false) with
            {
                DurabilityMode = StorageDurabilityMode.Durable,
                ObjectCacheMode = StorageObjectCacheMode.StrongObject
            });
        var initialMetadata = new byte[] { 1, 2, 3, 4 };
        string persistedLocation;
        string persistedKey;

        try
        {
            var services = new ServiceCollection();
            var failingEncryptor = new SwitchableEncryptor();
            services.AddSingleton<IEncryptor>(failingEncryptor);
            services.AddFileRepository(config);
            await using (var provider = services.BuildServiceProvider())
            {
                var metadataRepository = provider
                    .GetRequiredService<IEnvelopeMetadataRepository<IIndexedTestRecord>>();
                Assert.AreEqual(StorageDurabilityMode.Durable, metadataRepository.CommitDurability);
                Assert.AreSame(
                    metadataRepository,
                    provider.GetRequiredService<IRepository<IIndexedTestRecord>>());
                var envelopeRepository = provider
                    .GetRequiredService<IEnvelopeRepository<IIndexedTestRecord>>();
                var addedNotifications = 0;
                var storedNotifications = 0;
                using var addedSubscription = envelopeRepository.SubscribeToAdded(_ =>
                {
                    addedNotifications++;
                    return ValueTask.CompletedTask;
                });
                using var storedSubscription = envelopeRepository.SubscribeToStored(_ =>
                {
                    storedNotifications++;
                    return ValueTask.CompletedTask;
                });

                var saved = await metadataRepository.SaveWithExtensionMetadataAsync(
                    new IndexedTestRecord { Id = "metadata-record" },
                    existingEnvelopeCacheKey: null,
                    initialMetadata);
                initialMetadata[0] = 99;
                CollectionAssert.AreEqual(
                    new byte[] { 1, 2, 3, 4 },
                    saved.Envelope?.ExtensionMetadata);
                Assert.AreEqual(1, addedNotifications);
                Assert.AreEqual(1, storedNotifications);
                persistedLocation = saved.Envelope?.Location
                    ?? throw new AssertFailedException("The saved envelope requires a provider locator.");
                persistedKey = saved.Envelope.EnvelopeCacheKey;

                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                    metadataRepository.SaveWithExtensionMetadataAsync(
                        saved,
                        persistedKey,
                        new byte[] { 9 }, new EnvelopeWriteCondition(saved.Envelope!.RevisionTimestampUtcMicroseconds)).AsTask());
                var invalidKeyCandidate = new IndexedTestRecord { Id = "invalid-key" };
                await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
                    metadataRepository.SaveWithExtensionMetadataAsync(
                        invalidKeyCandidate,
                        "   ",
                        new byte[] { 9 }, new EnvelopeWriteCondition(saved.Envelope!.RevisionTimestampUtcMicroseconds)).AsTask());
                Assert.IsNull(invalidKeyCandidate.Envelope);

                var traversalCandidate = new IndexedTestRecord { Id = "traversal-key" };
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                    metadataRepository.SaveWithExtensionMetadataAsync(
                        traversalCandidate,
                        $"..{Path.DirectorySeparatorChar}..{Path.DirectorySeparatorChar}outside",
                        new byte[] { 9 }, new EnvelopeWriteCondition(saved.Envelope!.RevisionTimestampUtcMicroseconds)).AsTask());
                Assert.IsNull(traversalCandidate.Envelope);

                var unknownKeyCandidate = new IndexedTestRecord { Id = "unknown-key" };
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                    metadataRepository.SaveWithExtensionMetadataAsync(
                        unknownKeyCandidate,
                        "not-an-existing-physical-key",
                        new byte[] { 9 }, new EnvelopeWriteCondition(saved.Envelope!.RevisionTimestampUtcMicroseconds)).AsTask());
                Assert.IsNull(unknownKeyCandidate.Envelope);

                var oversizedMetadataCandidate = new IndexedTestRecord { Id = "oversized-metadata" };
                await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
                    metadataRepository.SaveWithExtensionMetadataAsync(
                        oversizedMetadataCandidate,
                        existingEnvelopeCacheKey: null,
                        new byte[EnvelopeExtensionMetadataLimits.MaximumByteLength + 1]).AsTask());
                Assert.IsNull(
                    oversizedMetadataCandidate.Envelope,
                    "Metadata-size validation must happen before the candidate is staged.");

                var failedCandidate = new IndexedTestRecord { Id = "metadata-record-failed" };
                failingEncryptor.FailEncryption = true;
                await Assert.ThrowsExactlyAsync<IOException>(() =>
                    metadataRepository.SaveWithExtensionMetadataAsync(
                        failedCandidate,
                        persistedKey,
                        new byte[] { 9, 9, 9 }, new EnvelopeWriteCondition(saved.Envelope!.RevisionTimestampUtcMicroseconds)).AsTask());
                Assert.IsTrue(
                    failingEncryptor.FailedEncryptionObserved,
                    "The failure must occur while the staged candidate is being serialized for storage.");
                Assert.IsNotNull(
                    failedCandidate.Envelope,
                    "A candidate is consumed once staging begins, even when the provider write fails.");
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                    metadataRepository.SaveWithExtensionMetadataAsync(
                        failedCandidate,
                        persistedKey,
                        new byte[] { 9, 9, 9 }, new EnvelopeWriteCondition(saved.Envelope!.RevisionTimestampUtcMicroseconds)).AsTask());

                CollectionAssert.AreEqual(
                    new byte[] { 1, 2, 3, 4 },
                    saved.Envelope.ExtensionMetadata,
                    "A failed detached update must not mutate the prior canonical envelope.");
                var unchanged = await metadataRepository.QueryFirstAsync(
                    record => record.Id == "metadata-record");
                Assert.IsNotNull(unchanged);
                CollectionAssert.AreEqual(
                    new byte[] { 1, 2, 3, 4 },
                    unchanged.Envelope?.ExtensionMetadata);

                failingEncryptor.FailEncryption = false;
                var updateCandidate = new IndexedTestRecord { Id = "metadata-record-updated" };
                var updated = await metadataRepository.SaveWithExtensionMetadataAsync(
                    updateCandidate,
                    persistedKey,
                    new byte[] { 5, 6, 7 }, new EnvelopeWriteCondition(saved.Envelope!.RevisionTimestampUtcMicroseconds));
                Assert.AreEqual(persistedKey, updated.Envelope?.EnvelopeCacheKey);
                Assert.AreEqual(persistedLocation, updated.Envelope?.Location);
                Assert.AreEqual(1, addedNotifications);
                Assert.AreEqual(2, storedNotifications);
                Assert.HasCount(
                    1,
                    Directory.EnumerateFiles(root, "*.mpk", SearchOption.AllDirectories).ToArray(),
                    "A located envelope must use the existing-object path rather than allocate another object.");
            }

            var reopenServices = new ServiceCollection();
            reopenServices.AddFileRepository(config);
            await using var reopenedProvider = reopenServices.BuildServiceProvider();
            var reopened = reopenedProvider.GetRequiredService<IRepository<IIndexedTestRecord>>();
            await reopened.InitializeAsync();
            var loaded = await reopened.QueryFirstAsync(record => record.Id == "metadata-record-updated");

            Assert.IsNotNull(loaded);
            CollectionAssert.AreEqual(new byte[] { 5, 6, 7 }, loaded.Envelope?.ExtensionMetadata);
            Assert.AreEqual(persistedLocation, loaded.Envelope?.Location);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task OrdinarySave_AfterMetadataAwareSave_PreservesExtensionMetadata()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var config = new TestConfig<IIndexedTestRecord>(
                root,
                "metadata-ordinary-save",
                TestStoragePolicy(hydrateOnInitialize: false));
            var services = new ServiceCollection();
            services.AddFileRepository(config);

            await using (var provider = services.BuildServiceProvider())
            {
                var metadataRepository = provider
                    .GetRequiredService<IEnvelopeMetadataRepository<IIndexedTestRecord>>();
                var saved = await metadataRepository.SaveWithExtensionMetadataAsync(
                    new IndexedTestRecord { Id = "before" },
                    existingEnvelopeCacheKey: null,
                    new byte[] { 4, 3, 2, 1 });

                saved.Id = "after";
                var ordinarilySaved = await metadataRepository.SaveAsync(saved);

                CollectionAssert.AreEqual(
                    new byte[] { 4, 3, 2, 1 },
                    ordinarilySaved.Envelope?.ExtensionMetadata);
            }

            var reopenServices = new ServiceCollection();
            reopenServices.AddFileRepository(config);
            await using var reopenedProvider = reopenServices.BuildServiceProvider();
            var reopened = reopenedProvider.GetRequiredService<IRepository<IIndexedTestRecord>>();
            await reopened.InitializeAsync();
            var loaded = await reopened.QueryFirstAsync(record => record.Id == "after");

            Assert.IsNotNull(loaded);
            CollectionAssert.AreEqual(new byte[] { 4, 3, 2, 1 }, loaded.Envelope?.ExtensionMetadata);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(StorageDurabilityMode.Performance)]
    [DataRow(StorageDurabilityMode.Durable)]
    public void MetadataRepository_ReportsConfiguredFileCommitDurability(
        StorageDurabilityMode durabilityMode)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var config = new TestConfig<IIndexedTestRecord>(
                root,
                $"metadata-durability-{durabilityMode}",
                TestStoragePolicy(hydrateOnInitialize: false) with
                {
                    DurabilityMode = durabilityMode
                });
            var services = new ServiceCollection();
            services.AddFileRepository(config);
            using var provider = services.BuildServiceProvider();

            var repository = provider
                .GetRequiredService<IEnvelopeMetadataRepository<IIndexedTestRecord>>();

            Assert.AreEqual(durabilityMode, repository.CommitDurability);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task InitializeAsync_ConcurrentWaitersShareActivationAndDisposalWaitsForWatcherStart()
    {
        var root = CreateTemporaryDirectory();
        var source = new BlockingChangeSource<ITestRecord>();
        var repository = CreateRepository(root, source, hydrateOnInitialize: false);
        try
        {
            var first = repository.InitializeAsync().AsTask();
            await source.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var concurrent = Enumerable.Range(0, 8)
                .Select(_ => repository.InitializeAsync().AsTask())
                .ToArray();
            using var canceledWait = new CancellationTokenSource();
            canceledWait.Cancel();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                () => repository.InitializeAsync(canceledWait.Token).AsTask());

            var firstDisposal = repository.DisposeAsync().AsTask();
            var concurrentDisposal = repository.DisposeAsync().AsTask();
            Assert.AreSame(firstDisposal, concurrentDisposal);
            Assert.IsFalse(firstDisposal.IsCompleted);
            Assert.AreEqual(1, source.StartCount);

            source.ReleaseStart.TrySetResult();
            await first;
            await Task.WhenAll(concurrent);
            await firstDisposal;

            Assert.AreEqual(1, source.StartCount);
            Assert.AreEqual(1, source.EffectiveDisposeCount);
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
                () => repository.InitializeAsync().AsTask());
        }
        finally
        {
            source.ReleaseStart.TrySetResult();
            await repository.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task InitializeAsync_BuffersStorageChangesUntilLoadedCacheIsInstalled()
    {
        var root = CreateTemporaryDirectory();
        var payload = Path.Combine(root, "1.0.0", "stale.mpk");
        Directory.CreateDirectory(Path.GetDirectoryName(payload)!);
        await File.WriteAllBytesAsync(payload, [0x01]);

        var policy = TestStoragePolicy(hydrateOnInitialize: false);
        var config = new TestConfig<ITestRecord>(root, "bootstrap-handoff", policy);
        var cache = new EnvelopeConcurrentDictionary<string, IObjectEnvelope<ITestRecord>>();
        var source = new BufferedChangeSource<ITestRecord>();
        var coordinator = new CoalescingFileWriteCoordinator<ITestRecord>(
            new SidecarFileWriteLock<ITestRecord>(policy),
            config,
            policy);
        var factoryCalls = 0;
        var repository = new FileEnvelopeRepository<ITestRecord>(
            config,
            new ObjectReaderAndWriter<ITestRecord>(
                new RejectingReader<ITestRecord>(),
                new RejectingWriter<ITestRecord>()),
            cache,
            coordinator,
            policy,
            () =>
            {
                if (Interlocked.Increment(ref factoryCalls) == 1)
                {
                    // Model an external delete arriving while the disk walk is installing the
                    // corresponding skeleton. It must be replayed after that install.
                    source.PublishDuringBootstrap(new EnvelopeStorageChange(
                        EnvelopeStorageChangeType.Deleted,
                        payload,
                        null));
                }

                return new FileObjectEnvelope<ITestRecord>
                {
                    EnvelopeCacheKey = string.Empty,
                    VersionTag = "1.0.0"
                };
            },
            storageChangeSource: source,
            storageChangeHandler: new RemovingChangeHandler<ITestRecord>(cache));

        try
        {
            await repository.InitializeAsync();

            Assert.AreEqual(1, source.BufferedStartCount);
            Assert.AreEqual(1, source.CompleteCount);
            Assert.IsFalse(repository.Exists("stale"));
        }
        finally
        {
            await repository.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task IndexedInitialization_UsesOneMaterializationPassAndRepeatedCallIsReadyFastPath()
    {
        const int recordCount = 128;
        var root = CreateTemporaryDirectory();
        var versionRoot = Path.Combine(root, "1.0.0");
        Directory.CreateDirectory(versionRoot);
        for (var index = 0; index < recordCount; index++)
        {
            await File.WriteAllBytesAsync(Path.Combine(versionRoot, $"record-{index:D4}.mpk"), [0x01]);
        }

        var reader = new CountingReader();
        var repository = CreateRepository(
            root,
            storageChangeSource: null,
            hydrateOnInitialize: true,
            reader);
        await using var manager = new SearchIndexManager<IIndexedTestRecord>(
            repository,
            TestStoragePolicy(hydrateOnInitialize: true));
        try
        {
            await manager.InitializeAsync();
            Assert.AreEqual(
                recordCount,
                reader.ReadCount,
                "Index initialization must materialize each file once, not once for hydration and again for indexing.");

            var repeated = manager.InitializeAsync();
            Assert.IsTrue(repeated.IsCompletedSuccessfully);
            await repeated;
            Assert.AreEqual(recordCount, reader.ReadCount);
        }
        finally
        {
            await repository.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task DependencyInjection_UsesOneDisposableOwnerAndNonOwningUnkeyedFacade()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var config = new TestConfig<ITestRecord>(root, "file-owner", TestStoragePolicy(false));
            var services = new ServiceCollection();
            services.AddFileRepository(config);
            await using var provider = services.BuildServiceProvider();

            var owner = provider.GetRequiredKeyedService<IEnvelopeRepository<ITestRecord>>("file-owner");
            var compatibilityView = provider.GetRequiredService<IEnvelopeRepository<ITestRecord>>();
            var keyedRepository = provider.GetRequiredKeyedService<IRepository<ITestRecord>>("file-owner");
            var unkeyedRepository = provider.GetRequiredService<IRepository<ITestRecord>>();

            Assert.IsInstanceOfType<IAsyncDisposable>(owner);
            Assert.IsFalse(compatibilityView is IAsyncDisposable);
            Assert.AreNotSame(owner, compatibilityView);
            Assert.AreSame(keyedRepository, unkeyedRepository);

            await keyedRepository.InitializeAsync();
            Assert.IsTrue(keyedRepository.InitializeAsync().IsCompletedSuccessfully);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task WriteManyAsync_NotificationsDisabled_PreservesBulkFailureWhenWriterCancelsToken()
    {
        var root = CreateTemporaryDirectory();
        using var cancellationSource = new CancellationTokenSource();
        var policy = TestStoragePolicy(hydrateOnInitialize: false) with
        {
            RaiseNotifications = false
        };
        var config = new TestConfig<IIndexedTestRecord>(root, "partial-failure-no-notifications", policy);
        var cache = new EnvelopeConcurrentDictionary<string, IObjectEnvelope<IIndexedTestRecord>>();
        var coordinator = new CoalescingFileWriteCoordinator<IIndexedTestRecord>(
            new SidecarFileWriteLock<IIndexedTestRecord>(policy),
            config,
            policy);
        var writer = new CancelingPartialFailureWriter(root, cancellationSource);
        var repository = new FileEnvelopeRepository<IIndexedTestRecord>(
            config,
            new ObjectReaderAndWriter<IIndexedTestRecord>(
                new RejectingReader<IIndexedTestRecord>(),
                writer),
            cache,
            coordinator,
            policy,
            () => new FileObjectEnvelope<IIndexedTestRecord>
            {
                EnvelopeCacheKey = string.Empty,
                VersionTag = "1.0.0"
            });

        try
        {
            IIndexedTestRecord[] attempted =
            [
                new IndexedTestRecord { Id = "committed" },
                new IndexedTestRecord { Id = "failed" }
            ];

            var exception = await Assert.ThrowsExactlyAsync<StorageBulkOperationException>(
                () => repository.WriteManyAsync(attempted, cancellationSource.Token).AsTask());

            Assert.AreSame(writer.Failure, exception);
            Assert.IsTrue(cancellationSource.IsCancellationRequested);
            CollectionAssert.AreEqual(new[] { 0 }, exception.SucceededIndexes.ToArray());
        }
        finally
        {
            await repository.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ChangeSource_DisposalCanRaceActiveRescanAndIsIdempotent()
    {
        var root = CreateTemporaryDirectory();
        var policy = TestStoragePolicy(hydrateOnInitialize: false);
        var config = new TestConfig<ITestRecord>(root, "change-source-race", policy);
        var source = new FileEnvelopeStorageChangeSource<ITestRecord>(config, policy);
        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Changed += async _ =>
        {
            handlerEntered.TrySetResult();
            await releaseHandler.Task;
        };

        try
        {
            await source.StartAsync();
            await source.StartAsync();
            var payload = Path.Combine(root, "1.0.0", "external.mpk");
            Directory.CreateDirectory(Path.GetDirectoryName(payload)!);
            await File.WriteAllBytesAsync(payload, [0x01]);

            var rescan = source.RescanAsync().AsTask();
            await handlerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var disposal = source.DisposeAsync().AsTask();
            var repeatedDisposal = source.DisposeAsync().AsTask();
            Assert.AreSame(disposal, repeatedDisposal);
            await disposal;

            releaseHandler.TrySetResult();
            await rescan;

            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
                () => source.StartAsync().AsTask());
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
                () => source.RescanAsync().AsTask());
        }
        finally
        {
            releaseHandler.TrySetResult();
            await source.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ChangeSource_BufferedRescanPublishesOnlyAtAtomicBootstrapHandoff()
    {
        var root = CreateTemporaryDirectory();
        var policy = TestStoragePolicy(hydrateOnInitialize: false);
        var config = new TestConfig<ITestRecord>(root, "buffered-rescan", policy);
        var source = new FileEnvelopeStorageChangeSource<ITestRecord>(config, policy);
        var observed = new List<EnvelopeStorageChange>();
        source.Changed += change =>
        {
            observed.Add(change);
            return ValueTask.CompletedTask;
        };

        try
        {
            var bootstrap = (IFileEnvelopeStorageChangeBootstrap)source;
            await bootstrap.StartBufferingAsync();
            var payload = Path.Combine(root, "1.0.0", "during-bootstrap.mpk");
            Directory.CreateDirectory(Path.GetDirectoryName(payload)!);
            await File.WriteAllBytesAsync(payload, [0x01]);

            await source.RescanAsync();
            Assert.IsEmpty(observed);

            await bootstrap.CompleteBootstrapAsync(Array.Empty<string>());
            Assert.HasCount(1, observed);
            Assert.AreEqual(EnvelopeStorageChangeType.Created, observed[0].ChangeType);
            Assert.AreEqual(Path.GetFullPath(payload), observed[0].NewPath);
        }
        finally
        {
            await source.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ChangeSource_AcceptsCaseDistinctPathsOnCaseSensitiveVolumes()
    {
        var root = CreateTemporaryDirectory();
        var versionRoot = Path.Combine(root, "1.0.0");
        Directory.CreateDirectory(versionRoot);
        var lower = Path.Combine(versionRoot, "case.mpk");
        var upper = Path.Combine(versionRoot, "CASE.mpk");
        await File.WriteAllBytesAsync(lower, [0x01]);
        await File.WriteAllBytesAsync(upper, [0x02]);
        if (Directory.EnumerateFiles(versionRoot, "*.mpk").Count() != 2)
        {
            Assert.Inconclusive("The test volume is not case-sensitive.");
        }

        var policy = TestStoragePolicy(hydrateOnInitialize: false);
        var source = new FileEnvelopeStorageChangeSource<ITestRecord>(
            new TestConfig<ITestRecord>(root, "case-distinct-source", policy),
            policy);
        try
        {
            await source.StartAsync();
            await source.RescanAsync();
        }
        finally
        {
            await source.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ChangeSource_RescanReportsAnExternalRevisionAtTheSamePath()
    {
        var root = CreateTemporaryDirectory();
        var versionRoot = Path.Combine(root, "1.0.0");
        Directory.CreateDirectory(versionRoot);
        var payloadPath = Path.Combine(versionRoot, "shared.mpk");
        await File.WriteAllBytesAsync(payloadPath, [0x01]);

        var policy = TestStoragePolicy(hydrateOnInitialize: false) with
        {
            WatchStorageChanges = true,
            StorageChangeDebounce = TimeSpan.FromSeconds(5)
        };
        var source = new FileEnvelopeStorageChangeSource<ITestRecord>(
            new TestConfig<ITestRecord>(root, "external-revision", policy),
            policy);
        EnvelopeStorageChange? observed = null;
        source.Changed += change =>
        {
            if (change.ChangeType is not EnvelopeStorageChangeType.Error)
            {
                observed = change;
            }

            return ValueTask.CompletedTask;
        };

        try
        {
            await source.StartAsync();
            await File.WriteAllBytesAsync(payloadPath, [0x02, 0x03]);

            // A second commit at the same path must remain visible to a rescan.
            await source.RescanAsync();

            Assert.IsNotNull(observed);
            Assert.AreEqual(EnvelopeStorageChangeType.Changed, observed.ChangeType);
            Assert.AreEqual(payloadPath, observed.NewPath);
        }
        finally
        {
            await source.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ChangeSource_WatcherSignalPublishesEqualStampRewriteWhileRescanStaysQuiet()
    {
        var root = CreateTemporaryDirectory();
        var versionRoot = Path.Combine(root, "1.0.0");
        Directory.CreateDirectory(versionRoot);
        var payloadPath = Path.Combine(versionRoot, "equal-stamp.mpk");
        await File.WriteAllBytesAsync(payloadPath, [0x01, 0x02, 0x03, 0x04]);
        var originalLastWriteUtc = File.GetLastWriteTimeUtc(payloadPath);

        var policy = TestStoragePolicy(hydrateOnInitialize: false) with
        {
            StorageChangeDebounce = TimeSpan.FromMilliseconds(10)
        };
        var source = new FileEnvelopeStorageChangeSource<ITestRecord>(
            new TestConfig<ITestRecord>(root, "equal-stamp-watcher", policy),
            policy);
        var completion = new TaskCompletionSource<EnvelopeStorageChange>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCount = 0;
        source.Changed += change =>
        {
            Interlocked.Increment(ref observedCount);
            completion.TrySetResult(change);
            return ValueTask.CompletedTask;
        };

        try
        {
            await source.StartAsync();
            await File.WriteAllBytesAsync(payloadPath, [0x04, 0x03, 0x02, 0x01]);
            File.SetLastWriteTimeUtc(payloadPath, originalLastWriteUtc);

            var rewritten = new FileInfo(payloadPath);
            rewritten.Refresh();
            Assert.AreEqual(4, rewritten.Length);
            Assert.AreEqual(originalLastWriteUtc, rewritten.LastWriteTimeUtc);

            // A metadata-only rescan cannot distinguish this revision and must remain bounded.
            await source.RescanAsync();
            Assert.AreEqual(0, Volatile.Read(ref observedCount));

            // This is the same path used by Created/Changed watcher callbacks, invoked directly
            // so the regression remains deterministic on every supported test platform.
            await source.ObservePath(payloadPath).WaitAsync(TimeSpan.FromSeconds(10));
            var observed = await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(EnvelopeStorageChangeType.Changed, observed.ChangeType);
            Assert.AreEqual(payloadPath, observed.NewPath);
            await source.RescanAsync();
            Assert.AreEqual(1, Volatile.Read(ref observedCount));
        }
        finally
        {
            await source.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ChangeSource_WatcherRenamePublishesOnePairedRenameAndAdvancesBothSnapshots()
    {
        var root = CreateTemporaryDirectory();
        var versionRoot = Path.Combine(root, "1.0.0");
        Directory.CreateDirectory(versionRoot);
        var originalPath = Path.Combine(versionRoot, "before.mpk");
        var renamedPath = Path.Combine(versionRoot, "after.mpk");
        await File.WriteAllBytesAsync(originalPath, [0x01]);

        var policy = TestStoragePolicy(hydrateOnInitialize: false) with
        {
            StorageChangeDebounce = TimeSpan.FromMilliseconds(10)
        };
        var source = new FileEnvelopeStorageChangeSource<ITestRecord>(
            new TestConfig<ITestRecord>(root, "paired-rename-watcher", policy),
            policy);
        var completion = new TaskCompletionSource<EnvelopeStorageChange>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCount = 0;
        source.Changed += change =>
        {
            Interlocked.Increment(ref observedCount);
            completion.TrySetResult(change);
            return ValueTask.CompletedTask;
        };

        try
        {
            await source.StartAsync();
            File.Move(originalPath, renamedPath);

            // Invoke the exact paired path used by FileSystemWatcher.Renamed without depending on
            // the host filesystem's event timing or event-shape conventions.
            await source.ObserveRename(originalPath, renamedPath).WaitAsync(TimeSpan.FromSeconds(10));
            var observed = await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(EnvelopeStorageChangeType.Renamed, observed.ChangeType);
            Assert.AreEqual(originalPath, observed.OldPath);
            Assert.AreEqual(renamedPath, observed.NewPath);

            // A successful paired refresh removes the source snapshot and installs the target;
            // an immediate rescan therefore must not emit follow-up Deleted/Created events.
            await source.RescanAsync();
            Assert.AreEqual(1, Volatile.Read(ref observedCount));
        }
        finally
        {
            await source.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ChangeSource_RescanPublishesCaseOnlyRenameOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("This test targets case-insensitive Windows path identity.");
        }

        var root = CreateTemporaryDirectory();
        var versionRoot = Path.Combine(root, "1.0.0");
        Directory.CreateDirectory(versionRoot);
        var originalPath = Path.Combine(versionRoot, "CaseOnly.mpk");
        var intermediatePath = Path.Combine(versionRoot, "rename-intermediate.mpk");
        var renamedPath = Path.Combine(versionRoot, "caseonly.mpk");
        await File.WriteAllBytesAsync(originalPath, [0x01]);

        var policy = TestStoragePolicy(hydrateOnInitialize: false);
        var config = new TestConfig<ITestRecord>(root, "case-only-rename", policy);
        var cache = new EnvelopeConcurrentDictionary<string, IObjectEnvelope<ITestRecord>>();
        var handler = new FileEnvelopeStorageChangeHandler<ITestRecord>(
            config,
            policy,
            new FixedEnvelopeSerializer<ITestRecord>(new FileObjectEnvelope<ITestRecord>
            {
                EnvelopeCacheKey = "CaseOnly",
                VersionTag = "1.0.0",
                State = StorageObjectState.Active
            }),
            new RejectingEnvelopeLifecycle<ITestRecord>(),
            cache);
        var source = new FileEnvelopeStorageChangeSource<ITestRecord>(
            config,
            policy);
        var observed = new List<EnvelopeStorageChange>();
        source.Changed += async change =>
        {
            _ = await handler.HandleAsync(change);
            observed.Add(change);
        };

        try
        {
            _ = await handler.HandleAsync(new EnvelopeStorageChange(
                EnvelopeStorageChangeType.Created,
                null,
                originalPath));
            Assert.IsTrue(cache.ContainsKey("CaseOnly"));
            await source.StartAsync();
            File.Move(originalPath, intermediatePath);
            File.Move(intermediatePath, renamedPath);
            var actualPath = Directory.EnumerateFiles(versionRoot, "*.mpk").Single();
            if (!StringComparer.Ordinal.Equals(actualPath, renamedPath))
            {
                Assert.Inconclusive("The test volume did not preserve the requested file-name casing.");
            }

            await source.RescanAsync();

            Assert.HasCount(1, observed);
            Assert.AreEqual(EnvelopeStorageChangeType.Renamed, observed[0].ChangeType);
            Assert.AreEqual(originalPath, observed[0].OldPath);
            Assert.AreEqual(renamedPath, observed[0].NewPath);
            Assert.IsFalse(cache.ContainsKey("CaseOnly"));
            Assert.IsTrue(cache.ContainsKey("caseonly"));

            observed.Clear();
            File.Delete(renamedPath);
            await source.RescanAsync();

            Assert.HasCount(1, observed);
            Assert.AreEqual(EnvelopeStorageChangeType.Deleted, observed[0].ChangeType);
            Assert.AreEqual(renamedPath, observed[0].OldPath);
            Assert.IsFalse(cache.ContainsKey("caseonly"));
        }
        finally
        {
            await source.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task PendingWriteRecovery_DoesNotCollapseCaseDistinctPayloads()
    {
        var root = CreateTemporaryDirectory();
        var versionRoot = Path.Combine(root, "1.0.0");
        Directory.CreateDirectory(versionRoot);
        var lowerProbe = Path.Combine(versionRoot, "case-probe");
        var upperProbe = Path.Combine(versionRoot, "CASE-PROBE");
        await File.WriteAllBytesAsync(lowerProbe, [0x01]);
        await File.WriteAllBytesAsync(upperProbe, [0x02]);
        if (Directory.EnumerateFiles(versionRoot, "*", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .Distinct(StringComparer.Ordinal)
            .Count() != 2)
        {
            Assert.Inconclusive("The test volume is not case-sensitive.");
        }

        File.Delete(lowerProbe);
        File.Delete(upperProbe);
        var lowerPayload = Path.Combine(versionRoot, "case.mpk");
        var upperPayload = Path.Combine(versionRoot, "CASE.mpk");
        var lowerReady = lowerPayload + ".pending.0000000000000000001.lower.ready";
        var upperReady = upperPayload + ".pending.0000000000000000002.upper.ready";
        await File.WriteAllBytesAsync(lowerReady, [0x11]);
        await File.WriteAllBytesAsync(upperReady, [0x22]);

        var policy = TestStoragePolicy(hydrateOnInitialize: false);
        var config = new TestConfig<ITestRecord>(root, "case-distinct-pending", policy);
        var coordinator = new CoalescingFileWriteCoordinator<ITestRecord>(
            new SidecarFileWriteLock<ITestRecord>(policy),
            config,
            policy);
        try
        {
            await coordinator.DrainPendingWritesAsync(root, ".mpk");

            CollectionAssert.AreEqual(new byte[] { 0x11 }, await File.ReadAllBytesAsync(lowerPayload));
            CollectionAssert.AreEqual(new byte[] { 0x22 }, await File.ReadAllBytesAsync(upperPayload));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ChangeHandler_UsesRenamedFileNameAsPhysicalCacheIdentity()
    {
        var root = CreateTemporaryDirectory();
        var versionRoot = Path.Combine(root, "1.0.0");
        Directory.CreateDirectory(versionRoot);
        var originalPath = Path.Combine(versionRoot, "serialized-old-physical.mpk");
        var renamedPath = Path.Combine(versionRoot, "renamed-physical.mpk");
        await File.WriteAllBytesAsync(originalPath, [0x01]);

        var policy = TestStoragePolicy(hydrateOnInitialize: false);
        var config = new TestConfig<ITestRecord>(root, "renamed-identity", policy);
        var cache = new EnvelopeConcurrentDictionary<string, IObjectEnvelope<ITestRecord>>();
        var handler = new FileEnvelopeStorageChangeHandler<ITestRecord>(
            config,
            policy,
            new FixedEnvelopeSerializer<ITestRecord>(new FileObjectEnvelope<ITestRecord>
            {
                EnvelopeCacheKey = "serialized-old-physical",
                VersionTag = "1.0.0",
                State = StorageObjectState.Active
            }),
            new RejectingEnvelopeLifecycle<ITestRecord>(),
            cache);
        var source = new FileEnvelopeStorageChangeSource<ITestRecord>(config, policy);
        source.Changed += async change => _ = await handler.HandleAsync(change);
        try
        {
            await source.StartAsync();
            await handler.HandleAsync(new EnvelopeStorageChange(
                EnvelopeStorageChangeType.Created,
                null,
                originalPath));
            Assert.IsTrue(cache.ContainsKey("serialized-old-physical"));

            File.Move(originalPath, renamedPath);
            await source.RescanAsync();

            Assert.IsTrue(cache.ContainsKey("renamed-physical"));
            Assert.IsFalse(cache.ContainsKey("serialized-old-physical"));

            File.Delete(renamedPath);
            await source.RescanAsync();
            Assert.IsFalse(cache.ContainsKey("renamed-physical"));
        }
        finally
        {
            await source.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FileObjectReader_UsesFileNameAsPhysicalIdentityWhenSerializedKeyIsStale(bool seedCache)
    {
        var root = CreateTemporaryDirectory();
        var versionRoot = Path.Combine(root, "1.0.0");
        Directory.CreateDirectory(versionRoot);
        var renamedPath = Path.Combine(versionRoot, "renamed-physical.mpk");
        await File.WriteAllBytesAsync(renamedPath, [0x01]);

        var policy = TestStoragePolicy(hydrateOnInitialize: false);
        var config = new TestConfig<IIndexedTestRecord>(root, "renamed-reader-identity", policy);
        var cache = new EnvelopeConcurrentDictionary<string, IObjectEnvelope<IIndexedTestRecord>>();
        if (seedCache)
        {
            cache.AddOrUpdate(
                "renamed-physical",
                "renamed-physical",
                new FileObjectEnvelope<IIndexedTestRecord>
                {
                    EnvelopeCacheKey = "renamed-physical",
                    VersionTag = "1.0.0",
                    Location = renamedPath,
                    State = StorageObjectState.Active
                });
        }

        var source = new FileEnvelopeStorageChangeSource<IIndexedTestRecord>(config, policy);
        var coordinator = new CoalescingFileWriteCoordinator<IIndexedTestRecord>(
            new SidecarFileWriteLock<IIndexedTestRecord>(policy),
            config,
            policy);
        var serializedEnvelope = new FileObjectEnvelope<IIndexedTestRecord>
        {
            EnvelopeCacheKey = "serialized-old-physical",
            RevisionTimestampUtcMicroseconds = 104,
            VersionTag = "1.0.0",
            Location = renamedPath,
            State = StorageObjectState.Active,
            ObjectInstance = new IndexedTestRecord { Id = "record-1" }
        };
        var reader = new FileObjectReader<IIndexedTestRecord>(
            new FixedEnvelopeSerializer<IIndexedTestRecord>(serializedEnvelope),
            new IndexedEnvelopeLifecycle(),
            cache,
            config,
            policy,
            coordinator,
            source);

        try
        {
            var entity = await reader.ReadAsync(new FileInfo(renamedPath));

            Assert.IsNotNull(entity.Envelope);
            Assert.AreEqual("renamed-physical", entity.Envelope.EnvelopeCacheKey);
            Assert.AreEqual(renamedPath, entity.Envelope.Location);
        }
        finally
        {
            await source.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task FileObjectReader_NormalizesPhysicalIdentityOnStrongCacheFastPath()
    {
        var root = CreateTemporaryDirectory();
        var versionRoot = Path.Combine(root, "1.0.0");
        Directory.CreateDirectory(versionRoot);
        var renamedPath = Path.Combine(versionRoot, "renamed-physical.mpk");
        await File.WriteAllBytesAsync(renamedPath, [0x01]);

        var policy = TestStoragePolicy(hydrateOnInitialize: false) with
        {
            ObjectCacheMode = StorageObjectCacheMode.StrongObject
        };
        var config = new TestConfig<IIndexedTestRecord>(root, "renamed-reader-strong-cache", policy);
        var cache = new EnvelopeConcurrentDictionary<string, IObjectEnvelope<IIndexedTestRecord>>();
        var cachedEntity = new IndexedTestRecord { Id = "record-1" };
        var cachedEnvelope = new FileObjectEnvelope<IIndexedTestRecord>
        {
            EnvelopeCacheKey = "serialized-old-physical",
            VersionTag = "1.0.0",
            Location = Path.Combine(versionRoot, "serialized-old-physical.mpk"),
            State = StorageObjectState.Active,
            ObjectInstance = cachedEntity
        };
        cachedEntity.Envelope = cachedEnvelope;
        cache.AddOrUpdate("renamed-physical", "renamed-physical", cachedEnvelope);

        var source = new FileEnvelopeStorageChangeSource<IIndexedTestRecord>(config, policy);
        var coordinator = new CoalescingFileWriteCoordinator<IIndexedTestRecord>(
            new SidecarFileWriteLock<IIndexedTestRecord>(policy),
            config,
            policy);
        var reader = new FileObjectReader<IIndexedTestRecord>(
            new FixedEnvelopeSerializer<IIndexedTestRecord>(cachedEnvelope),
            new IndexedEnvelopeLifecycle(),
            cache,
            config,
            policy,
            coordinator,
            source);

        try
        {
            var entity = await reader.ReadAsync(new FileInfo(renamedPath));

            Assert.AreSame(cachedEntity, entity);
            var returnedEnvelope = entity.Envelope
                ?? throw new AssertFailedException("Cached entity should retain its envelope.");
            Assert.AreSame(cachedEnvelope, returnedEnvelope);
            Assert.AreEqual("renamed-physical", returnedEnvelope.EnvelopeCacheKey);
            Assert.AreEqual(renamedPath, returnedEnvelope.Location);
        }
        finally
        {
            await source.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private static FileEnvelopeRepository<TContract> CreateRepository<TContract>(
        string root,
        IEnvelopeStorageChangeSource<TContract>? storageChangeSource,
        bool hydrateOnInitialize,
        IObjectReader<TContract>? reader = null)
        where TContract : class, IStoredContract<TContract>
    {
        var policy = TestStoragePolicy(hydrateOnInitialize);
        var config = new TestConfig<TContract>(root, $"test-{Guid.NewGuid():N}", policy);
        var cache = new EnvelopeConcurrentDictionary<string, IObjectEnvelope<TContract>>();
        var coordinator = new CoalescingFileWriteCoordinator<TContract>(
            new SidecarFileWriteLock<TContract>(policy),
            config,
            policy);
        var readerAndWriter = new ObjectReaderAndWriter<TContract>(
            reader ?? new RejectingReader<TContract>(),
            new RejectingWriter<TContract>());
        return new FileEnvelopeRepository<TContract>(
            config,
            readerAndWriter,
            cache,
            coordinator,
            policy,
            () => new FileObjectEnvelope<TContract>
            {
                EnvelopeCacheKey = string.Empty,
                VersionTag = "1.0.0"
            },
            storageChangeSource: storageChangeSource,
            storageChangeHandler: storageChangeSource is null
                ? null
                : new NoopChangeHandler<TContract>());
    }

    private static StoragePolicy TestStoragePolicy(bool hydrateOnInitialize) => StoragePolicy.Default with
    {
        HydrateOnInitialize = hydrateOnInitialize,
        ObjectCacheMode = StorageObjectCacheMode.MetadataOnly,
        WatchStorageChanges = false,
        UseSidecarWriteLocks = true
    };

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "InterfaceDbFileLifecycle", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class TestConfig<TContract>(string root, string key, StoragePolicy policy)
        : IDbContractConfigDto<TContract>
        where TContract : class, IStoredContract<TContract>
    {
        public string EnvelopeDICacheKey => key;
        public string ContractName => key;
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? DataRoot => root;
        public string? ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => ContractRepositoryType.FileSystem;
        public StoragePolicy? StoragePolicy => policy;
    }

    private sealed class BlockingChangeSource<TContract> : IEnvelopeStorageChangeSource<TContract>
        where TContract : class, IStoredContract<TContract>
    {
        private int _startCount;
        private int _disposed;

#pragma warning disable CS0067
        public event Func<EnvelopeStorageChange, ValueTask>? Changed;
#pragma warning restore CS0067

        public TaskCompletionSource StartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseStart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int StartCount => Volatile.Read(ref _startCount);
        public int EffectiveDisposeCount => Volatile.Read(ref _disposed);

        public async ValueTask StartAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _startCount);
            StartEntered.TrySetResult();
            await ReleaseStart.Task.WaitAsync(cancellationToken);
        }

        public ValueTask RescanAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BufferedChangeSource<TContract> :
        IEnvelopeStorageChangeSource<TContract>,
        IFileEnvelopeStorageChangeBootstrap
        where TContract : class, IStoredContract<TContract>
    {
        private readonly Queue<EnvelopeStorageChange> _changes = new();
        private int _buffering;
        private int _bufferedStartCount;
        private int _completeCount;

        public event Func<EnvelopeStorageChange, ValueTask>? Changed;

        public int BufferedStartCount => Volatile.Read(ref _bufferedStartCount);

        public int CompleteCount => Volatile.Read(ref _completeCount);

        public ValueTask StartAsync(CancellationToken cancellationToken = default) =>
            throw new AssertFailedException("Repository should use the buffered bootstrap path.");

        public ValueTask StartBufferingAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _bufferedStartCount);
            Volatile.Write(ref _buffering, 1);
            return ValueTask.CompletedTask;
        }

        public async ValueTask CompleteBootstrapAsync(
            IReadOnlyCollection<string> loadedProviderLocators,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(loadedProviderLocators);
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _completeCount);
            Volatile.Write(ref _buffering, 0);
            while (_changes.Count != 0)
            {
                var change = _changes.Dequeue();
                var handlers = Changed;
                if (handlers is null)
                {
                    continue;
                }

                foreach (Func<EnvelopeStorageChange, ValueTask> handler in handlers.GetInvocationList())
                {
                    await handler(change);
                }
            }
        }

        public void PublishDuringBootstrap(EnvelopeStorageChange change)
        {
            if (Volatile.Read(ref _buffering) != 0)
            {
                _changes.Enqueue(change);
            }
        }

        public ValueTask RescanAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RemovingChangeHandler<TContract>(
        IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>> cache)
        : IEnvelopeStorageChangeHandler<TContract>
        where TContract : class, IStoredContract<TContract>
    {
        public ValueTask<EnvelopeStorageChangeResult<TContract>> HandleAsync(
            EnvelopeStorageChange change,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var physicalKey = Path.GetFileNameWithoutExtension(change.OldPath ?? change.NewPath)
                ?? throw new InvalidOperationException("Test change requires a physical path.");
            cache.TryGetValue(physicalKey, out var oldEnvelope);
            cache.Remove(physicalKey);
            return ValueTask.FromResult(new EnvelopeStorageChangeResult<TContract>(
                change.ChangeType,
                oldEnvelope,
                null));
        }
    }

    private sealed class NoopChangeHandler<TContract> : IEnvelopeStorageChangeHandler<TContract>
        where TContract : class, IStoredContract<TContract>
    {
        public ValueTask<EnvelopeStorageChangeResult<TContract>> HandleAsync(
            EnvelopeStorageChange change,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The lifecycle test does not publish storage changes.");
    }

    private sealed class RejectingReader<TContract> : IObjectReader<TContract>
        where TContract : class, IStoredContract<TContract>
    {
        public Task<TContract> ReadAsync(FileInfo file, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("This lifecycle test does not read payloads.");
    }

    private sealed class RejectingWriter<TContract> : IObjectWriter<TContract>
        where TContract : class, IStoredContract<TContract>
    {
        public ValueTask<TContract> WriteAsync(
            TContract envalope,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("This lifecycle test does not write payloads.");
    }

    private sealed class CancelingPartialFailureWriter(
        string root,
        CancellationTokenSource cancellationSource) : IObjectWriter<IIndexedTestRecord>
    {
        public StorageBulkOperationException? Failure { get; private set; }

        public ValueTask<IIndexedTestRecord> WriteAsync(
            IIndexedTestRecord envalope,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("This regression test exercises the bulk writer directly.");

        public ValueTask<IReadOnlyList<IIndexedTestRecord>> WriteManyAsync(
            IEnumerable<IIndexedTestRecord> envalopes,
            CancellationToken cancellationToken = default)
        {
            var materialized = envalopes.ToArray();
            if (materialized.Length != 2)
            {
                throw new InvalidOperationException("This regression writer requires exactly two objects.");
            }

            var committed = (IndexedTestRecord)materialized[0];
            var committedPath = Path.Combine(root, "1.0.0", "committed.mpk");
            committed.Envelope = new FileObjectEnvelope<IIndexedTestRecord>
            {
                EnvelopeCacheKey = committed.Id,
                VersionTag = "1.0.0",
                Location = committedPath,
                State = StorageObjectState.Active,
                ObjectInstance = committed
            };

            var failed = materialized[1];
            var failedPath = Path.Combine(root, "1.0.0", "failed.mpk");
            Failure = new StorageBulkOperationException(
                StorageOperation.Write,
                [0],
                [
                    new StorageBulkOperationFailure(
                        1,
                        failed.Id,
                        failedPath,
                        new IOException("Simulated durable write failure."))
                ]);

            cancellationSource.Cancel();
            throw Failure;
        }
    }

    private sealed class FixedEnvelopeSerializer<TContract>(IObjectEnvelope<TContract> envelope)
        : IObjectSerializer<TContract>
        where TContract : class, IStoredContract<TContract>
    {
        public byte[] Serialize(IObjectEnvelope<TContract> envalope) =>
            throw new InvalidOperationException("This lifecycle test does not serialize payloads.");

        public IObjectEnvelope<TContract> Deserialize(byte[] data) => envelope;
    }

    private sealed class SwitchableEncryptor : IContextualEncryptor
    {
        public bool FailEncryption { get; set; }
        public bool FailedEncryptionObserved { get; private set; }

        public byte[] Encrypt(ReadOnlySpan<byte> plain)
        {
            if (FailEncryption)
            {
                FailedEncryptionObserved = true;
                throw new IOException("Simulated envelope encryption failure.");
            }

            return plain.ToArray();
        }

        public byte[] Decrypt(ReadOnlySpan<byte> cipher) => cipher.ToArray();

        public byte[] Encrypt(ReadOnlySpan<byte> plain, ReadOnlySpan<byte> associatedData) => Encrypt(plain);

        public byte[] Decrypt(ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> associatedData) => Decrypt(cipher);

        public EncryptionDecryptionResult DecryptWithMetadata(
            ReadOnlySpan<byte> cipher,
            ReadOnlySpan<byte> associatedData)
            => new(Decrypt(cipher), null, RequiresReencryption: false, UsesCurrentEncryption: true);
    }

    private sealed class RejectingEnvelopeLifecycle<TContract> : IEnvelopeLifecycle<TContract>
        where TContract : class, IStoredContract<TContract>
    {
        public ValueTask<IObjectEnvelope<TContract>> WrapAsync(TContract entity) =>
            throw new InvalidOperationException("This lifecycle test does not wrap objects.");

        public TContract Unwrap(IObjectEnvelope<TContract> envelope) =>
            throw new InvalidOperationException("The fixed test envelope has no object instance.");
    }

    private sealed class IndexedEnvelopeLifecycle : IEnvelopeLifecycle<IIndexedTestRecord>
    {
        public ValueTask<IObjectEnvelope<IIndexedTestRecord>> WrapAsync(IIndexedTestRecord entity) =>
            throw new InvalidOperationException("This lifecycle test does not wrap objects.");

        public IIndexedTestRecord Unwrap(IObjectEnvelope<IIndexedTestRecord> envelope)
        {
            var entity = envelope.ObjectInstance
                ?? throw new InvalidOperationException("The fixed test envelope has no object instance.");
            ((IndexedTestRecord)entity).Envelope = envelope;
            return entity;
        }
    }

    private sealed class CountingReader : IObjectReader<IIndexedTestRecord>
    {
        private int _readCount;

        public int ReadCount => Volatile.Read(ref _readCount);

        public Task<IIndexedTestRecord> ReadAsync(
            FileInfo file,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _readCount);
            var entity = new IndexedTestRecord
            {
                Id = Path.GetFileNameWithoutExtension(file.Name)
            };
            var envelope = new FileObjectEnvelope<IIndexedTestRecord>
            {
                EnvelopeCacheKey = entity.Id,
                VersionTag = "1.0.0",
                Location = file.FullName,
                ObjectInstance = entity
            };
            entity.Envelope = envelope;
            return Task.FromResult<IIndexedTestRecord>(entity);
        }
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface ITestRecord : IStoredContract<ITestRecord>
    {
        string Id { get; set; }
    }

    [StorageScope(VersionTag = "1.0.0")]
    [SearchIndex]
    public interface IIndexedTestRecord : IStoredContract<IIndexedTestRecord>
    {
        [SearchIndex(SearchIndexMode.Exact)]
        string Id { get; set; }
    }

    public sealed class IndexedTestRecord : IIndexedTestRecord
    {
        public string Id { get; set; } = string.Empty;
        public IObjectEnvelope<IIndexedTestRecord>? Envelope { get; set; }
    }
}
