// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Storage.Atlas;

public sealed partial class AtlasCoreProviderTests
{
    [TestMethod]
    [DataRow(MemoryWriteMode.WriteBehind)]
    [DataRow(MemoryWriteMode.WriteThrough)]
    public async Task MemoryDeliveryHonorsAtlasTransactionLimitAndConditionalWrites(MemoryWriteMode mode)
    {
        using var root = new ProviderTemporaryDirectory();
        var policy = StoragePolicy.Default with { WatchStorageChanges = false };
        var config = new ProviderConfig(root.Path, policy);
        var services = new ServiceCollection();
        services.AddAtlasCoreRepository(config, new() { StoreOptions = new() { MaximumTransactionMutations = 2 } },
            storageIdentityFactory: new ProviderIdentityFactory());
        services.AddMemoryRepository<IAtlasProviderRecord>("ram", new()
        {
            Mode = mode, BackingRepositories = [config.EnvelopeDICacheKey], MaximumDeliveryBatchSize = 128
        }, policy, new ProviderIdentityFactory());
        await using (var provider = services.BuildServiceProvider())
        {
            var db = provider.GetInterfaceDbRepository<IAtlasProviderRecord>("ram");
            var control = provider.GetRequiredKeyedService<IMemoryRepositoryControl<IAtlasProviderRecord>>("ram");
            var disk = provider.GetInterfaceDbRepository<IAtlasProviderRecord>(config.EnvelopeDICacheKey);
            var saved = await db.SaveManyAsync(Enumerable.Range(0, 5)
                .Select(i => new AtlasProviderRecord { Id = $"r{i}", Name = $"name{i}", Score = i }));
            await control.FlushAsync();
            var outside = await disk.QuerySingleAsync(x => x.Score == 3);
            Assert.AreEqual(saved[3].Envelope!.RevisionTimestampUtcMicroseconds, outside.Envelope!.RevisionTimestampUtcMicroseconds);
            outside.Score = 83;
            await disk.SaveAsync(outside);
            foreach (var row in saved) row.Score += 10;
            var failure = await Assert.ThrowsExactlyAsync<MemoryPersistenceException>(async () =>
            {
                await db.SaveManyAsync(saved);
                await control.FlushAsync();
            });
            Assert.AreEqual(2, failure.CompletedChangesOnTarget);
            Assert.IsTrue(control.Status.IsFaulted);
        }
        await using var reopened = services.BuildServiceProvider();
        var actual = await reopened.GetInterfaceDbRepository<IAtlasProviderRecord>("ram").QueryManyAsync(_ => true).ToArrayAsync();
        CollectionAssert.AreEqual(new[] { 10, 11, 2, 83, 4 }, actual.OrderBy(x => x.Id).Select(x => x.Score).ToArray());
    }
}
