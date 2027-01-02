// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Serialization.Protobuf;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod, DoNotParallelize]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit)]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog)]
    public Task BatchMutationReads_SegmentCoreLargeEdit(SegmentCoreTransactionProtocol protocol)
        => VerifyLargeEditAsync("SegmentCore", async limits =>
            await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root, limits, transactionProtocol: protocol));

    [TestMethod, DoNotParallelize]
    [DataRow(AtlasCoreTransactionProtocol.ParticipantCommitJournal)]
    [DataRow(AtlasCoreTransactionProtocol.MutationWriteAheadLog)]
    public Task BatchMutationReads_AtlasLargeEdit(AtlasCoreTransactionProtocol protocol)
        => VerifyLargeEditAsync("Atlas", async limits =>
            await JournaledEncodedEnvelopeStore<AtlasCoreRecord, AtlasCoreCheckpointResult>.OpenAsync(
                new AtlasCoreJournalFactory(), _root, new AtlasCoreOptions { TransactionProtocol = protocol }, limits));

    private async Task VerifyLargeEditAsync(string engine, Func<TransportLimits, ValueTask<IEncodedEnvelopeStore>> open)
    {
        const int count = 1_000;
        var limits = new TransportLimits { MaximumBatchItems = 1024, MaximumPageItems = 1024 };
        var manifest = Manifest() with { StorageEngine = engine };
        var expected = new Dictionary<string, (int Score, long Revision)>(StringComparer.Ordinal);
        await using (var store = await open(limits))
        {
            var adapter = new RecordTestStore(store);
            await using var host = await TcpStoreHost.StartAsync(HostOptions(adapter) with
            {
                Limits = limits, Stores = [new("people", manifest, adapter)]
            });
            var options = Options(host, Token("alice"));
            await using var db = new TcpRepository<IRemotePerson>(options with
            {
                BatchMutationReads = true, Connection = options.Connection with { Limits = limits, Manifest = manifest }
            });
            var rows = await db.SaveManyAsync(Enumerable.Range(0, count).Select(i =>
                new RemotePerson { Name = "row-" + i, Score = i }));
            await db.InitializeAsync();
            var ids = rows.Select(r => r.Envelope!.EnvelopeCacheKey).ToArray();
            var prior = rows.Select(r => r.Envelope!.RevisionTimestampUtcMicroseconds).ToArray();
            var calls = new ConcurrentQueue<EncodedStoreRequest>();
            adapter.Completed = calls.Enqueue;
            foreach (var row in rows) row.Score += count;
            var result = await db.SaveManyAsync(rows);
            adapter.Completed = null;

            // The conservative key + payload cost crosses 1 MiB even though the
            // request and final atomic write both fit a single transport frame.
            var groups = calls.Where(r => r.Command == EncodedStoreCommand.GetMany).Select(r => r.Keys!).ToArray();
            Assert.HasCount(2, groups);
            Assert.IsFalse(calls.Any(r => r.Command == EncodedStoreCommand.Get
                && !r.Key!.EndsWith(RepositoryRevisionStore.ClockKey, StringComparison.Ordinal)));
            Assert.AreEqual(1, calls.Count(r => r.Command == EncodedStoreCommand.ApplyBatch));
            var readKeys = groups.SelectMany(g => g).ToArray();
            Assert.HasCount(count, readKeys);
            Assert.HasCount(count, result);
            for (int i = 0; i < count; i++)
            {
                Assert.IsTrue(readKeys[i].EndsWith(ids[i], StringComparison.Ordinal));
                Assert.AreEqual(ids[i], result[i].Envelope!.EnvelopeCacheKey);
                Assert.IsTrue(result[i].Envelope!.RevisionTimestampUtcMicroseconds > prior[i]);
                expected.Add(ids[i], (i + count, result[i].Envelope!.RevisionTimestampUtcMicroseconds));
            }
        }
        await using var reopened = await open(limits);
        await using var restarted = await TcpStoreHost.StartAsync(HostOptions(reopened) with
        {
            Limits = limits, Stores = [new("people", manifest, reopened)]
        });
        var read = Options(restarted, Token("alice"));
        await using var peer = new TcpRepository<IRemotePerson>(read with
        {
            Connection = read.Connection with { Limits = limits, Manifest = manifest }
        });
        await foreach (var record in peer.QueryManyAsync(_ => true))
        {
            Assert.IsTrue(expected.Remove(record.Envelope!.EnvelopeCacheKey, out var saved));
            Assert.AreEqual(saved.Score, record.Score);
            Assert.AreEqual("row-" + (saved.Score - count), record.Name);
            Assert.AreEqual(saved.Revision, record.Envelope.RevisionTimestampUtcMicroseconds);
        }
        Assert.IsEmpty(expected);
    }

    [TestMethod]
    public async Task BatchMutationReads_DuplicateAcrossWindowsOrNewKeyKeepsOrdinaryPath()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        await using var host = await Host(adapter);
        var options = Options(host, Token("alice")) with { BatchMutationReads = true };
        await using var db = new TcpRepository<IRemotePerson>(options);
        var rows = await db.SaveManyAsync(Enumerable.Range(0, 5).Select(i =>
            new RemotePerson { Name = i == 2 ? new string('x', 4400) : "original", Score = i }));
        await db.InitializeAsync();
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        foreach (var row in rows) row.Score += 10;
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await db.SaveManyAsync([.. rows, rows[0]]));
        Assert.IsFalse(calls.Any(r => r.Command is EncodedStoreCommand.GetMany or EncodedStoreCommand.ApplyBatch));
        calls.Clear();
        var result = await db.SaveManyAsync([.. rows, new RemotePerson { Name = "new", Score = 15 }]);
        adapter.Completed = null;
        Assert.IsFalse(calls.Any(r => r.Command == EncodedStoreCommand.GetMany));
        Assert.AreEqual(1, calls.Count(r => r.Command == EncodedStoreCommand.ApplyBatch));
        Assert.HasCount(6, result);
        CollectionAssert.AreEqual(Enumerable.Range(10, 6).ToArray(), result.Select(r => r.Score).ToArray());
    }

    [TestMethod]
    public async Task BatchMutationReads_CancelDuringSecondWindowDoesNotPublishEarlierEdits()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        await using var host = await Host(adapter);
        var options = Options(host, Token("alice")) with { BatchMutationReads = true };
        await using var db = new TcpRepository<IRemotePerson>(options);
        var rows = await db.SaveManyAsync(Enumerable.Range(0, 5).Select(i =>
            new RemotePerson { Name = i == 2 ? new string('x', 4400) : "original", Score = i }));
        await db.InitializeAsync();
        var revisions = rows.Select(r => r.Envelope!.RevisionTimestampUtcMicroseconds).ToArray();
        foreach (var row in rows) row.Score += 20;
        int reads = 0, commits = 0;
        using var stop = new CancellationTokenSource();
        adapter.Completed = request =>
        {
            if (request.Command == EncodedStoreCommand.GetMany && Interlocked.Increment(ref reads) == 2)
                stop.Cancel();
            if (request.Command == EncodedStoreCommand.ApplyBatch) Interlocked.Increment(ref commits);
        };
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await db.SaveManyAsync(rows, stop.Token));
        adapter.Completed = null;
        Assert.AreEqual(2, reads);
        Assert.AreEqual(0, commits);
        CollectionAssert.AreEqual(revisions, rows.Select(r => r.Envelope!.RevisionTimestampUtcMicroseconds).ToArray());
        await using var peer = new TcpRepository<IRemotePerson>(options);
        var unchanged = (await peer.QueryManyAsync(_ => true).ToListAsync()).OrderBy(r => r.Score).ToArray();
        CollectionAssert.AreEqual(Enumerable.Range(0, 5).ToArray(), unchanged.Select(r => r.Score).ToArray());
        CollectionAssert.AreEqual(revisions, unchanged.Select(r => r.Envelope!.RevisionTimestampUtcMicroseconds).ToArray());
        var saved = await db.SaveManyAsync(rows);
        CollectionAssert.AreEqual(Enumerable.Range(20, 5).ToArray(), saved.Select(r => r.Score).ToArray());
    }

    [TestMethod]
    [DataRow("ssslsss", "3,1,3")]
    [DataRow("lsslssls", "1,2,1,2,1,1")]
    [DataRow("slssll", "1,1,2,1,1")]
    public async Task BatchMutationReads_LargeRecordsStayIndividualBetweenGroups(string shape, string expected)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        await using var host = await Host(adapter);
        var options = Options(host, Token("alice")) with { BatchMutationReads = true };
        await using var db = new TcpRepository<IRemotePerson>(options);
        var rows = await db.SaveManyAsync(shape.Select((size, i) =>
            new RemotePerson { Name = size == 'l' ? new string('x', 4400) : "small", Score = i }));
        await db.InitializeAsync();
        var ids = rows.Select(r => r.Envelope!.EnvelopeCacheKey).ToArray();
        var revisions = rows.Select(r => r.Envelope!.RevisionTimestampUtcMicroseconds).ToArray();
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        foreach (var row in rows) row.Score += 10;
        var saved = await db.SaveManyAsync(rows);
        adapter.Completed = null;
        var reads = calls.Where(r => r.Command == EncodedStoreCommand.GetMany ||
            r.Command == EncodedStoreCommand.Get && !r.Key!.EndsWith(RepositoryRevisionStore.ClockKey, StringComparison.Ordinal))
            .Select(r => r.Keys ?? [r.Key!]).ToArray();
        Assert.AreEqual(expected, string.Join(",", reads.Select(r => r.Length)));
        Assert.AreEqual(1, calls.Count(r => r.Command == EncodedStoreCommand.ApplyBatch));
        var keys = reads.SelectMany(r => r).ToArray();
        Assert.HasCount(ids.Length, keys);
        await using var peer = new TcpRepository<IRemotePerson>(options);
        await using var bob = Client(host, "bob");
        for (int i = 0; i < ids.Length; i++)
        {
            Assert.IsTrue(keys[i].EndsWith(ids[i], StringComparison.Ordinal));
            Assert.AreEqual(ids[i], saved[i].Envelope!.EnvelopeCacheKey);
            Assert.IsTrue(saved[i].Envelope!.RevisionTimestampUtcMicroseconds > revisions[i]);
            var current = await peer.GetByRecordIdAsync(ids[i]);
            Assert.AreEqual(i + 10, current!.Score);
            Assert.AreEqual(rows[i].Name, current.Name);
            Assert.IsNull(await bob.GetByRecordIdAsync(ids[i]));
        }
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(false, true)]
    public async Task BatchMutationReads_SmallFrameChecksSeveralWindowsBeforeOneCommit(bool refuseLast, bool protobuf)
    {
        var limits = new TransportLimits { MaximumFrameBytes = 16384, MaximumPayloadBytes = 8192, MaximumKeyBytes = 4096 };
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root, limits);
        var adapter = new ChangeOrderStore(store);
        var manifest = protobuf ? Manifest() with { EnvelopeFormat = ProtobufObjectSerializer<IRemotePerson>.EnvelopeFormat }
            : Manifest();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(adapter) with
        {
            Limits = limits, Stores = [new("people", manifest, adapter)]
        });
        var options = protobuf ? WithSerializer(host, CreateProtobufSerializer(stableIndexes: true), manifest)
            : Options(host, Token("alice"));
        // A 16 KiB frame with a 4 KiB reserved key size admits two prior records per read.
        await using var db = new TcpRepository<IRemotePerson>(options with
        {
            BatchMutationReads = true, Connection = options.Connection with { Limits = limits }
        });
        var rows = await db.SaveManyAsync(Enumerable.Range(0, 6).Select(i =>
            new RemotePerson { Name = "old", Score = i }));
        await db.InitializeAsync();
        var revisions = rows.Select(r => r.Envelope!.RevisionTimestampUtcMicroseconds).ToArray();
        foreach (var row in rows) row.Name = "edited";
        adapter.Groups.Clear();
        adapter.Reverse = true;
        adapter.DenySecondHalf = refuseLast;
        if (refuseLast)
        {
            var failure = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await db.SaveManyAsync(rows));
            Assert.AreEqual(RemoteErrorCode.Unauthorized, failure.Code);
            CollectionAssert.AreEqual(new[] { 2, 2, 2 }, adapter.Groups.ToArray());
            CollectionAssert.AreEqual(revisions, rows.Select(r => r.Envelope!.RevisionTimestampUtcMicroseconds).ToArray());
            adapter.DenySecondHalf = false;
            await using var peer = new TcpRepository<IRemotePerson>(options);
            var unchanged = (await peer.QueryManyAsync(_ => true).ToListAsync()).OrderBy(r => r.Score).ToArray();
            CollectionAssert.AreEqual(revisions, unchanged.Select(r => r.Envelope!.RevisionTimestampUtcMicroseconds).ToArray());
            Assert.IsTrue(unchanged.All(r => r.Name == "old"));
            await db.InitializeAsync();
            adapter.Groups.Clear();
        }
        var saved = await db.SaveManyAsync(rows);
        if (!refuseLast) CollectionAssert.AreEqual(new[] { 2, 2, 2 }, adapter.Groups.ToArray());
        Assert.HasCount(6, saved);
        for (int i = 0; i < saved.Count; i++)
        {
            Assert.AreEqual("edited", saved[i].Name);
            Assert.AreEqual(i, saved[i].Score);
            Assert.IsTrue(saved[i].Envelope!.RevisionTimestampUtcMicroseconds > revisions[i]);
        }
    }
}
