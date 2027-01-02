// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Embedded;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Serialization.MessagePack;
using Microsoft.Extensions.DependencyInjection;
using static InterfaceDB.Development.Tests.Repositories.RepositoryNotificationTests;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class RevisionCompatibilityTests
{
    private static readonly SegmentCoreRepositoryOptions Options = new() { EnableBackgroundMaintenance = false, CheckpointOnDispose = false };
    private static string StoreRoot(string root) => Path.Combine(root, Options.DirectoryName, "1.0.0");
    private static ServiceProvider Open(string root, bool segment)
    {
        var policy = StoragePolicy.Default with { ObjectCacheMode = StorageObjectCacheMode.MetadataOnly,
            RaiseNotifications = false, WatchStorageChanges = false, HydrateOnInitialize = false, DurabilityMode = StorageDurabilityMode.Durable };
        var config = new Config(root, segment ? ContractRepositoryType.SegmentCore : ContractRepositoryType.FileSystem, policy);
        var services = new ServiceCollection();
        if (segment) services.AddSegmentCoreRepository(config, Options, storageIdentityFactory: new Identity(root));
        else services.AddFileRepository(config, storageIdentityFactory: new Identity(root));
        return services.BuildServiceProvider();
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task UnsupportedEnvelopeIsRejectedWithoutRewritingTheRecord(bool segment, bool missingRevision)
    {
        var root = Path.Combine(Path.GetTempPath(), "idb-legacy-revision-" + Guid.NewGuid());
        try
        {
            var envelope = new FileObjectEnvelope<IRecord> { EnvelopeCacheKey = "legacy", VersionTag = "1.0.0",
                ObjectInstance = new Record { Id = "legacy", Value = 1 }, ExtensionMetadata = [4, 5, 6] };
            var bytes = new BinaryObjectSerializer<IRecord>().Serialize(envelope);
            var legacy = missingRevision ? bytes : "IDB5"u8.ToArray().Concat(bytes.AsSpan(12).ToArray()).ToArray();
            if (segment)
            {
                await using var store = await SegmentCoreStore.OpenAsync(StoreRoot(root), Options.StoreOptions);
                await store.SaveAsync("legacy", legacy);
            }
            else
            {
                Directory.CreateDirectory(Path.Combine(root, "1.0.0"));
                await File.WriteAllBytesAsync(Path.Combine(root, "1.0.0", "legacy.mpk"), legacy);
            }
            await using (var provider = Open(root, segment))
            {
                var repo = provider.GetRequiredService<IRepository<IRecord>>();
                await Assert.ThrowsAsync<InvalidDataException>(async () =>
                {
                    await repo.InitializeAsync();
                    await repo.QueryFirstAsync(x => x.Id == "legacy");
                });
            }
            if (segment)
            {
                await using var store = await SegmentCoreStore.OpenAsync(StoreRoot(root), Options.StoreOptions);
                CollectionAssert.AreEqual(legacy, await store.GetAsync("legacy"));
            }
            else
            {
                CollectionAssert.AreEqual(legacy, await File.ReadAllBytesAsync(Path.Combine(root, "1.0.0", "legacy.mpk")));
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [TestMethod] [DataRow(false)] [DataRow(true)]
    public async Task ReopenAfterDeletionNeverReusesImportedFutureRevision(bool segment)
    {
        var root = Path.Combine(Path.GetTempPath(), "idb-recreate-revision-" + Guid.NewGuid());
        const long future = 1_000_000_000_000_000_000;
        IRecord old;
        string key;
        try
        {
            await using (var provider = Open(root, segment))
            {
                var repo = provider.GetRequiredService<IEnvelopeMetadataRepository<IRecord>>();
                var saved = await repo.SaveAsync(new Record { Id = "same", Value = 1 });
                key = saved.Envelope!.EnvelopeCacheKey;
                old = await repo.SaveWithExtensionMetadataAsync(new Record { Id = "same", Value = 2 }, key, null,
                    new EnvelopeWriteCondition(saved.Envelope.RevisionTimestampUtcMicroseconds, EnvelopeRevisionAction.Import, future));
                var deleting = (await repo.QueryFirstAsync(x => x.Id == "same"))!;
                await repo.DeleteAsync(deleting);
            }
            await using var reopened = Open(root, segment);
            var repository = reopened.GetRequiredService<IRepository<IRecord>>();
            var recreated = await repository.SaveAsync(new Record { Id = "same", Value = 3 });
            Assert.AreEqual(key, recreated.Envelope!.EnvelopeCacheKey);
            Assert.IsTrue(recreated.Envelope.RevisionTimestampUtcMicroseconds > future);
            await Assert.ThrowsExactlyAsync<WriteConflictException<IRecord>>(() => repository.SaveAsync(old).AsTask());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task SegmentBackupIncludesClockAndRestoredStoreAdvancesAfterRecreation()
    {
        var root = Path.Combine(Path.GetTempPath(), "idb-revision-backup-" + Guid.NewGuid());
        var backup = root + "-backup"; var restore = root + "-restore";
        const long future = 1_000_000_000_000_000_000;
        try
        {
            await using (var provider = Open(root, true))
            {
                var repo = provider.GetRequiredService<IEnvelopeMetadataRepository<IRecord>>();
                var saved = await repo.SaveWithExtensionMetadataAsync(new Record { Id = "same" }, null, null,
                    new EnvelopeWriteCondition(0, EnvelopeRevisionAction.Import, future));
                await repo.DeleteAsync(saved);
                await provider.GetRequiredService<ISegmentCoreRepositoryMaintenance<IRecord>>().BackupAsync(backup);
                Assert.IsTrue(File.Exists(Path.Combine(backup, ".idb-revision-clock")));
            }
            await SegmentCoreStore.RestoreBackupAsync(backup, StoreRoot(restore), Options.StoreOptions);
            await using var restored = Open(restore, true);
            var recreated = await restored.GetRequiredService<IRepository<IRecord>>().SaveAsync(new Record { Id = "same" });
            Assert.IsTrue(recreated.Envelope!.RevisionTimestampUtcMicroseconds > future);
        }
        finally { foreach (var path in new[] { root, backup, restore }) if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    private sealed class Identity(string root) : IEnvelopeStorageIdentityFactory<IRecord>
    {
        public StorageObjectCardinality ObjectCardinality => StorageObjectCardinality.Single;
        public void InitEnvelope(IObjectEnvelope<IRecord> envelope)
        {
            if (string.IsNullOrWhiteSpace(envelope.EnvelopeCacheKey)) envelope.EnvelopeCacheKey = envelope.ObjectInstance!.Id;
            envelope.Location ??= Path.Combine(root, "1.0.0", envelope.EnvelopeCacheKey + ".mpk");
        }
    }
}
