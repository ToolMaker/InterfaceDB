// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Storage.Atlas;

public sealed partial class AtlasCoreProviderTests
{
    [TestMethod]
    [DataRow(StorageObjectCacheMode.MetadataOnly)]
    [DataRow(StorageObjectCacheMode.StrongObject)]
    [DataRow(StorageObjectCacheMode.WeakObject)]
    public async Task BroadIndexedReadsKeepOrderIsolationAndReopenAcrossSeveralWindows(StorageObjectCacheMode mode)
    {
        using var root = new ProviderTemporaryDirectory();
        var config = new ProviderConfig(root.Path, StoragePolicy.Default with
        {
            ObjectCacheMode = mode, MaxReadConcurrency = 4, RaiseNotifications = false
        });
        var options = ProviderOptions();
        const int count = 1100;
        string[] keys;
        await using (var writer = BuildProvider(config, options))
        {
            var stored = await writer.GetRequiredService<IEnvelopeRepository<IAtlasProviderRecord>>().WriteManyAsync(CreateRecords(count));
            keys = stored.Select(row => row.Envelope!.EnvelopeCacheKey).Reverse().ToArray();
        }
        await using var services = BuildProvider(config, options);
        var envelopes = services.GetRequiredService<IEnvelopeRepository<IAtlasProviderRecord>>();
        var repository = services.GetRequiredKeyedService<IRepository<IAtlasProviderRecord>>(config.EnvelopeDICacheKey);
        await repository.InitializeAsync();
        var batches = (IBatchedEnvelopeRepository<IAtlasProviderRecord>)envelopes;
        var requested = keys.Take(987).Append("missing-key").Append(keys[1]).ToArray();
        var actual = await batches.GetPhysicalManyAsync(requested);
        CollectionAssert.AreEqual(keys.Take(987).Append(keys[1]).ToArray(), actual.Select(item => item.EnvelopeCacheKey).ToArray());
        Assert.AreSame(actual[1], actual[^1]);
        actual[1].ObjectInstance!.Name = "never saved";
        var seen = new HashSet<int>();
        await foreach (var row in repository.SearchManyAsync(row => row.Score >= 0))
        {
            Assert.IsTrue(seen.Add(row.Score));
            Assert.AreEqual($"Record {row.Score}", row.Name);
            Assert.IsTrue(row.Envelope!.RevisionTimestampUtcMicroseconds > 0);
        }
        Assert.AreEqual(count, seen.Count);
        using var cancel = new CancellationTokenSource();
        await using var reader = repository.SearchManyAsync(row => row.Score >= 0, cancel.Token).GetAsyncEnumerator();
        Assert.IsTrue(await reader.MoveNextAsync());
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await reader.MoveNextAsync());
        GC.KeepAlive(actual);
    }
}
