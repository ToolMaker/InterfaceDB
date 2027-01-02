// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Repositories;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

[TestClass]
public sealed class TitanWindowTests
{
    [TestMethod]
    public async Task WindowPreflightsAllKeysAndCopiesEveryOccurrence()
    {
        using var root = new ScratchDirectory();
        var config = new BlockStoreOptions { BlockSize = 4096, MaximumParallelReads = 1 };
        await using var store = await new BlockStoreFactory().OpenAsync(root.Path, config);
        var reader = (IOrderedJournalWindow<BlockRecord>)store;
        var large = Enumerable.Range(0, 9027).Select(i => (byte)i).ToArray();
        const string key = "élève";
        await using (var batch = await store.BeginBatchAsync())
        {
            await batch.SaveAsync("b", new byte[] { 12 });
            await batch.SaveAsync(key, large);
            await batch.CommitAsync();
        }

        string[] keys = [key, "b", key];
        var bytes = keys.Sum(k => 8 + Encoding.UTF8.GetByteCount(k) + (k == key ? large.Length : 1));
        var before = store.Statistics;
        Assert.IsNull(await reader.TryReadCompleteWindowAsync(keys, bytes - 1, default));
        Assert.IsNull(await reader.TryReadCompleteWindowAsync(new[] { key, "missing" }, bytes, default));
        var cancelled = new CancellationToken(canceled: true);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            reader.TryReadCompleteWindowAsync(keys, bytes, cancelled).AsTask());
        Assert.AreEqual(before.PageReads, store.Statistics.PageReads);
        Assert.AreEqual(before.CacheHits, store.Statistics.CacheHits);

        var result = await reader.TryReadCompleteWindowAsync(keys, bytes, default);
        Assert.IsNotNull(result);
        CollectionAssert.AreEqual(keys, result.Select(item => item.Key).ToArray());
        CollectionAssert.AreEqual(large, result[0].Payload);
        CollectionAssert.AreEqual(new byte[] { 12 }, result[1].Payload);
        result[0].Payload[0] ^= 1;
        CollectionAssert.AreEqual(large, result[2].Payload);
        CollectionAssert.AreEqual(large, await store.GetAsync(key));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(4096)]
    public async Task PageVisitsOverCacheBudgetDeclineBeforeReading(int cacheBytes)
    {
        using var root = new ScratchDirectory();
        var config = new BlockStoreOptions { BlockSize = 4096, CacheBytes = cacheBytes };
        await using var store = await new BlockStoreFactory().OpenAsync(root.Path, config);
        var reader = (IOrderedJournalWindow<BlockRecord>)store;
        var large = new byte[4097];
        await using (var batch = await store.BeginBatchAsync())
        {
            await batch.SaveAsync("large", large);
            await batch.CommitAsync();
        }
        var before = store.Statistics;
        Assert.IsNull(await reader.TryReadCompleteWindowAsync(new[] { "large" }, 8192, default));
        Assert.AreEqual(before.PageReads, store.Statistics.PageReads);
        Assert.AreEqual(before.CacheHits, store.Statistics.CacheHits);
        CollectionAssert.AreEqual(large, await store.GetAsync("large"));
    }

    [TestMethod]
    [DataRow(0, 16)]
    [DataRow(1048576, 15)]
    [DataRow(1048576, 16)]
    [DataRow(1048576, 64)]
    public async Task JournalPreservesOrderDetachmentAndMissesAcrossWindowBoundary(int cacheBytes, int count)
    {
        using var root = new ScratchDirectory();
        var options = new BlockStoreOptions { BlockSize = 4096, CacheBytes = cacheBytes };
        var journal = new BlockStoreFactory().Journal;
        var keys = Enumerable.Range(0, count).Select(i => $"k-{i}").ToArray();
        await using (var store = await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(journal, root.Path, options))
            await store.ApplyBatchAsync(keys.Reverse().Select(k => new EncodedMutation(k, Encoding.UTF8.GetBytes(k))).ToArray());

        await using var reopened = await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(journal, root.Path, options);
        if (count == 64)
        {
            var error = await Assert.ThrowsAsync<EncodedStoreRequestRejectedException>(() =>
                reopened.ApplyBatchAsync(Enumerable.Range(0, 65).Select(i => new EncodedMutation($"k-{i}", [0])).ToArray()).AsTask());
            Assert.AreEqual(RemoteErrorCode.LimitExceeded, error.Code);
        }
        foreach (var absent in new[] { false, true })
        {
            var request = keys.ToArray();
            request[^1] = request[0];
            if (absent) request[2] = "absent";
            var response = await reopened.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany, Keys = request });
            var records = response.Records!;
            CollectionAssert.AreEqual(request.Where(k => k != "absent").ToArray(), records.Select(r => r.Key).ToArray());
            foreach (var record in records)
                CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(record.Key), record.Payload);
            records[0].Payload[0] ^= 1;
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(request[0]), records[^1].Payload);
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(request[0]), await reopened.GetAsync(request[0]));
        }
    }
}
