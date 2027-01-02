// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Storage.Atlas;

public sealed partial class AtlasCoreProviderTests
{
    [TestMethod]
    public async Task Repository_WriteBehind_PublishesCommittedUpdatesWhileOpenAndWarmStartsWithoutHydration()
    {
        using var root = new ProviderTemporaryDirectory();
        var policy = StoragePolicy.Default with
        {
            HydrateOnInitialize = false,
            RaiseNotifications = false,
            SearchIndexWriteBehindInterval = TimeSpan.FromMilliseconds(20)
        };
        var config = new ProviderConfig(root.Path, policy);
        var options = ProviderOptions();
        await using (var services = BuildProvider(config, options))
        {
            var db = services.GetRequiredService<IRepository<IAtlasProviderRecord>>();
            await db.InitializeAsync();
            var saved = await db.SaveManyAsync(CreateRecords(12));
            await WaitForLocalCatalogAsync(root.Path, 12);
            saved[3].Score = 53;
            await db.SaveAsync(saved[3]);
            Assert.IsTrue(await db.DeleteAsync(saved[5]));
            await WaitForLocalCatalogAsync(root.Path, 11);
            Assert.IsNotNull(await db.SearchFirstAsync(r => r.Score == 53));
        }

        var serializer = new CountingObjectSerializer();
        await using var reopened = BuildProvider(config, options, serializer: serializer);
        var reader = reopened.GetRequiredService<IRepository<IAtlasProviderRecord>>();
        await reader.InitializeAsync();
        Assert.AreEqual(0, serializer.DeserializeCount);
        Assert.IsNull(await reader.SearchFirstAsync(r => r.Score == 3));
        Assert.IsNull(await reader.SearchFirstAsync(r => r.Score == 5));
        Assert.IsNotNull(await reader.SearchFirstAsync(r => r.Score == 53));
        Assert.AreEqual(1, serializer.DeserializeCount);
    }

    [TestMethod]
    public async Task Repository_MemoryOnly_IgnoresBackgroundCatalogSettings()
    {
        using var root = new ProviderTemporaryDirectory();
        var policy = StoragePolicy.Default with
        {
            UsePersistentSearchIndexCatalog = false,
            SearchIndexWriteBehindInterval = TimeSpan.FromMilliseconds(5)
        };
        await using (var services = BuildProvider(new ProviderConfig(root.Path, policy), ProviderOptions()))
        {
            var db = services.GetRequiredService<IRepository<IAtlasProviderRecord>>();
            await db.InitializeAsync();
            await db.SaveManyAsync(CreateRecords(4));
            Assert.IsNotNull(await db.SearchFirstAsync(r => r.Score == 3));
        }
        Assert.IsEmpty(Directory.GetFiles(root.Path, "*.idbsidx*", SearchOption.AllDirectories));
    }

    private static async Task WaitForLocalCatalogAsync(string root, int records)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!timeout.IsCancellationRequested)
        {
            var path = Directory.GetFiles(root, "*.idbsidx", SearchOption.AllDirectories).SingleOrDefault();
            if (path is not null)
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new BinaryReader(stream);
                stream.Position = 12;
                if (reader.ReadInt32() == records) return;
            }
            await Task.Delay(20);
        }
        Assert.Fail($"The open store didn't checkpoint {records} records.");
    }
}
