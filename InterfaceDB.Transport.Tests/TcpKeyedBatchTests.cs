// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    [DataRow(31, true)]
    [DataRow(32, true)]
    [DataRow(32, false)]
    public async Task Keyed_RefreshBatchesAcrossTheClockThresholdWithinNegotiatedAuthority(int changed, bool batch)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(storage);
        await using var host = await Host(adapter);
        var options = KeyedOptions(host, false);
        if (!batch) options = options with { Connection = options.Connection with
            { RequiredCapabilities = EncodedStoreCapabilities.All & ~EncodedStoreCapabilities.GetMany } };
        await using var reader = new TcpRepository<IRemotePerson>(options);
        await using var writer = Client(host, "parent-a");
        var all = new List<IRemotePerson>();
        foreach (var part in Enumerable.Range(0, 192).Chunk(48))
            all.AddRange(await writer.SaveManyAsync(part.Select(i => new RemotePerson { Name = "old", Score = i })));
        await reader.InitializeAsync();
        foreach (var item in all.Take(changed)) item.Name = "new";
        await writer.SaveManyAsync(all.Take(changed));
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        await reader.SaveAsync(new RemotePerson { Name = "another" });
        Assert.AreEqual(1, calls.Count(x => x.Command == EncodedStoreCommand.Changes));
        if (batch)
        {
            Assert.IsFalse(calls.Any(x => x.Command == EncodedStoreCommand.Enumerate));
            var keys = calls.Single(x => x.Command == EncodedStoreCommand.GetMany).Keys!;
            Assert.AreEqual(changed, keys.Length);
            Assert.IsFalse(keys.Any(k => k.EndsWith(RepositoryRevisionStore.ClockKey, StringComparison.Ordinal)));
        }
        else
        {
            Assert.IsFalse(calls.Any(x => x.Command == EncodedStoreCommand.GetMany));
            Assert.IsTrue(calls.Any(x => x.Command == EncodedStoreCommand.Enumerate));
        }
        Assert.AreEqual("new", (await reader.QueryFirstByStorageKeyAsync(all[0].Envelope!.EnvelopeCacheKey))!.Name);
        await writer.DeleteAsync(all[3]);
        await writer.DeleteAsync(all[4]);
        Assert.IsNull(await reader.QueryFirstByStorageKeyAsync(all[3].Envelope!.EnvelopeCacheKey));
        Assert.AreEqual(191, (await reader.QueryManyAsync(_ => true).ToListAsync()).Count);
    }

    [TestMethod]
    [DataRow(EncodedStoreCapabilities.GetMany)]
    [DataRow(EncodedStoreCapabilities.Read)]
    public async Task Keyed_RechecksEachPermissionAtDispatchAndBeforeReturningTheBatch(EncodedStoreCapabilities revoked)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(storage);
        var baseline = HostOptions(adapter);
        var allowed = true;
        await using var host = await TcpStoreHost.StartAsync(baseline with
        {
            AuthorizeIdentity = (actor, alias, operations) => baseline.AuthorizeIdentity!(actor, alias, operations)
                && (operations != revoked || Volatile.Read(ref allowed))
        });
        await using var db = Client(host, "parent-a");
        var id = (await db.SaveAsync(new RemotePerson { Name = "protected" })).Envelope!.EnvelopeCacheKey;
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = request =>
        {
            calls.Enqueue(request);
            if (request.Command == EncodedStoreCommand.GetMany) Volatile.Write(ref allowed, false);
        };
        await Rejected(RemoteErrorCode.Unauthorized, async () => await db.GetByRecordIdAsync(id));
        Assert.AreEqual(1, calls.Count(c => c.Command == EncodedStoreCommand.GetMany));
        Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Get));
        calls.Clear();
        // If batch authority is absent at admission the ordinary point path is still available.
        // A point-read denial never turns into a successful bulk read.
        if (revoked == EncodedStoreCapabilities.Read)
            await Rejected(RemoteErrorCode.Unauthorized, async () => await db.GetByRecordIdAsync(id));
        else
        {
            Assert.AreEqual("protected", (await db.GetByRecordIdAsync(id))!.Name);
            Assert.AreEqual(2, calls.Count(c => c.Command == EncodedStoreCommand.Get));
        }
        Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.GetMany));
    }

    [TestMethod]
    public async Task Keyed_GrownRecordsSplitAtTheFrameLimitAndKeepTheConflictCheck()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        await using var host = await Host(adapter);
        await using var writer = Client(host, "parent-a");
        var rows = await writer.SaveManyAsync(Enumerable.Range(0, 4)
            .Select(i => new RemotePerson { Name = "small", Score = i }));
        var options = KeyedOptions(host, false);
        await using var reader = new TcpRepository<IRemotePerson>(options with { Connection = options.Connection with
            { Limits = new() { MaximumFrameBytes = 16384, MaximumPayloadBytes = 8192 } } });
        await reader.InitializeAsync();
        var key = rows[0].Envelope!.EnvelopeCacheKey;
        var stale = await reader.GetByRecordIdAsync(key);
        Assert.IsNotNull(stale);
        foreach (var row in rows) row.Name = new string('b', 5000);
        await writer.SaveManyAsync(rows);
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        Assert.AreEqual(5000, (await reader.QueryFirstByStorageKeyAsync(key))!.Name.Length);
        Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
        CollectionAssert.AreEqual(new[] { 4, 2, 2 }, calls.Where(c => c.Command == EncodedStoreCommand.GetMany)
            .Select(c => c.Keys!.Length).ToArray());
        stale.Name = "conflict";
        await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(
            async () => await reader.SaveAsync(stale));
        Assert.AreEqual(5000, (await writer.GetByRecordIdAsync(key))!.Name.Length);
    }

    [TestMethod]
    public async Task Keyed_ClockAndRecordCanBeReturnedInEitherOrder()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new SearchBatchStore(storage);
        await using var host = await Host(adapter);
        await using var db = Client(host, "parent-a");
        var row = await db.SaveAsync(new RemotePerson { Name = "reordered" });
        var actual = await db.GetByRecordIdAsync(row.Envelope!.EnvelopeCacheKey);
        Assert.AreEqual("reordered", actual!.Name);
        Assert.AreEqual(row.Envelope.RevisionTimestampUtcMicroseconds, actual.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.IsNull(await db.GetByRecordIdAsync("absent-0"));
    }

    private sealed class PageTelemetry : IDatabaseTelemetry
    {
        public bool IsEnabled => true;
        public int Queries;
        public int Releases;
        public void AdjustGauge(DatabaseGauge gauge, long delta) { }
        public void TryRecord(in DatabaseObservation observation)
        {
            if (observation.Component != DatabaseComponent.TcpClient) return;
            if (observation.Operation == DatabaseOperation.Query) Interlocked.Increment(ref Queries);
            if (observation.Operation == DatabaseOperation.Disconnect) Interlocked.Increment(ref Releases);
        }
    }

    [TestMethod]
    [DataRow(256, 1024, 3)]
    [DataRow(1024, 512, 2)]
    [DataRow(1024, 1024, 1)]
    public async Task ServerSearch_UsesSmallerNegotiatedPageForRangesAndSnapshots(int server, int client, int pages)
    {
        var limits = new TransportLimits { MaximumPageItems = server, MaximumBatchItems = 1024 };
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root, limits);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
            { Limits = limits, Stores = [SearchRegistration(store)] });
        var setup = Options(host, Token("alice"));
        var probe = new PageTelemetry();
        await using var db = new TcpRepository<IRemotePerson>(setup with { Connection = setup.Connection with
            { Limits = limits with { MaximumPageItems = client }, Telemetry = probe } });
        var expected = Enumerable.Range(0, 600).ToArray();
        await db.SaveManyAsync(expected.Select(i => new RemotePerson { Name = "test", Score = i }));
        probe.Queries = probe.Releases = 0;
        var found = await db.SearchManyAsync(x => x.Score >= 0).ToListAsync();
        CollectionAssert.AreEquivalent(expected, found.Select(r => r.Score).ToArray());
        Assert.AreEqual(pages, probe.Queries);
        Assert.AreEqual(1, probe.Releases);
        probe.Queries = 0;
        var rows = await db.QueryManyAsync(_ => true).ToListAsync();
        CollectionAssert.AreEquivalent(expected, rows.Select(r => r.Score).ToArray());
        Assert.AreEqual(pages, probe.Queries);
        probe.Queries = 0;
        Assert.IsNotNull(await db.SearchFirstAsync(x => x.Score >= 0));
        Assert.AreEqual(1, probe.Queries);
    }
}
