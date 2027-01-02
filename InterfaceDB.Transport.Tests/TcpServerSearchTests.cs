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
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private sealed class ChangeOrderStore(IEncodedEnvelopeStore inner, bool current = true)
        : IEncodedEnvelopeStore, ICurrentChangeBatchReader
    {
        bool ICurrentChangeBatchReader.SupportsCurrentChangeBatches => current;
        internal readonly ConcurrentQueue<int> Groups = new();
        internal bool Reverse;
        internal bool Drop;
        internal EncodedRecord? PriorVersion;
        internal int Substitutions;
        internal bool Capture;
        internal int Maximum = int.MaxValue;
        internal bool DenySecondHalf;
        internal bool ResizeLast;
        internal int Enumerations;
        internal int Points;
        public EncodedStoreCapabilities Capabilities => inner.Capabilities;

        public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken token = default)
        {
            if (request.Command == EncodedStoreCommand.Enumerate) Interlocked.Increment(ref Enumerations);
            if (request.Command == EncodedStoreCommand.Get) Interlocked.Increment(ref Points);
            if (request.Command == EncodedStoreCommand.GetMany)
            {
                Groups.Enqueue(request.Keys!.Length);
                if (request.Keys.Length > Maximum)
                    throw new RemoteStoreException(RemoteErrorCode.LimitExceeded, "Bound the response.");
                if (DenySecondHalf && Groups.Count == 3)
                    throw new RemoteStoreException(RemoteErrorCode.Unauthorized, "Access denied.");
            }
            var response = await inner.ExecuteAsync(request, token);
            if (request.Command == EncodedStoreCommand.GetMany && Capture && response.Records is [var single])
                PriorVersion = single;
            if (request.Command == EncodedStoreCommand.GetMany && !Capture && request.Keys!.Length >= 32 && PriorVersion is { } old
                && response.Records!.Any(x => x.Key == old.Key && x.Payload.Length == old.Payload.Length))
            {
                Interlocked.Increment(ref Substitutions);
                return response with { Records = response.Records!.Select(x => x.Key == old.Key ? old : x).ToArray() };
            }
            if (request.Command == EncodedStoreCommand.GetMany && ResizeLast && response.Records is { Length: > 1 } rows)
            {
                rows[^1] = rows[^1] with { Payload = [.. rows[^1].Payload, 0] };
                return response;
            }
            if (request.Command == EncodedStoreCommand.GetMany && request.Keys!.Length > 1 && Reverse)
                return response with { Records = response.Records!.Reverse().Skip(Drop ? 1 : 0).ToArray() };
            return response;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestMethod]
    public async Task ServerSearch_RefreshShouldKeepVisibilityIfBatchReturnsAPreviousVersion()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new ChangeOrderStore(storage, current: false);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [SearchRegistration(store)] });
        var settings = Options(host, Token("alice")) with { StorageIdentityFactory = new SameLogicalKey() };
        await using var reader = new TcpRepository<IRemotePerson>(settings);
        await using var writer = new TcpRepository<IRemotePerson>(settings);
        var saved = new List<IRemotePerson>();
        foreach (var batch in Enumerable.Range(0, 192).Chunk(32))
            saved.AddRange(await writer.SaveManyAsync(batch.Select(i => new RemotePerson { Name = "initial", Score = i })));
        store.Capture = true;
        Assert.AreEqual(0, (await reader.SearchFirstAsync(r => r.Score == 0))!.Score);
        Assert.IsNotNull(store.PriorVersion);
        store.Capture = false;
        foreach (var item in saved.Take(40)) item.Name = item.Score == 0 ? "visible" : "changed";
        await writer.SaveManyAsync(saved.Take(40));
        store.Groups.Clear();
        store.Points = 0;
        var first = await reader.SearchFirstAsync(r => r.Name == "visible");
        var second = await reader.SearchFirstAsync(r => r.Name == "visible");
        Assert.AreEqual(0, store.Substitutions);
        Assert.IsFalse(store.Groups.Any(n => n >= 32));
        Assert.IsTrue(store.Points >= 40);
        Assert.AreEqual(0, first?.Score);
        Assert.AreEqual(0, second?.Score);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ServerSearch_RefreshReadsChangesInOrderWithMissingOrSplitReplies(bool split)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new ChangeOrderStore(storage);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [SearchRegistration(store)] });
        var settings = Options(host, Token("alice")) with { StorageIdentityFactory = new SameLogicalKey() };
        await using var reader = new TcpRepository<IRemotePerson>(settings);
        await using var writer = new TcpRepository<IRemotePerson>(settings);
        var saved = new List<IRemotePerson>();
        foreach (var batch in Enumerable.Range(0, 192).Chunk(32))
            saved.AddRange(await writer.SaveManyAsync(batch.Select(i => new RemotePerson { Name = "initial", Score = i })));
        Assert.IsNull(await reader.SearchFirstAsync(r => r.Name == "changed"));
        foreach (var item in saved.Take(39)) item.Name = "changed";
        await writer.SaveManyAsync(saved.Take(39));
        await writer.DeleteAsync(saved[39]);
        store.Groups.Clear();
        store.Points = 0;
        store.Maximum = split ? 20 : 64;
        store.Reverse = true;
        store.Drop = true;
        Assert.IsNull(await reader.SearchFirstAsync(r => r.Score == 39));
        CollectionAssert.AreEqual(split ? new[] { 40, 20, 20 } : new[] { 40 }, store.Groups.ToArray(), string.Join(",", store.Groups));
        Assert.IsTrue(store.Points < 10);
        store.Maximum = int.MaxValue;
        store.Drop = false;
        var changed = await reader.SearchManyAsync(r => r.Name == "changed").ToListAsync();
        CollectionAssert.AreEqual(Enumerable.Range(0, 39).ToArray(), changed.Select(r => r.Score).ToArray());
        Assert.AreEqual(changed[0].Score, (await reader.SearchFirstAsync(r => r.Name == "changed"))!.Score);
        Assert.AreEqual(152, (await reader.SearchManyAsync(r => r.Name == "initial").ToListAsync()).Count);
        await using var different = Client(host, "bob");
        Assert.IsNull(await different.SearchFirstAsync(r => r.Name == "changed"));
    }

    [TestMethod]
    public async Task ServerSearch_DeniedSecondRefreshBatchAbandonsPartialIndexAndRebuilds()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new ChangeOrderStore(storage);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [SearchRegistration(store)] });
        await using var reader = Client(host, "alice");
        await using var writer = Client(host, "alice");
        // Two original pages allow a 40-key delta to stay below the full-rebuild threshold.
        var saved = new List<IRemotePerson>();
        foreach (var group in Enumerable.Range(0, 160).Chunk(32))
            saved.AddRange(await writer.SaveManyAsync(group.Select(i => new RemotePerson { Name = "original", Score = i })));
        Assert.IsNull(await reader.SearchFirstAsync(r => r.Name == "changed"));
        foreach (var row in saved.Take(40)) row.Name = "changed";
        await writer.SaveManyAsync(saved.Take(40));
        store.Groups.Clear();
        store.Maximum = 20;
        store.DenySecondHalf = true;
        store.Points = 0;
        await Rejected(RemoteErrorCode.Unauthorized, async () => await reader.SearchFirstAsync(r => r.Name == "changed"));
        CollectionAssert.AreEqual(new[] { 40, 20, 20 }, store.Groups.ToArray());
        Assert.IsTrue(store.Points < 3, "A denial must not trigger individual retries.");
        store.DenySecondHalf = false;
        store.Maximum = int.MaxValue;
        int pages = store.Enumerations;
        var current = await reader.SearchManyAsync(r => r.Name == "changed").ToListAsync();
        Assert.IsTrue(store.Enumerations > pages, "A partial index was reused.");
        CollectionAssert.AreEquivalent(Enumerable.Range(0, 40).ToArray(), current.Select(x => x.Score).ToArray());
        Assert.AreEqual(120, (await reader.SearchManyAsync(r => r.Name == "original").ToListAsync()).Count);
    }

    [TestMethod]
    public async Task ServerSearch_ResizedMatchesFitSmallFramesWithoutDuplication()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new RecordTestStore(storage);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [SearchRegistration(store)] });
        await using var writer = Client(host, "alice");
        var saved = await writer.SaveManyAsync(Enumerable.Range(1, 10).Select(i => new RemotePerson { Name = "small", Score = i }));
        var options = Options(host, Token("alice"));
        await using var db = new TcpRepository<IRemotePerson>(options with
        {
            Connection = options.Connection with { Limits = new() { MaximumFrameBytes = 16384, MaximumPayloadBytes = 8192 } }
        });
        Assert.IsNotNull(await db.SearchFirstAsync(x => x.Name == "small"));
        foreach (var row in saved.Take(4)) row.Name = new string('s', 5000);
        await writer.SaveManyAsync(saved.Take(4));
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        store.Completed = calls.Enqueue;
        var matches = await db.SearchManyAsync(p => p.Score <= 4).ToListAsync();
        CollectionAssert.AreEquivalent(new[] { 1, 2, 3, 4 }, matches.Select(p => p.Score).ToArray());
        Assert.IsTrue(matches.All(p => p.Name.Length == 5000));
        CollectionAssert.AreEqual(new[] { 2, 2 }, calls.Where(c => c.Command == EncodedStoreCommand.GetMany)
            .Select(c => c.Keys!.Length).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ServerSearch_WithoutAChangeFeedRebuildsAndSeesTheLatestWrite(bool disableRetention)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new RecordTestStore(storage);
        var indexes = new SearchFactoryProbe();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            Stores = [SearchRegistration(store, new() { IndexFactory = indexes, MaximumCachedPartitions = disableRetention ? 0 : 2 })]
        });
        await using var writer = Client(host, "alice");
        var saved = await writer.SaveAsync(new RemotePerson { Name = "one" });
        var options = Options(host, Token("alice"));
        await using var reader = new TcpRepository<IRemotePerson>(options);
        var changes = 0;
        store.Completed = request =>
        {
            if (request.Command != EncodedStoreCommand.Changes) return;
            Interlocked.Increment(ref changes);
            throw new NotSupportedException();
        };
        Assert.IsNotNull(await reader.SearchFirstAsync(x => x.Name == "one"));
        var created = indexes.Created.Count;
        store.Completed = null;
        saved.Name = "two";
        await writer.SaveAsync(saved);
        Assert.IsNotNull(await reader.SearchFirstAsync(x => x.Name == "two"));
        Assert.AreEqual(disableRetention ? 0 : 1, changes);
        Assert.IsTrue(created > 0 && indexes.Created.Count > created);
    }

    [TestMethod]
    public async Task ServerSearch_AStaleBatchWithTheSameSizeIsRejectedAndInvalidatesTheIndex()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new SearchBatchStore(store);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(adapter) with { Stores = [SearchRegistration(adapter)] });
        await using var db = Client(host, "alice");
        var row = await db.SaveAsync(new RemotePerson { Name = "same", Score = 1 });
        Assert.AreEqual(1, (await db.SearchFirstAsync(p => p.Name == "same"))!.Score);
        var stale = adapter.LastPayload;
        Assert.IsNotNull(stale);
        row.Score = 2;
        await db.SaveAsync(row);
        Assert.AreEqual(2, (await db.SearchFirstAsync(p => p.Name == "same"))!.Score);
        Assert.AreEqual(stale.Length, adapter.LastPayload!.Length);
        adapter.Replay = stale;
        await Rejected(RemoteErrorCode.StorageFailure, async () => await db.SearchFirstAsync(p => p.Name == "same"));
        adapter.Replay = null;
        var pages = adapter.Pages;
        Assert.AreEqual(2, (await db.SearchFirstAsync(p => p.Name == "same"))!.Score);
        Assert.IsTrue(adapter.Pages > pages);
    }

    [TestMethod]
    public async Task ServerSearch_PagesInCandidateOrderAndPreservesRevisionConflicts()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new RecordTestStore(storage);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [SearchRegistration(store)] });
        await using var writer = Client(host, "alice");
        var saved = await writer.SaveManyAsync(Enumerable.Range(0, 14)
            .Select(i => new RemotePerson { Name = "name-" + i, Score = 14 - i }));
        var options = Options(host, Token("alice"));
        await using var reader = new TcpRepository<IRemotePerson>(options with
        {
            Connection = options.Connection with { Limits = new() { MaximumPageItems = 3, MaximumBatchItems = 2 } }
        });
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        store.Completed = calls.Enqueue;
        var first = await reader.SearchFirstAsync(p => p.Score >= 4 && p.Score < 13);
        Assert.AreEqual(1, calls.Single(x => x.Command == EncodedStoreCommand.GetMany).Keys!.Length);
        calls.Clear();
        var rows = await reader.SearchManyAsync(p => p.Score >= 4 && p.Score < 13).ToListAsync();
        CollectionAssert.AreEquivalent(Enumerable.Range(4, 9).ToArray(), rows.Select(x => x.Score).ToArray());
        Assert.AreEqual(first!.Name, rows[0].Name);
        Assert.AreEqual(9, calls.Where(c => c.Command == EncodedStoreCommand.GetMany).Sum(c => c.Keys!.Length));
        Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));

        var current = saved.Single(x => x.Name == first.Name);
        current.Score = 50;
        await writer.SaveAsync(current);
        first.Score = -1;
        await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(async () => await reader.SaveAsync(first));
        var changed = await reader.SearchFirstAsync(p => p.Score == 50);
        Assert.IsTrue(await reader.DeleteAsync(changed!));
        Assert.IsNull(await reader.SearchFirstAsync(p => p.Score == 50));
    }

    [TestMethod]
    public async Task ServerSearch_RejectsExpiredCursorsByRebuildingWithinTheAuthorizedScope()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root, retainedChangeCount: 1);
        var store = new RecordTestStore(storage);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            Stores = [SearchRegistration(store, new() { MaximumCachedPartitions = 2 })]
        });
        await using var alice = Client(host, "alice");
        await using var bob = Client(host, "bob");
        await using var third = Client(host, "charlie");
        var aliceOne = await alice.SaveAsync(new RemotePerson { Name = "same", Score = 1 });
        await bob.SaveAsync(new RemotePerson { Name = "same", Score = 2 });
        Assert.AreEqual(1, (await alice.SearchFirstAsync(x => x.Name == "same"))!.Score);
        Assert.AreEqual(2, (await bob.SearchFirstAsync(x => x.Name == "same"))!.Score);
        await alice.DeleteAsync(aliceOne);
        await alice.SaveAsync(new RemotePerson { Name = "new", Score = 3 });
        await alice.SaveAsync(new RemotePerson { Name = "new", Score = 4 });
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        store.Completed = calls.Enqueue;
        var latest = await alice.SearchManyAsync(x => x.Score > 0).ToListAsync();
        CollectionAssert.AreEquivalent(new[] { 3, 4 }, latest.Select(x => x.Score).ToArray());
        Assert.IsTrue(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
        Assert.IsNull(await third.SearchFirstAsync(x => x.Name == "same"));
        Assert.AreEqual(2, (await bob.SearchFirstAsync(x => x.Name == "same"))!.Score);
        Assert.IsNull(await alice.SearchFirstAsync(x => x.Name == "same"));
    }

    [TestMethod]
    public async Task ServerSearch_DoesNotBypassLimitsOnAHitOrACleanDecline()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(storage) with { Stores = [SearchRegistration(storage)] });
        await using var normal = Client(host, "alice");
        await normal.SaveManyAsync([new RemotePerson { Name = "aaa" }, new RemotePerson { Name = "bbb" }]);
        Assert.IsNotNull(await normal.SearchFirstAsync(x => x.Name == "aaa"));
        var options = Options(host, Token("alice"));
        foreach (var reduced in new[] { options with { MaximumSnapshotRecords = 1 }, options with { MaximumSnapshotBytes = 16 } })
        {
            await using var small = new TcpRepository<IRemotePerson>(reduced);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await small.SearchFirstAsync(x => x.Name == "none"));
        }
        Assert.IsNotNull(await normal.SearchFirstAsync(x => x.Name == "bbb"));
    }

    [TestMethod]
    public async Task ServerSearch_DoesNotRequireConnectionReuseOrIdleSlots()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var factory = new SearchFactoryProbe();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(storage) with
        {
            MaximumIdleConnections = 0, Stores = [SearchRegistration(storage, new() { IndexFactory = factory })]
        });
        var options = Options(host, Token("alice"));
        await using var db = new TcpRepository<IRemotePerson>(options with
        {
            Connection = options.Connection with { ReuseRepositoryConnections = false }
        });
        await db.SaveAsync(new RemotePerson { Name = "match" });
        Assert.IsNotNull(await db.SearchFirstAsync(x => x.Name == "match"));
        Assert.IsFalse(factory.Created.IsEmpty);
    }

    [TestMethod]
    public async Task ServerSearch_UnsupportedPredicatesAndOptOutUseTheOriginalPath()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var factory = new SearchFactoryProbe();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(storage) with
        {
            Stores = [SearchRegistration(storage, new() { IndexFactory = factory })]
        });
        await using var db = Client(host, "alice");
        await using var local = new TcpRepository<IRemotePerson>(Options(host, Token("alice")) with { UseServerSearch = false });
        await db.SaveAsync(new RemotePerson { Name = "Abc", Score = 3 });
        Assert.IsNotNull(await local.SearchFirstAsync(x => x.Name == "Abc"));
        Assert.IsNotNull(await db.SearchFirstAsync(x => x.Name.EndsWith("C", StringComparison.OrdinalIgnoreCase)));
        Assert.IsNotNull(await db.SearchFirstAsync(x => x.Score % 2 == 1));
        Assert.IsNotNull(await db.SearchFirstAsync<RemotePerson>(x => x.Score == 3));
        Assert.IsNotNull(await local.QueryFirstAsync(x => x.Score == 3));
        Assert.IsTrue(factory.Created.IsEmpty);
        Assert.IsNotNull(await db.QueryFirstAsync(x => x.Score == 3));
        Assert.IsFalse(factory.Created.IsEmpty, "Query and Search must share server index selection.");
        Assert.IsNotNull(await db.SearchFirstAsync(x => x.Score == 3));
        Assert.IsFalse(factory.Created.IsEmpty);
    }

    [TestMethod]
    public async Task ServerSearch_ClientEncryptedRecordsStayOpaque()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var factory = new SearchFactoryProbe();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(storage) with
        {
            Stores = [SearchRegistration(storage, new() { IndexFactory = factory })]
        });
        await using var db = new TcpRepository<IRemotePerson>(Options(host, Token("alice")) with
        {
            Encryptor = new AesGcmEncryptor(new SerializerKey())
        });
        await db.SaveAsync(new RemotePerson { Name = "private", Score = 7 });
        Assert.AreEqual(7, (await db.SearchFirstAsync(x => x.Name == "private"))!.Score);
        Assert.IsTrue(factory.Created.IsEmpty);
    }
}
