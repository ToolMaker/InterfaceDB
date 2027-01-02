// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Resilient;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories.Resilient;

[TestClass]
public sealed partial class RealProviderCompositionTests
{
    [TestMethod]
    public async Task DurableFileEndpoints_ReopenPendingUpsertAndTombstoneWithoutCopyingEnvelopes()
    {
        var testRoot = Path.Combine(
            Path.GetTempPath(),
            "InterfaceDB.Commercial.Tests",
            Guid.NewGuid().ToString("N"));
        var preferredRoot = Path.Combine(testRoot, "preferred");
        var peerRoot = Path.Combine(testRoot, "peer");

        try
        {
            await using (var provider = CreateProvider(preferredRoot, peerRoot))
            {
                var repository = provider.GetRequiredService<IResilientRepository<IRealProviderTestRecord>>();
                await repository.InitializeAsync();

                var saved = await repository.SaveAsync(new RealProviderTestRecord
                {
                    Key = "customer",
                    Value = "pending-before-restart"
                });
                Assert.IsNotNull(saved.Envelope);
                Assert.AreEqual("customer", saved.Envelope.EnvelopeCacheKey);
                Assert.IsNull(saved.Envelope.Location);
                Assert.IsNull(saved.Envelope.ExtensionMetadata);

                var preferred = provider.GetRequiredKeyedService<IRepository<IRealProviderTestRecord>>(
                    "physical-preferred");
                var pending = ReadMetadata(
                    (await preferred.QueryFirstByStorageKeyAsync("customer"))!);
                Assert.AreNotEqual(Guid.Empty, pending.PendingMutationId);

                var peer = provider.GetRequiredKeyedService<IRepository<IRealProviderTestRecord>>(
                    "physical-peer");
                Assert.IsNull(await peer.QueryFirstByStorageKeyAsync("customer"));
            }

            await using (var provider = CreateProvider(preferredRoot, peerRoot))
            {
                var repository = provider.GetRequiredService<IResilientRepository<IRealProviderTestRecord>>();
                await repository.InitializeAsync();
                var result = await repository.SynchronizeAsync("customer");
                Assert.AreEqual(1, result.PeerCommits);
                Assert.AreEqual(1, result.Acknowledgements);

                var preferred = provider.GetRequiredKeyedService<IRepository<IRealProviderTestRecord>>(
                    "physical-preferred");
                var peer = provider.GetRequiredKeyedService<IRepository<IRealProviderTestRecord>>(
                    "physical-peer");
                var preferredEntity = await preferred.QueryFirstByStorageKeyAsync("customer");
                var peerEntity = await peer.QueryFirstByStorageKeyAsync("customer");
                Assert.IsNotNull(preferredEntity);
                Assert.IsNotNull(peerEntity);
                Assert.AreEqual("pending-before-restart", peerEntity.Value);
                Assert.AreNotSame(preferredEntity.Envelope, peerEntity.Envelope);
                Assert.AreEqual("customer-0", preferredEntity.Envelope!.EnvelopeCacheKey);
                Assert.AreEqual("customer-0", peerEntity.Envelope!.EnvelopeCacheKey);
                StringAssert.StartsWith(
                    Path.GetFullPath(preferredEntity.Envelope.Location!),
                    Path.GetFullPath(preferredRoot));
                StringAssert.StartsWith(
                    Path.GetFullPath(peerEntity.Envelope!.Location!),
                    Path.GetFullPath(peerRoot));
                Assert.AreEqual(
                    ReadMetadata(preferredEntity).RevisionTimestampUtcMicroseconds,
                    ReadMetadata(peerEntity).RevisionTimestampUtcMicroseconds);

                Assert.IsTrue(await repository.DeleteAsync(preferredEntity));
                Assert.IsNull(await repository.QueryFirstByStorageKeyAsync("customer"));
                Assert.IsTrue(ReadMetadata(
                    (await preferred.QueryFirstByStorageKeyAsync("customer"))!).IsTombstone);
            }

            await using (var provider = CreateProvider(preferredRoot, peerRoot))
            {
                var repository = provider.GetRequiredService<IResilientRepository<IRealProviderTestRecord>>();
                await repository.InitializeAsync();
                var result = await repository.SynchronizeAsync("customer");
                Assert.AreEqual(1, result.PeerCommits);
                Assert.AreEqual(1, result.Acknowledgements);
                Assert.IsNull(await repository.QueryFirstByStorageKeyAsync("customer"));

                var peer = provider.GetRequiredKeyedService<IRepository<IRealProviderTestRecord>>(
                    "physical-peer");
                var peerTombstone = await peer.QueryFirstByStorageKeyAsync("customer");
                Assert.IsNotNull(peerTombstone);
                Assert.IsTrue(ReadMetadata(peerTombstone).IsTombstone);
            }
        }
        finally
        {
            if (Directory.Exists(testRoot))
            {
                Directory.Delete(testRoot, recursive: true);
            }
        }
    }

    private static ServiceProvider CreateProvider(string preferredRoot, string peerRoot, bool notifications = false)
    {
        var preferredConfig = new TestContractConfig("preferred-config", preferredRoot);
        var peerConfig = new TestContractConfig("peer-config", peerRoot);
        var mapper = new RealProviderTestMapper();
        var storagePolicy = new StoragePolicy
        {
            DurabilityMode = StorageDurabilityMode.Durable,
            WatchStorageChanges = false,
            HydrateOnInitialize = false,
            RepositoryNotifications = notifications ? new() : null
        };
        var services = new ServiceCollection();

        services.AddRepository<IRealProviderTestRecord>(
            preferredConfig,
            "physical-preferred",
            storagePolicy: storagePolicy,
            storageIdentityFactory:
                new FlatFileStorageIdentityFactory<IRealProviderTestRecord, string>(
                    preferredConfig,
                    mapper),
            durabilityMode: StorageDurabilityMode.Durable);
        services.AddRepository<IRealProviderTestRecord>(
            peerConfig,
            "physical-peer",
            storagePolicy: storagePolicy,
            storageIdentityFactory:
                new FlatFileStorageIdentityFactory<IRealProviderTestRecord, string>(
                    peerConfig,
                    mapper),
            durabilityMode: StorageDurabilityMode.Durable);
        services.AddResilientRepository(
            resilientRepositoryKey: "logical-records",
            preferredRepositoryKey: "physical-preferred",
            peerRepositoryKey: "physical-peer",
            entityMapper: mapper,
            policy: new ResilientRepositoryOptions<IRealProviderTestRecord>
            {
                DatasetId = "real-provider-tests",
                RevisionCheckMode = RevisionCheckMode.PreferredOnly,
                MutationAuthority = MutationAuthority.PreferredWritable,
                EnableBackgroundSynchronization = false
            });

        return services.BuildServiceProvider();
    }

    [TestMethod]
    public async Task CurrentDeliveryStateSurvivesReopenWithoutAnImplicitWrite()
    {
        var root = Path.Combine(Path.GetTempPath(), "idb-commercial-revision-" + Guid.NewGuid());
        var preferredRoot = Path.Combine(root, "preferred"); var peerRoot = Path.Combine(root, "peer");
        var pending = Guid.NewGuid(); var applied = Guid.NewGuid();
        var delivery = new ResilientEnvelopeMetadata(ResilientEnvelopeMetadata.CurrentFormatVersion, 0, false, pending, PendingMutationKind.Upsert, applied);
        long revision;
        string path;
        try
        {
            await using (var di = CreateProvider(preferredRoot, peerRoot))
            {
                var endpoint = (IEnvelopeMetadataRepository<IRealProviderTestRecord>)di.GetRequiredKeyedService<IRepository<IRealProviderTestRecord>>("physical-preferred");
                var saved = await endpoint.SaveWithExtensionMetadataAsync(new RealProviderTestRecord { Key = "pending", Value = "v1" }, null,
                    ResilientEnvelopeMetadataCodec.Encode(delivery));
                revision = saved.Envelope!.RevisionTimestampUtcMicroseconds;
                path = saved.Envelope!.Location!;
            }
            var bytes = await File.ReadAllBytesAsync(path);
            await using var provider = CreateProvider(preferredRoot, peerRoot);
            var repository = provider.GetRequiredService<IResilientRepository<IRealProviderTestRecord>>();
            await repository.InitializeAsync();
            var loaded = (await repository.QueryFirstByStorageKeyAsync("pending"))!;
            Assert.AreEqual(revision, loaded.Envelope!.RevisionTimestampUtcMicroseconds);
            var preferred = provider.GetRequiredKeyedService<IRepository<IRealProviderTestRecord>>("physical-preferred");
            var current = (await preferred.QueryFirstByStorageKeyAsync("pending"))!;
            var metadata = ReadMetadata(current);
            Assert.AreEqual(pending, metadata.PendingMutationId); Assert.AreEqual(applied, metadata.LastAppliedMutationId);
            Assert.AreEqual(ResilientEnvelopeMetadata.CurrentFormatVersion, metadata.FormatVersion);
            CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(path));
            Assert.AreEqual(0L, ResilientEnvelopeMetadataCodec.Decode(current.Envelope!.ExtensionMetadata).RevisionTimestampUtcMicroseconds);
            var synchronized = await repository.SynchronizeAsync("pending");
            Assert.AreEqual(1, synchronized.Acknowledgements);
            var acknowledged = (await preferred.QueryFirstByStorageKeyAsync("pending"))!;
            Assert.AreEqual(revision, acknowledged.Envelope!.RevisionTimestampUtcMicroseconds);
            Assert.AreEqual(Guid.Empty, ReadMetadata(acknowledged).PendingMutationId);
            loaded.Value = "new";
            var next = await repository.SaveAsync(loaded);
            Assert.IsTrue(next.Envelope!.RevisionTimestampUtcMicroseconds > revision);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task PreferredIndexTracksCommittedValuesAndHidesStalePeerMatchesUntilReconciled()
    {
        var root = Path.Combine(Path.GetTempPath(), "InterfaceDB-Preferred-Index-" + Guid.NewGuid());
        try
        {
            await using var provider = CreateProvider(Path.Combine(root, "preferred"), Path.Combine(root, "peer"));
            var repo = provider.GetRequiredService<IResilientRepository<IRealProviderTestRecord>>();
            var preferred = provider.GetRequiredKeyedService<IRepository<IRealProviderTestRecord>>("physical-preferred");
            var peer = provider.GetRequiredKeyedService<IRepository<IRealProviderTestRecord>>("physical-peer");
            await repo.SaveAsync(new RealProviderTestRecord { Key = "one", Value = "initial" });
            Assert.IsNotNull(await preferred.SearchFirstAsync(x => x.Value == "initial"));
            Assert.IsNull(await peer.SearchFirstAsync(x => x.Value == "initial"));
            Assert.IsTrue((await repo.SynchronizeAsync("one")).IsSuccessful);

            var current = (await repo.SearchFirstAsync(x => x.Value == "initial"))!;
            var stale = (await repo.SearchFirstAsync(x => x.Value == "initial"))!;
            current.Value = "current";
            stale.Value = "rejected";
            await repo.SaveAsync(current);
            await Assert.ThrowsExactlyAsync<WriteConflictException<IRealProviderTestRecord>>(async () => await repo.SaveAsync(stale));
            Assert.IsNull(await preferred.SearchFirstAsync(x => x.Value == "rejected"));
            Assert.IsNotNull(await peer.SearchFirstAsync(x => x.Value == "initial"));
            Assert.IsNull(await repo.SearchFirstAsync(x => x.Value == "initial"));
            Assert.IsNotNull(await repo.SearchFirstAsync(x => x.Value == "current"));
            Assert.IsTrue((await repo.SynchronizeAsync("one")).IsSuccessful);
            Assert.IsNull(await peer.SearchFirstAsync(x => x.Value == "initial"));
            Assert.IsNotNull(await peer.SearchFirstAsync(x => x.Value == "current"));

            Assert.IsTrue(await repo.DeleteAsync((await repo.SearchFirstAsync(x => x.Value == "current"))!));
            Assert.IsNull(await repo.SearchFirstAsync(x => x.Value == "current"));
            Assert.IsTrue((await repo.SynchronizeAsync("one")).IsSuccessful);
            Assert.IsTrue(ReadMetadata((await peer.QueryFirstByStorageKeyAsync("one"))!).IsTombstone);
            Assert.IsNull(await repo.SearchFirstAsync(x => x.Value == "current"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task SeparateLogicalApplicationCopiesCannotOverwriteEachOther()
    {
        var root = Path.Combine(Path.GetTempPath(), "idb-commercial-conflict-" + Guid.NewGuid());
        try
        {
            await using var di = CreateProvider(Path.Combine(root, "preferred"), Path.Combine(root, "peer"));
            var repo = di.GetRequiredService<IResilientRepository<IRealProviderTestRecord>>();
            await repo.SaveAsync(new RealProviderTestRecord { Key = "one", Value = "first" });
            var a = (await repo.QueryFirstByStorageKeyAsync("one"))!;
            var b = (await repo.QueryFirstByStorageKeyAsync("one"))!;
            a.Value = "winner"; b.Value = "stale";
            var saved = await repo.SaveAsync(a);
            await Assert.ThrowsExactlyAsync<WriteConflictException<IRealProviderTestRecord>>(() => repo.SaveAsync(b).AsTask());
            await repo.SynchronizeAsync("one");
            var afterAck = (await repo.QueryFirstByStorageKeyAsync("one"))!;
            Assert.AreEqual(saved.Envelope!.RevisionTimestampUtcMicroseconds, afterAck.Envelope!.RevisionTimestampUtcMicroseconds);
            Assert.AreEqual("winner", afterAck.Value);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static ResilientEnvelopeMetadata ReadMetadata(IRealProviderTestRecord entity)
        => ResilientEnvelopeMetadataCodec.Decode(entity.Envelope!);

    private sealed class TestContractConfig(string databaseKey, string dataRoot)
        : IDbContractConfigDto<IRealProviderTestRecord>
    {
        public string EnvelopeDICacheKey { get; } = databaseKey;

        public string ContractName => "RealProviderTestRecords";

        public string FileExtension => ".mpk";

        public string? ImplementationsPath => null;

        public string? ContractPath => null;

        public string? MigrationsPath => null;

        public string? DataRoot { get; } = dataRoot;

        public string? ActiveVersion => "1.0.0";

        public ContractRepositoryType RepositoryType => ContractRepositoryType.FileSystem;

        public StorageObjectCardinality ObjectCardinality => StorageObjectCardinality.Multiple;

        public StoragePolicy? StoragePolicy => null;
    }
}

[StorageScope(VersionTag = "1.0.0")]
public interface IRealProviderTestRecord : IStoredContract<IRealProviderTestRecord>
{
    string Key { get; set; }

    [SearchIndex] string Value { get; set; }

    List<string> Tags { get; set; }
}

public sealed class RealProviderTestRecord : IRealProviderTestRecord
{
    public string Key { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;

    public List<string> Tags { get; set; } = [];

    public IObjectEnvelope<IRealProviderTestRecord>? Envelope { get; set; }
}

public sealed class RealProviderTestMapper :
    IResilientEntityMapper<IRealProviderTestRecord>,
    IEnvelopeKeyFactory<IRealProviderTestRecord, string>
{
    public string GetStorageKey(IRealProviderTestRecord entity) => entity.Key;

    public string CreateKey(IRealProviderTestRecord instance) => GetStorageKey(instance);

    public IRealProviderTestRecord CreateDetachedCopy(IRealProviderTestRecord source)
        => new RealProviderTestRecord
        {
            Key = source.Key,
            Value = source.Value,
            Tags = [.. source.Tags]
        };

    public void CopyValues(IRealProviderTestRecord source, IRealProviderTestRecord target)
    {
        target.Key = source.Key;
        target.Value = source.Value;
        target.Tags = [.. source.Tags];
    }
}
