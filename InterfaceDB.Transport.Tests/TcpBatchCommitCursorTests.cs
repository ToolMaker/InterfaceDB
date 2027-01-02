// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private sealed class TestJournal(IEncodedEnvelopeStore inner, bool supports = true)
        : IEncodedEnvelopeStore, IExactBatchJournal
    {
        public bool SupportsCommitCursors => supports;
        public EncodedStoreCapabilities Capabilities => inner.Capabilities;
        internal ConcurrentQueue<EncodedStoreRequest> Calls { get; } = new();
        internal Func<BatchCommitReceipt, BatchCommitReceipt?>? Intercept { get; set; }
        public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken token = default)
        {
            var result = await inner.ExecuteAsync(request, token);
            Calls.Enqueue(request);
            if (result.CommitCursors is { } positions && Intercept is { } change)
                result = result with { CommitCursors = change(positions) };
            return result;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestMethod]
    [DataRow("on")]
    [DataRow("client-off")]
    [DataRow("server-off")]
    [DataRow("no-idle")]
    [DataRow("mismatch")]
    [DataRow("missing")]
    [DataRow("encrypted")]
    public async Task CommitCursors_OnlyMatchingAcknowledgementsAvoidFetchingOwnRows(string mode)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new TestJournal(store, mode != "server-off");
        if (mode == "mismatch") adapter.Intercept = value => value with { Before = "other" };
        if (mode == "missing") adapter.Intercept = _ => null;
        var setup = HostOptions(adapter);
        await using var host = await TcpStoreHost.StartAsync(mode == "no-idle" ? setup with { MaximumIdleConnections = 0 } : setup);
        var options = Options(host, Token("alice")) with { UseBatchCommitCursors = mode != "client-off" };
        if (mode == "encrypted") options = options with { Encryptor = new AesGcmEncryptor(new SerializerKey()) };
        await using var db = new TcpRepository<IRemotePerson>(options);
        await db.InitializeAsync();
        var first = await db.SaveManyAsync(Enumerable.Range(0, 15).Select(i => new RemotePerson { Name = "name-" + i }));
        var requested = adapter.Calls.Single(c => c.Command == EncodedStoreCommand.ApplyBatch);
        Assert.AreEqual(mode is "on" or "mismatch" or "missing", requested.CaptureCommitCursors);
        adapter.Calls.Clear();
        await db.SaveManyAsync([new RemotePerson { Name = "more1" }, new RemotePerson { Name = "more2" }]);
        var prior = first.Select(x => x.Envelope!.EnvelopeCacheKey).ToHashSet(StringComparer.Ordinal);
        var reread = adapter.Calls.Any(c => c.Command == EncodedStoreCommand.Enumerate
            || c.Command == EncodedStoreCommand.Get && prior.Contains(c.Key!)
            || c.Command == EncodedStoreCommand.GetMany && c.Keys!.Any(prior.Contains));
        Assert.AreEqual(mode != "on", reread, string.Join(",", adapter.Calls.Select(c => c.Command)));
        Assert.AreEqual(17, (await db.ReadDeltaAsync(null, [])).Records.Count);
    }

    [TestMethod]
    public async Task CommitCursors_ConflictIsolationAndIndependentReaderKeepTheirOwnCursors()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var journal = new TestJournal(store);
        await using var host = await Host(journal);
        var options = Options(host, Token("alice")) with
        {
            UseBatchCommitCursors = true, BatchMutationReads = true, UseChangeTrackingForSearches = true,
            UseServerSearch = false, StoragePolicy = new() { ObjectCacheMode = StorageObjectCacheMode.MetadataOnly }
        };
        await using var db = new TcpRepository<IRemotePerson>(options);
        await using var other = new TcpRepository<IRemotePerson>(options);
        await using var bob = new TcpRepository<IRemotePerson>(Options(host, Token("bob")) with { UseBatchCommitCursors = true });
        var first = await db.SaveManyAsync([new RemotePerson { Name = "one" }, new RemotePerson { Name = "two" }]);
        var baseline = await db.ReadDeltaAsync(null, []);
        first[0].Score = 21;
        var second = await db.SaveManyAsync([first[0], new RemotePerson { Name = "three" }]);
        var own = await db.ReadDeltaAsync(baseline.Cursor, []);
        Assert.IsFalse(own.IsSnapshot);
        Assert.AreEqual(2, own.Records.Count);
        Assert.AreEqual(21, own.Records.Single(x => x.Name == "one").Score);
        var stale = second[0];
        var key = stale.Envelope!.EnvelopeCacheKey;
        var edit = (await other.GetByRecordIdAsync(key))!;
        edit.Score = 42;
        await other.SaveManyAsync([edit, new RemotePerson { Name = "four" }]);
        Assert.IsTrue(await other.DeleteAsync(first[1]));
        await bob.SaveManyAsync([new RemotePerson { Name = "b1" }, new RemotePerson { Name = "b2" }]);
        Assert.IsNull(await bob.GetByRecordIdAsync(key));
        Assert.AreEqual(42, (await db.SearchFirstAsync(x => x.Name == "one"))!.Score);
        journal.Calls.Clear();
        var conflict = await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(async () =>
            await db.SaveManyAsync([stale, new RemotePerson { Name = "never" }]));
        Assert.AreEqual(42, (await conflict.ReadCurrentAsync())!.Score);
        Assert.IsNull(await db.SearchFirstAsync(x => x.Name == "never"));
        Assert.AreEqual(42, (await db.SearchFirstAsync(x => x.Name == "one"))!.Score);
        Assert.IsFalse(journal.Calls.Any(c => c.Command == EncodedStoreCommand.Enumerate),
            "A rejected transaction should preserve the previously certified search cursor.");
        var delta = await db.ReadDeltaAsync(own.Cursor, []);
        Assert.AreEqual(2, delta.Records.Count);
        CollectionAssert.Contains(delta.DeletedPhysicalKeys.ToArray(), first[1].Envelope!.EnvelopeCacheKey);
        CollectionAssert.AreEquivalent(new[] { "one", "three", "four" },
            (await db.ReadDeltaAsync(null, [])).Records.Select(x => x.Name).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CommitCursors_InterruptedOrInvalidAcknowledgementNeverReplays(bool malformed)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new TestJournal(store)
        {
            Intercept = value => malformed ? value with { After = value.Before } : throw new IOException("interrupted")
        };
        await using var host = await Host(adapter);
        var options = Options(host, Token("alice")) with
        {
            UseBatchCommitCursors = true, UseChangeTrackingForSearches = true, UseServerSearch = false,
            StoragePolicy = new() { ObjectCacheMode = StorageObjectCacheMode.MetadataOnly }
        };
        await using var db = new TcpRepository<IRemotePerson>(options);
        var page = new MultiIndexQuery<IRemotePerson>().Exact(x => x.Name, "a");
        Assert.IsNull(await db.SearchFirstAsync(x => x.Name == "a"));
        Assert.IsEmpty((await db.SearchIndexesAsync(page).ToGroupsAsync()).Exact);
        var rows = new[] { new RemotePerson { Name = "a" }, new RemotePerson { Name = "b" } };
        await Assert.ThrowsExactlyAsync<RemoteRepositoryCommitOutcomeUnknownException>(async () => await db.SaveManyAsync(rows));
        Assert.IsTrue(rows.All(row => row.Envelope is null));
        Assert.AreEqual(1, adapter.Calls.Count(c => c.CaptureCommitCursors));
        adapter.Calls.Clear();
        Assert.IsNotNull(await db.SearchFirstAsync(x => x.Name == "a"));
        Assert.IsTrue(adapter.Calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
        Assert.IsFalse(adapter.Calls.Any(c => c.Command == EncodedStoreCommand.ApplyBatch));
        adapter.Calls.Clear();
        Assert.AreEqual("a", (await db.SearchIndexesAsync(page).ToGroupsAsync()).Exact.Single().Entity.Name);
        Assert.IsTrue(adapter.Calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
        Assert.IsFalse(adapter.Calls.Any(c => c.Command == EncodedStoreCommand.ApplyBatch));
        await using var reader = new TcpRepository<IRemotePerson>(options);
        Assert.AreEqual(2, (await reader.ReadDeltaAsync(null, [])).Records.Count);
    }

    [TestMethod]
    [DataRow(31)]
    [DataRow(32)]
    [DataRow(48)]
    public async Task CommitCursors_RetentionAndBoundsIncludeOnlyConfirmedRows(int count)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root, retainedChangeCount: 3);
        var journal = new TestJournal(store);
        await using var host = await Host(journal);
        var options = Options(host, Token("alice")) with
        {
            UseBatchCommitCursors = true, BatchMutationReads = true,
            MaximumSnapshotRecords = count + 2, StorageIdentityFactory = new SameLogicalKey()
        };
        await using var db = new TcpRepository<IRemotePerson>(options);
        await using var other = new TcpRepository<IRemotePerson>(options);
        var saved = await db.SaveManyAsync(Enumerable.Range(0, count).Select(i => new RemotePerson { Name = i.ToString() }));
        journal.Calls.Clear();
        var more = await db.SaveManyAsync([new RemotePerson { Name = "one" }, new RemotePerson { Name = "two" }]);
        Assert.AreEqual($"order-6-{count}", more[0].Envelope!.EnvelopeCacheKey);
        Assert.IsFalse(journal.Calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await db.SaveManyAsync(
            [new RemotePerson { Name = "overflow" }, new RemotePerson { Name = "extra" }]));
        Assert.AreEqual(count + 2, (await db.QueryManyByStorageKeyAsync("order-6").ToListAsync()).Count);
        Assert.IsTrue(await other.DeleteAsync(saved[1]));
        Assert.IsTrue(await other.DeleteAsync(saved[3]));
        var current = (await other.GetByRecordIdAsync(saved[4].Envelope!.EnvelopeCacheKey))!;
        current.Name = "resized-" + new string('x', 500);
        await other.SaveAsync(current);
        journal.Calls.Clear();
        var replacements = await db.SaveManyAsync([new RemotePerson { Name = "a" }, new RemotePerson { Name = "b" }]);
        Assert.AreEqual(1, journal.Calls.Count(c => c.Command == EncodedStoreCommand.Enumerate));
        Assert.AreEqual("order-6-1", replacements[0].Envelope!.EnvelopeCacheKey);
        Assert.AreEqual("order-6-3", replacements[1].Envelope!.EnvelopeCacheKey);
        var all = await db.QueryManyByStorageKeyAsync("order-6").ToListAsync();
        Assert.AreEqual(count + 2, all.Count);
        Assert.IsTrue(all.Any(item => item.Name == current.Name));
        CollectionAssert.AreEqual(all.Select(row => row.Envelope!.EnvelopeCacheKey).Order(StringComparer.Ordinal).ToArray(),
            all.Select(row => row.Envelope!.EnvelopeCacheKey).ToArray());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CommitCursors_RevokedEnumerationWithholdsCursorsAndRequiresRefresh(bool throws)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var journal = new TestJournal(store);
        var allowed = true;
        journal.Intercept = receipt => { Volatile.Write(ref allowed, false); return receipt; };
        var configuration = HostOptions(journal);
        await using var host = await TcpStoreHost.StartAsync(configuration with
        {
            AuthorizeIdentity = (id, alias, mask) => mask == EncodedStoreCapabilities.Enumerate && !Volatile.Read(ref allowed)
                ? throws ? throw new InvalidOperationException("No grant") : false
                : configuration.AuthorizeIdentity!(id, alias, mask)
        });
        await using var db = new TcpRepository<IRemotePerson>(Options(host, Token("alice")) with { UseBatchCommitCursors = true });
        var rows = await db.SaveManyAsync([new RemotePerson { Name = "first" }, new RemotePerson { Name = "second" }]);
        Assert.IsFalse(Volatile.Read(ref allowed));
        Volatile.Write(ref allowed, true);
        journal.Calls.Clear();
        await db.SaveAsync(new RemotePerson { Name = "third" });
        var key = rows[0].Envelope!.EnvelopeCacheKey;
        Assert.IsTrue(journal.Calls.Any(c => c.Command == EncodedStoreCommand.Enumerate
            || c.Command == EncodedStoreCommand.GetMany && c.Keys!.Any(k => k.EndsWith(key, StringComparison.Ordinal))));
    }

    [TestMethod]
    public void CommitCursors_RejectInvalidLengthsOrEncodingWithoutAllocatingUnboundedValues()
    {
        var pair = new BatchCommitReceipt(new string('a', 100), new string('b', 100));
        var encoded = pair.Encode();
        Assert.AreEqual(BatchCommitReceipt.MaximumBytes, encoded.Length);
        Assert.AreEqual(pair, BatchCommitReceipt.Read(encoded, 100));
        Assert.ThrowsExactly<RemoteStoreException>(() => BatchCommitReceipt.Read(encoded, 99));
        byte[][] bad = [[], [2, 1, 1, 97, 98], [1, 1, 1, 97, 97], [1, 1, 1, 32, 98],
            [1, 1, 1, 255, 98], [1, 2, 1, 97, 98], [1, 1, 1, 97, 98, 99], [1, 0, 2, 97, 98]];
        foreach (var bytes in bad)
            Assert.ThrowsExactly<RemoteStoreException>(() => BatchCommitReceipt.Read(bytes, 1000));
    }
}
