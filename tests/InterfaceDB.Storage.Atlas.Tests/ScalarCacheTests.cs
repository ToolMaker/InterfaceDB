// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Storage.Atlas;

public sealed partial class AtlasCoreProviderTests
{
    [TestMethod]
    [DataRow(0)]
    [DataRow(8192)]
    public async Task ScalarCacheKeepsAtlasCopiesIsolatedAfterReopen(int budget)
    {
        using var root = new ProviderTemporaryDirectory();
        var config = new ProviderConfig(root.Path, StoragePolicy.Default with
        {
            ObjectCacheMode = StorageObjectCacheMode.StrongObject, ScalarSnapshotBudgetBytes = budget
        });
        string name = Guid.NewGuid().ToString("N");
        string key;
        await using (var writer = BuildProvider(config, ProviderOptions()))
        {
            var db = writer.GetRequiredService<IRepository<IAtlasProviderRecord>>();
            await db.InitializeAsync();
            var saved = await db.SaveAsync(new AtlasProviderRecord { Id = "record", Name = name, Score = 17 });
            key = saved.Envelope!.EnvelopeCacheKey;
            saved.Name = "unsaved";
        }
        await using var reader = BuildProvider(config, ProviderOptions());
        var repo = reader.GetRequiredService<IRepository<IAtlasProviderRecord>>();
        await repo.InitializeAsync();
        // The first point read may materialize from storage after catalog-only initialization.
        var initial = await repo.QueryFirstByStorageKeyAsync(key);
        Assert.AreEqual(name, initial!.Name);
        initial.Name = "draft before cache hits";
        var first = (await repo.QueryFirstByStorageKeyAsync(key))!;
        var second = (await repo.QueryFirstByStorageKeyAsync(key))!;
        Assert.AreEqual(budget > 0, ReferenceEquals(first.Name, second.Name));
        Assert.AreNotSame(first, second);
        Assert.AreNotSame(first.Envelope, second.Envelope);
        first.Name = "draft";
        Assert.AreEqual(name, second.Name);
        Assert.IsNull(await repo.SearchFirstAsync(r => r.Name == "draft"));
        first.Score = 42;
        await repo.SaveAsync(first);
        var latest = await repo.QueryFirstByStorageKeyAsync(key);
        Assert.AreEqual(42, latest!.Score);
        Assert.AreEqual("draft", latest.Name);
        Assert.AreEqual(17, second.Score);
    }
}
