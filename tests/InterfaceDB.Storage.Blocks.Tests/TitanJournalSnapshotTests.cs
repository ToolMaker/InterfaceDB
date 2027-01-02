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
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

[TestClass]
public sealed class TitanJournalSnapshotTests
{
    [TestMethod]
    public async Task GenerationsPreserveMissingReplacedAndRecreatedKeys()
    {
        using var root = new ScratchDirectory();
        await using var store = await new BlockStoreFactory().OpenAsync(root.Path, new());
        var snapshots = (IJournalSnapshotSource<BlockRecord>)store;
        using var empty = snapshots.OpenReadSnapshot();
        await store.SaveOwnedAsync("one", [1, 2, 3]);
        using var old = snapshots.OpenReadSnapshot();
        using var peer = snapshots.OpenReadSnapshot();
        await store.SaveOwnedAsync("one", [4]);
        await store.SaveOwnedAsync("two", [5]);
        using var middle = snapshots.OpenReadSnapshot();
        await store.DeleteAsync("one");
        using var deleted = snapshots.OpenReadSnapshot();
        await store.SaveOwnedAsync("one", [6]);
        await store.DeleteAsync("two");
        await store.SaveOwnedAsync("one", [7]);
        peer.Dispose();
        peer.Dispose();
        Assert.IsEmpty(empty.GetKeysSnapshot());
        Assert.IsNull(await empty.GetAsync("one"));
        CollectionAssert.AreEqual(new[] { "one" }, old.GetKeysSnapshot().ToArray());
        Assert.IsTrue(await old.ContainsKeyAsync("one"));
        Assert.IsFalse(await old.ContainsKeyAsync("two"));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await old.GetAsync("one"));
        Assert.IsFalse(old.FitsReadWindow(["one"], 13, default));
        Assert.IsTrue(old.FitsReadWindow(["one"], 14, default));
        var ordered = (IOrderedJournalWindow<BlockRecord>)old;
        Assert.IsNull(await ordered.TryReadCompleteWindowAsync(new[] { "one", "two" }, 100, default));
        Assert.IsNull(await ordered.TryReadCompleteWindowAsync(new[] { "one", "one" }, 27, default));
        var pair = await ordered.TryReadCompleteWindowAsync(new[] { "one", "one" }, 28, default);
        Assert.IsNotNull(pair);
        pair[0].Payload[0] = 123;
        Assert.AreEqual((byte)1, pair[1].Payload[0]);
        CollectionAssert.AreEquivalent(new[] { "one", "two" }, middle.GetKeysSnapshot().ToArray());
        var both = await middle.ReadManyAsync(["one", "two"]);
        CollectionAssert.AreEqual(new byte[] { 4, 5 }, both.OrderBy(i => i.Key).Select(i => i.Payload[0]).ToArray());
        Assert.IsNull(await deleted.GetAsync("one"));
        Assert.IsTrue(await deleted.ContainsKeyAsync("two"));
        CollectionAssert.AreEqual(new byte[] { 7 }, await store.GetAsync("one"));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await peer.GetAsync("one"));
        Assert.Throws<ObjectDisposedException>(() => peer.GetKeysSnapshot());
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(8 * 1024 * 1024)]
    public async Task PagesClockAndCursorStayTogetherEvenWhenHistoryIsTrimmed(int cacheBytes)
    {
        using var root = new ScratchDirectory();
        await using var owner = await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(
            new BlockStoreFactory().Journal, root.Path, new BlockStoreOptions { CacheBytes = cacheBytes }, retainedChangeCount: 3);
        var keys = Enumerable.Range(0, 48).Select(i => $"k{i:D3}").ToArray();
        await owner.ApplyBatchAsync(keys.Select(k => new EncodedMutation(k, [1])).ToArray());
        var changes = new EncodedStoreRequest { Command = EncodedStoreCommand.Changes, PageSize = 3 };
        var before = Encoding.UTF8.GetString((await owner.ExecuteAsync(changes)).Payload!);
        await owner.ApplyBatchAsync([new("clock", [2]), new("k042", [2])]);
        await using var view = owner.TryOpenCommittedRead()!;
        var first = await view.EnumerateAsync(17);
        await owner.ApplyBatchAsync([new("clock", [3]), new("k042", [3]), new("k029", null), new("k900", [3])]);
        var second = await view.EnumerateAsync(32, first.NextAfterKey);
        var all = first.Records!.Concat(second.Records!).ToArray();
        CollectionAssert.AreEqual(new[] { "clock" }.Concat(keys).ToArray(), all.Select(i => i.Key).ToArray());
        Assert.IsNull(second.NextAfterKey);
        CollectionAssert.AreEqual(new byte[] { 2, 2 }, all.Where(i => i.Key is "clock" or "k042").Select(i => i.Payload[0]).ToArray());
        var batch = new EncodedStoreRequest { Command = EncodedStoreCommand.GetMany, Keys = ["clock", "k042", "k029", "k900"] };
        var pinned = await view.ExecuteAsync(batch);
        CollectionAssert.AreEqual(new byte[] { 2, 2, 1 }, pinned.Records!.Select(i => i.Payload[0]).ToArray());
        var live = await owner.ExecuteAsync(batch);
        CollectionAssert.AreEqual(new byte[] { 3, 3, 3 }, live.Records!.Select(i => i.Payload[0]).ToArray());
        var delta = await view.ExecuteAsync(changes with { AfterKey = before });
        Assert.IsFalse(delta.Found);
        CollectionAssert.AreEqual(new[] { "clock", "k042" }, delta.Records!.Select(i => i.Key).ToArray());
        Assert.IsTrue((await owner.ExecuteAsync(changes with { AfterKey = before })).Found);
        await Assert.ThrowsAsync<EncodedStoreRequestRejectedException>(async () => await view.PutAsync("clock", [4]));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await view.ExecuteAsync(batch, new(true)));
        await view.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await view.GetAsync("clock"));
    }

    [TestMethod]
    public async Task ReadersProgressDuringFlushAndStopAfterUncertainOutcome()
    {
        using var root = new ScratchDirectory();
        using var files = new SharedFlushTests.ControlledFlush();
        await using var owner = await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(
            new BlockStoreFactory(files).Journal, root.Path, new BlockStoreOptions());
        await owner.ApplyBatchAsync([new("key", [1]), new("clock", [1])]);
        files.Arm("io");
        var write = Task.Run(async () => await owner.ApplyBatchAsync([new("key", [2]), new("clock", [2])]));
        var timeout = TimeSpan.FromSeconds(5);
        await files.InFlight.Task.WaitAsync(timeout);
        await using var view = owner.TryOpenCommittedRead()!;
        try
        {
            CollectionAssert.AreEqual(new byte[] { 1 }, await owner.GetAsync("key").AsTask().WaitAsync(timeout));
            var read = await owner.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany, Keys = ["clock", "key"] })
                .AsTask().WaitAsync(timeout);
            CollectionAssert.AreEqual(new byte[] { 1, 1 }, read.Records!.Select(i => i.Payload[0]).ToArray());
            Assert.IsFalse(write.IsCompleted);
        }
        finally { files.Release.Set(); }
        await write.WaitAsync(timeout);
        CollectionAssert.AreEqual(new byte[] { 1 }, await view.GetAsync("key"));
        CollectionAssert.AreEqual(new byte[] { 2 }, await owner.GetAsync("key"));
        await Assert.ThrowsAsync<IOException>(async () => await owner.PutAsync("key", [3]));
        await Assert.ThrowsAsync<IOException>(async () => await view.GetAsync("key"));
        Assert.Throws<IOException>(() => owner.TryOpenCommittedRead());
    }
}
