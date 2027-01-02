// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Development.Tests.Storage.Atlas.Qualification;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Storage.Atlas;

// This suite references all four local providers. Use ordinary registrations so
// the same contract exercises the default physical key and cache for each store.
[TestClass]
public sealed class RecordBatchProviderTests
{
    private sealed record Store(string DataRoot, ContractRepositoryType RepositoryType)
        : IDbContractConfigDto<IRecord>
    {
        public string EnvelopeDICacheKey => "orders";
        public string ContractName => "orders";
        public string ActiveVersion => "1.0.0";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public StoragePolicy StoragePolicy => StoragePolicy.Default with
        {
            WatchStorageChanges = false,
            UsePersistentSearchIndexCatalog = false,
            HydrateOnInitialize = false,
            ObjectCacheMode = StorageObjectCacheMode.StrongObject,
            DurabilityMode = RepositoryType == ContractRepositoryType.Memory
                ? StorageDurabilityMode.Performance : StorageDurabilityMode.Durable
        };
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.Memory)]
    [DataRow(ContractRepositoryType.FileSystem)]
    [DataRow(ContractRepositoryType.SegmentCore)]
    [DataRow(ContractRepositoryType.AtlasCore)]
    public async Task RecordBatch_OrderedSlotsAndIndependentReads(ContractRepositoryType type)
    {
        using var root = new HybridPartitionTests.Temp();
        var store = new Store(root.Path, type);
        var services = new ServiceCollection();
        switch (type)
        {
            case ContractRepositoryType.Memory: services.AddMemoryRepository<IRecord>(store); break;
            case ContractRepositoryType.FileSystem: services.AddFileRepository<IRecord>(store); break;
            case ContractRepositoryType.SegmentCore: services.AddSegmentCoreRepository<IRecord>(store); break;
            case ContractRepositoryType.AtlasCore: services.AddAtlasCoreRepository<IRecord>(store); break;
            default: throw new ArgumentOutOfRangeException(nameof(type));
        }

        await using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredKeyedService<IRepository<IRecord>>(store.EnvelopeDICacheKey);
        var reader = provider.GetRequiredKeyedService<IRecordBatchReader<IRecord>>(store.EnvelopeDICacheKey);
        Assert.AreSame(reader, provider.GetRequiredService<IRecordBatchReader<IRecord>>());
        var rows = await repository.SaveManyAsync([
            new Record { Id = "first", Value = 1 },
            new Record { Id = "second", Value = 2, Payload = [3] }
        ]);
        var first = rows[0].Envelope!.EnvelopeCacheKey;
        var second = rows[1].Envelope!.EnvelopeCacheKey;

        var batch = await reader.GetByRecordIdsAsync(["absent", second, first, second, "absent"]);
        Assert.AreEqual(5, batch.Count);
        Assert.IsNull(batch[0]);
        Assert.AreEqual(2, batch[1]!.Value);
        Assert.AreEqual(1, batch[2]!.Value);
        Assert.AreSame(batch[1], batch[3]);
        Assert.IsNull(batch[4]);
        Assert.AreEqual(rows[1].Envelope!.RevisionTimestampUtcMicroseconds,
            batch[1]!.Envelope!.RevisionTimestampUtcMicroseconds);

        batch[1]!.Value = 42;
        batch[1]!.Payload[0] = 99;
        var fresh = (await reader.GetByRecordIdsAsync([second]))[0]!;
        Assert.AreEqual(2, fresh.Value);
        Assert.AreEqual((byte)3, fresh.Payload[0]);
        Assert.AreEqual(0, (await reader.GetByRecordIdsAsync([])).Count);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await reader.GetByRecordIdsAsync([first, " "]));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () =>
            await reader.GetByRecordIdsAsync(Enumerable.Repeat(first, 1025).ToArray()));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await reader.GetByRecordIdsAsync([first], new CancellationToken(true)));
    }
}
