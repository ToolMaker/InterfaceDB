// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    [DataRow(false, true)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task RecordBatch_ReturnsOnlyRequestedIdsInScopeAndRespectsWindows(bool projected, bool allowBatch)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        var setup = HostOptions(adapter);
        await using var host = await TcpStoreHost.StartAsync(setup with
        {
            Stores = projected ? [ProfileRegistration(adapter)] : setup.Stores,
            Limits = new() { MaximumBatchItems = 3 }
        });
        var options = KeyedOptions(host, projected);
        if (!allowBatch) options = options with { Connection = options.Connection with
            { RequiredCapabilities = EncodedStoreCapabilities.All & ~EncodedStoreCapabilities.GetMany } };
        await using var writer = new TcpRepository<IRemotePerson>(options);
        var records = new List<IRemotePerson>();
        for (var i = 0; i < 5; i++)
            records.Add(await writer.SaveAsync(new RemotePerson { Name = $"row-{i}" }));
        var ids = records.Select(r => r.Envelope!.EnvelopeCacheKey).ToArray();
        var calls = new System.Collections.Concurrent.ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        await using var services = new ServiceCollection()
            .AddTcpRepository(options with { MaximumSnapshotRecords = 4 }, "profiles").BuildServiceProvider();
        var reader = services.GetRequiredKeyedService<IRecordBatchReader<IRemotePerson>>("profiles");
        Assert.AreSame(reader, services.GetRequiredService<IRecordBatchReader<IRemotePerson>>());
        Assert.AreSame(reader, services.GetRequiredKeyedService<TcpRepository<IRemotePerson>>("profiles"));
        Assert.AreEqual(0, (await reader.GetByRecordIdsAsync([])).Count);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await reader.GetByRecordIdsAsync([ids[1], RepositoryRevisionStore.ClockKey]));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () =>
            await reader.GetByRecordIdsAsync(Enumerable.Repeat(ids[1], 1025).ToArray()));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await reader.GetByRecordIdsAsync([ids[1]], new CancellationToken(true)));
        Assert.AreEqual(0, calls.Count);
        var results = await reader.GetByRecordIdsAsync(["missing-0", ids[3], ids[0], ids[1], ids[3], "missing-0", ids[4]]);
        CollectionAssert.AreEqual(new string?[] { null, "row-3", "row-0", "row-1", "row-3", null, "row-4" },
            results.Select(item => item?.Name).ToArray());
        Assert.AreSame(results[1], results[4]);
        Assert.AreEqual(records[3].Envelope!.RevisionTimestampUtcMicroseconds,
            results[1]!.Envelope!.RevisionTimestampUtcMicroseconds);
        if (!projected && allowBatch)
        {
            var batches = calls.Where(c => c.Command == EncodedStoreCommand.GetMany).ToArray();
            Assert.AreEqual(2, batches.Length);
            Assert.AreEqual(6, batches.Sum(c => c.Keys!.Length));
            Assert.AreEqual(1, batches.SelectMany(c => c.Keys!).Count(k =>
                k.EndsWith(RepositoryRevisionStore.ClockKey, StringComparison.Ordinal)));
            Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Get));
        }
        else
        {
            Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.GetMany));
            Assert.AreEqual(1, calls.Count(c => c.Command == EncodedStoreCommand.Get &&
                c.Key!.EndsWith(ids[3], StringComparison.Ordinal)));
        }
        results[1]!.Name = "unsaved";
        var again = await reader.GetByRecordIdsAsync([ids[3], ids[3]]);
        Assert.AreSame(again[0], again[1]);
        Assert.AreEqual("row-3", again[0]!.Name);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await reader.GetByRecordIdsAsync(ids));
        await using var other = new TcpRepository<IRemotePerson>(KeyedOptions(host, projected, "parent-b"));
        Assert.IsTrue((await other.GetByRecordIdsAsync(ids)).All(r => r is null));
    }
}
