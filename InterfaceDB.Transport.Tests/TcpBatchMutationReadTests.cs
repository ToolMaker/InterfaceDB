// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task BatchMutationReads_MultipleChangesPreserveEveryEditAndDeletion(bool enabled)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        await using var host = await Host(adapter);
        var options = Options(host, Token("alice")) with { BatchMutationReads = enabled };
        await using var db = new TcpRepository<IRemotePerson>(options);
        var rows = await db.SaveManyAsync(Enumerable.Range(0, 4).Select(i =>
            new RemotePerson { Name = "row-" + i, Score = i }));
        await db.InitializeAsync();
        var keys = rows.Select(x => x.Envelope!.EnvelopeCacheKey).ToArray();
        await using var peer = new TcpRepository<IRemotePerson>(options);
        var edits = (await peer.QueryManyAsync(_ => true).ToListAsync()).OrderBy(x => x.Score).ToArray();
        edits[1].Name = "peer-one";
        edits[2].Name = "peer-two";
        await peer.SaveManyAsync([edits[1], edits[2]]);
        Assert.IsTrue(await peer.DeleteAsync(edits[3]));

        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        rows[0].Name = "mine";
        await db.SaveAsync(rows[0]);
        adapter.Completed = null;
        var batches = calls.Where(r => r.Command == EncodedStoreCommand.GetMany).ToArray();
        Assert.AreEqual(enabled ? 2 : 1, batches.Length);
        if (enabled)
        {
            Assert.HasCount(2, batches[0].Keys!);
            Assert.IsTrue(batches[0].Keys![0].EndsWith(RepositoryRevisionStore.ClockKey, StringComparison.Ordinal));
            Assert.IsTrue(batches[0].Keys![1].EndsWith(keys[0], StringComparison.Ordinal));
        }
        var delta = batches[^1].Keys!;
        Assert.HasCount(3, delta);
        foreach (var key in keys.Skip(1))
            Assert.IsTrue(delta.Any(item => item.EndsWith(key, StringComparison.Ordinal)));
        Assert.AreEqual(enabled ? 0 : 1, calls.Count(r => r.Command == EncodedStoreCommand.Get
            && r.Key!.EndsWith(keys[0], StringComparison.Ordinal)));
        Assert.AreEqual(1, calls.Count(r => r.Command == EncodedStoreCommand.ApplyBatch));
        foreach (var i in new[] { 1, 2 })
        {
            var current = await db.QueryFirstByStorageKeyAsync(keys[i]);
            Assert.AreEqual(edits[i].Name, current!.Name);
            await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(async () => await db.SaveAsync(rows[i]));
        }
        Assert.IsNull(await db.QueryFirstByStorageKeyAsync(keys[3]));
        Assert.AreEqual("mine", (await peer.GetByRecordIdAsync(keys[0]))!.Name);
    }

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(2, false)]
    [DataRow(1, true)]
    public async Task BatchMutationReads_MultipleChangesRespectSplitRefusalAndOrdering(int maximum, bool deny)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new ChangeOrderStore(storage);
        await using var host = await Host(adapter);
        var options = Options(host, Token("alice")) with { BatchMutationReads = true };
        await using var db = new TcpRepository<IRemotePerson>(options);
        var rows = await db.SaveManyAsync(Enumerable.Range(0, 3).Select(i => new RemotePerson { Name = "old", Score = i }));
        await db.InitializeAsync();
        await using var peer = new TcpRepository<IRemotePerson>(options);
        var edits = (await peer.QueryManyAsync(_ => true).ToListAsync()).OrderBy(r => r.Score).Take(2).ToArray();
        foreach (var edit in edits) edit.Name = "peer";
        await peer.SaveManyAsync(edits);
        adapter.Groups.Clear();
        adapter.Maximum = maximum;
        adapter.Reverse = true;
        adapter.DenySecondHalf = deny;
        rows[2].Name = "mine";
        if (deny)
        {
            var failure = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await db.SaveAsync(rows[2]));
            Assert.AreEqual(RemoteErrorCode.Unauthorized, failure.Code);
            CollectionAssert.AreEqual(new[] { 2, 1, 1 }, adapter.Groups.ToArray());
        }
        else
        {
            await db.SaveAsync(rows[2]);
            CollectionAssert.AreEqual(maximum == 1 ? new[] { 2, 1, 1, 2, 1, 1 } : new[] { 2, 2 }, adapter.Groups.ToArray());
        }
        adapter.DenySecondHalf = false;
        var current = (await peer.QueryManyAsync(_ => true).ToListAsync()).OrderBy(r => r.Score).ToArray();
        CollectionAssert.AreEqual(new[] { "peer", "peer", deny ? "old" : "mine" }, current.Select(r => r.Name).ToArray());
        await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(async () => await db.SaveAsync(rows[0]));
    }

    [TestMethod]
    public async Task BatchMutationReads_RejectMissingRecordAndRetryWithReorderedReply()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new SearchBatchStore(store);
        await using var host = await Host(adapter);
        var options = Options(host, Token("alice")) with { BatchMutationReads = true };
        await using var db = new TcpRepository<IRemotePerson>(options);
        var rows = await db.SaveManyAsync(Enumerable.Range(0, 4).Select(i =>
            new RemotePerson { Name = "original", Score = i }));
        await db.InitializeAsync();
        var ids = rows.Select(r => r.Envelope!.EnvelopeCacheKey).ToArray();
        foreach (var row in rows) row.Name = "edited-" + row.Score;
        adapter.Drop = true;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await db.SaveManyAsync(rows));
        adapter.Drop = false;
        await using var reader = Client(host, "alice");
        foreach (string id in ids) Assert.AreEqual("original", (await reader.GetByRecordIdAsync(id))!.Name);
        await db.InitializeAsync();
        var saved = await db.SaveManyAsync(rows);
        for (int i = 0; i < rows.Count; i++)
        {
            Assert.AreEqual(ids[i], saved[i].Envelope!.EnvelopeCacheKey);
            Assert.AreEqual("edited-" + i, (await reader.GetByRecordIdAsync(ids[i]))!.Name);
        }
    }

    [TestMethod]
    public async Task BatchMutationReads_ChangedSizeInSplitReadDropsMetadataAndRejectsEntireEdit()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new ChangeOrderStore(storage);
        await using var host = await Host(adapter);
        var options = Options(host, Token("alice")) with { BatchMutationReads = true };
        await using var db = new TcpRepository<IRemotePerson>(options);
        var rows = await db.SaveManyAsync(Enumerable.Range(0, 8)
            .Select(i => new RemotePerson { Name = "before", Score = i }));
        await db.InitializeAsync();
        foreach (var item in rows) item.Name = "after";
        adapter.Groups.Clear();
        adapter.Maximum = 4;
        adapter.ResizeLast = true;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await db.SaveManyAsync(rows));
        CollectionAssert.AreEqual(new[] { 8, 4 }, adapter.Groups.ToArray());
        adapter.ResizeLast = false;
        await using var reader = Client(host, "alice");
        var original = await reader.QueryManyAsync(_ => true).ToListAsync();
        Assert.AreEqual(8, original.Count);
        Assert.IsTrue(original.All(r => r.Name == "before"));
        int pages = adapter.Enumerations;
        await db.SaveManyAsync(rows);
        Assert.IsTrue(adapter.Enumerations > pages);
        Assert.IsTrue((await reader.QueryManyAsync(_ => true).ToListAsync()).All(r => r.Name == "after"));
    }

    [TestMethod]
    public async Task BatchMutationReads_RevokedReadDoesNotRetryAsIndividualGetsOrCommit()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        var baseline = HostOptions(adapter);
        var allowed = true;
        await using var host = await TcpStoreHost.StartAsync(baseline with
        {
            AuthorizeIdentity = (actor, alias, operations) => baseline.AuthorizeIdentity!(actor, alias, operations)
                && (operations != EncodedStoreCapabilities.GetMany || Volatile.Read(ref allowed))
        });
        await using var db = new TcpRepository<IRemotePerson>(Options(host, Token("alice")) with
            { BatchMutationReads = true });
        var items = await db.SaveManyAsync(Enumerable.Range(0, 5).Select(i =>
            new RemotePerson { Name = "before", Score = i }));
        await db.InitializeAsync();
        foreach (var item in items) item.Name = "never";
        var trace = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = request =>
        {
            trace.Enqueue(request);
            if (request.Command == EncodedStoreCommand.GetMany) Volatile.Write(ref allowed, false);
        };
        await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await db.SaveManyAsync(items));
        Assert.AreEqual(1, trace.Count(c => c.Command == EncodedStoreCommand.GetMany));
        Assert.IsFalse(trace.Any(c => c.Command == EncodedStoreCommand.ApplyBatch));
        Assert.IsFalse(trace.Any(c => c.Command == EncodedStoreCommand.Get
            && !c.Key!.EndsWith(RepositoryRevisionStore.ClockKey, StringComparison.Ordinal)));
        adapter.Completed = null;
        Volatile.Write(ref allowed, true);
        await using var reader = Client(host, "alice");
        foreach (var row in items)
            Assert.AreEqual("before", (await reader.GetByRecordIdAsync(row.Envelope!.EnvelopeCacheKey))!.Name);
    }

    [TestMethod]
    [DataRow(true, true, false)]
    [DataRow(false, true, false)]
    [DataRow(true, false, false)]
    [DataRow(true, true, true)]
    public async Task BatchMutationReads_ExistingEditsShareOneReadOnlyWhenEligible(
        bool enabled, bool negotiated, bool large)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        await using var host = await Host(adapter);
        var options = Options(host, Token("alice")) with { BatchMutationReads = enabled };
        if (!negotiated) options = options with { Connection = options.Connection with
            { RequiredCapabilities = EncodedStoreCapabilities.All & ~EncodedStoreCapabilities.GetMany } };
        await using var db = new TcpRepository<IRemotePerson>(options);
        var rows = await db.SaveManyAsync(Enumerable.Range(0, 6).Select(i => new RemotePerson
            { Name = large ? new string('x', 4400) : "record-" + i, Score = i }));
        await db.InitializeAsync();
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        var ids = rows.Select(r => r.Envelope!.EnvelopeCacheKey).ToArray();
        var revisions = rows.Select(r => r.Envelope!.RevisionTimestampUtcMicroseconds).ToArray();
        foreach (var item in rows) item.Score += 10;
        var result = await db.SaveManyAsync(rows);
        bool batch = enabled && negotiated && !large;
        var requests = calls.ToArray();
        var groups = requests.Where(c => c.Command == EncodedStoreCommand.GetMany).ToArray();
        Assert.AreEqual(batch ? 1 : 0, groups.Length);
        if (batch)
        {
            var requested = groups.Single().Keys!;
            Assert.AreEqual(ids.Length, requested.Length);
            foreach (string id in ids) Assert.IsTrue(requested.Any(k => k.EndsWith(id, StringComparison.Ordinal)));
        }
        Assert.AreEqual(batch ? 0 : ids.Length, requests.Count(r => r.Command == EncodedStoreCommand.Get
            && ids.Any(id => r.Key!.EndsWith(id, StringComparison.Ordinal))));
        Assert.AreEqual(1, requests.Count(r => r.Command == EncodedStoreCommand.ApplyBatch));
        await using var other = new TcpRepository<IRemotePerson>(options);
        await using var bob = Client(host, "bob");
        for (int i = 0; i < ids.Length; i++)
        {
            Assert.AreEqual(ids[i], result[i].Envelope!.EnvelopeCacheKey);
            Assert.IsTrue(result[i].Envelope!.RevisionTimestampUtcMicroseconds > revisions[i]);
            Assert.AreEqual(i + 10, (await other.GetByRecordIdAsync(ids[i]))!.Score);
            Assert.IsNull(await bob.GetByRecordIdAsync(ids[i]));
        }
    }

    [TestMethod]
    public async Task BatchMutationReads_SkipFreshChangesAndRejectTheWholeBatchOnALateConflict()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        await using var host = await Host(adapter);
        var options = Options(host, Token("alice")) with { BatchMutationReads = true };
        await using var db = new TcpRepository<IRemotePerson>(options);
        await using var concurrent = new TcpRepository<IRemotePerson>(options);
        var rows = await db.SaveManyAsync(Enumerable.Range(0, 4).Select(i =>
            new RemotePerson { Name = "v1", Score = i }));
        await db.InitializeAsync();
        var ids = rows.Select(r => r.Envelope!.EnvelopeCacheKey).ToArray();
        var latest = (await concurrent.GetByRecordIdAsync(ids[^1]))!;
        latest.Name = "concurrent";
        await concurrent.SaveAsync(latest);
        foreach (var item in rows) item.Name = "attempt";
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        var rejected = await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(
            async () => await db.SaveManyAsync(rows));
        var observed = calls.ToArray();
        Assert.IsFalse(observed.Any(c => c.Command == EncodedStoreCommand.ApplyBatch));
        Assert.AreEqual(1, observed.Count(c => c.Command == EncodedStoreCommand.GetMany
            && c.Keys!.Length == 3 && !c.Keys.Any(k => k.EndsWith(ids[^1], StringComparison.Ordinal))));
        Assert.AreEqual("concurrent", (await rejected.ReadCurrentAsync())!.Name);
        foreach (var id in ids[..^1]) Assert.AreEqual("v1", (await concurrent.GetByRecordIdAsync(id))!.Name);
        var recovered = await db.GetByRecordIdAsync(ids[^1]);
        Assert.AreEqual("concurrent", recovered!.Name);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task BatchMutationReads_ExistingKeySharesScopeRefreshAndKeepsConflictProtection(bool enabled)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        await using var host = await Host(adapter);
        var options = Options(host, Token("alice")) with { BatchMutationReads = enabled };
        await using var db = new TcpRepository<IRemotePerson>(options);
        var rows = await db.SaveManyAsync(Enumerable.Range(0, 5).Select(i => new RemotePerson { Name = "row" + i }));
        await db.InitializeAsync();
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        Assert.IsTrue(await db.ExistsAsync(rows[0]));
        AssertRead(rows[0].Envelope!.EnvelopeCacheKey, 2);
        calls.Clear();
        // Both saves must actually change the directory for the next refresh.
        rows[0].Score = 100;
        var first = await db.SaveAsync(rows[0]);
        AssertRead(rows[0].Envelope!.EnvelopeCacheKey, 2);
        calls.Clear();
        rows[1].Score = 101;
        var second = await db.SaveAsync(rows[1]);
        AssertRead(rows[1].Envelope!.EnvelopeCacheKey, 3);
        calls.Clear();
        Assert.IsTrue(await db.DeleteAsync(first));
        AssertRead(first.Envelope!.EnvelopeCacheKey, 3);
        Assert.IsFalse(await db.ExistsAsync(first));
        await using var other = new TcpRepository<IRemotePerson>(options);
        var latest = await other.GetByRecordIdAsync(second.Envelope!.EnvelopeCacheKey);
        latest!.Name = "newer";
        latest = await other.SaveAsync(latest);
        var conflict = await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(async () => await db.SaveAsync(second));
        Assert.AreEqual(latest.Envelope!.RevisionTimestampUtcMicroseconds, conflict.CurrentRevision);
        Assert.AreEqual("newer", (await conflict.ReadCurrentAsync())!.Name);
        await using var bob = new TcpRepository<IRemotePerson>(Options(host, Token("bob")) with { BatchMutationReads = true });
        Assert.IsNull(await bob.GetByRecordIdAsync(latest.Envelope.EnvelopeCacheKey));

        void AssertRead(string target, int width)
        {
            var commands = calls.ToArray();
            var targetGets = commands.Count(x => x.Command == EncodedStoreCommand.Get && x.Key!.EndsWith(target, StringComparison.Ordinal));
            Assert.AreEqual(enabled ? 0 : 1, targetGets);
            if (!enabled) return;
            var keys = commands.Single(c => c.Command == EncodedStoreCommand.GetMany).Keys!;
            Assert.AreEqual(width, keys.Length);
            Assert.IsTrue(keys[0].EndsWith(RepositoryRevisionStore.ClockKey, StringComparison.Ordinal));
            Assert.IsTrue(keys[^1].EndsWith(target, StringComparison.Ordinal));
        }
    }
}
