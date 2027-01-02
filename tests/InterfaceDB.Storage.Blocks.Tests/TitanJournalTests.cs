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
public sealed class TitanJournalTests
{
    private static ValueTask<JournaledEncodedEnvelopeStore<BlockRecord, long>> Open(
        string path, IPartitionKeyIndexFactory? factory = null)
        => JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(new BlockStoreFactory().Journal, path,
            new BlockStoreOptions { MaximumRecordBytes = 16 * 1024 * 1024 },
            keyIndexFactory: factory);

    [TestMethod]
    public async Task RecordAndJournalCommitTogetherAndResumeAfterRestart()
    {
        using var root = new ScratchDirectory();
        var keys = Enumerable.Range(0, 51).Select(i => $"key-{i:D2}").ToArray();
        string cursor;
        await using (var owner = await Open(root.Path))
        {
            Assert.IsTrue(owner.Capabilities.HasFlag(EncodedStoreCapabilities.DurableCommits));
            await owner.ApplyBatchAsync(keys.Reverse().Select(k => new EncodedMutation(k, Encoding.UTF8.GetBytes(k))).ToArray());
            var start = await owner.ExecuteAsync(new() { Command = EncodedStoreCommand.Changes, PageSize = 10 });
            cursor = Encoding.UTF8.GetString(start.Payload!);
            var values = await owner.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany,
                Keys = [keys[2], "absent", ..keys] });
            CollectionAssert.AreEqual(new[] { keys[2] }.Concat(keys).ToArray(), values.Records!.Select(r => r.Key).ToArray());
            values.Records![0].Payload[0] ^= 1;
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(keys[2]), values.Records[3].Payload);

            var mutations = await owner.ApplyBatchAsync([new(keys[1], null), new(keys[2], [7, 8]), new("new", [9])]);
            Assert.AreEqual(3, mutations.AffectedCount);
            await Assert.ThrowsAsync<ArgumentException>(() =>
                owner.ApplyBatchAsync([new(keys[3], [4]), new(keys[3], [5])]).AsTask());
            await owner.ExecuteAsync(new() { Command = EncodedStoreCommand.Checkpoint });
        }
        await using (var raw = await new BlockStoreFactory().OpenAsync(root.Path, new()))
        {
            Assert.AreEqual(2L, raw.Statistics.Commits, "Each batch and its cursor must share one flush.");
        }
        await using var reopened = await Open(root.Path);
        var changes = await reopened.ExecuteAsync(new() { Command = EncodedStoreCommand.Changes, PageSize = 10, AfterKey = cursor });
        Assert.IsFalse(changes.Found, "A valid change cursor should not require a reset.");
        CollectionAssert.AreEqual(new[] { keys[1], keys[2], "new" }, changes.Records!.Select(c => c.Key).ToArray());
        var page1 = await reopened.EnumerateAsync(32);
        var page2 = await reopened.EnumerateAsync(32, page1.NextAfterKey);
        CollectionAssert.AreEqual(keys.Where(k => k != keys[1]).Append("new").ToArray(),
            page1.Records!.Concat(page2.Records!).Select(r => r.Key).ToArray());
        Assert.IsNull(await reopened.GetAsync(keys[1]));
        CollectionAssert.AreEqual(new byte[] { 7, 8 }, await reopened.GetAsync(keys[2]));
        CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(keys[3]), await reopened.GetAsync(keys[3]));
    }

    [TestMethod]
    public async Task BoundedWindowUsesUtf8AndDoesNotReadPayloadsToPlan()
    {
        using var root = new ScratchDirectory();
        var factory = new BlockStoreFactory().Journal;
        await using var store = await factory.OpenAsync(root.Path, new());
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        const string key = "élève";
        await using (var batch = await store.BeginBatchAsync())
        {
            await batch.SaveAsync(key, new byte[100]);
            await batch.CommitAsync();
        }
        int bytes = Encoding.UTF8.GetByteCount(key) + 8 + 100;
        Assert.IsTrue(store.FitsReadWindow(["absent", key], bytes, default));
        Assert.IsFalse(store.FitsReadWindow([key], bytes - 1, default));
        Assert.IsFalse(store.FitsReadWindow([key, key], bytes, default));
        Assert.Throws<OperationCanceledException>(() => store.FitsReadWindow([key], bytes, cancelled.Token));
        Assert.AreEqual(1L, await store.CheckpointAsync());
        Assert.AreEqual(1, store.Count);
        CollectionAssert.AreEqual(new[] { key }, store.GetKeysSnapshot().ToArray());
    }

    [TestMethod]
    public async Task JournalProofRequiresTheSameStoreCandidateKeyAndCommittedLocation()
    {
        using var root = new ScratchDirectory();
        using var other = new ScratchDirectory();
        var factory = new BlockStoreFactory().Journal;
        await using var store = await factory.OpenAsync(root.Path, new());
        await using var second = await factory.OpenAsync(other.Path, new());
        byte[] bytes = [1, 2, 3], replacement = [3, 2, 1];
        foreach (var session in new[] { store, second })
        {
            await using var batch = await session.BeginBatchAsync();
            await batch.SaveAsync("base", ReferenceEquals(session, store) ? bytes : replacement);
            await batch.SaveAsync("other", replacement);
            await batch.CommitAsync();
        }
        var reader = (IResidentJournalReader)store;
        var first = await reader.ReadResidentAsync("base", bytes, null, default);
        Assert.AreSame(bytes, first.Bytes);
        Assert.IsNotNull(first.Proof);
        var same = await reader.ReadResidentAsync("base", bytes, first.Proof, default);
        Assert.AreSame(first.Proof, same.Proof);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await reader.ReadResidentAsync("base", bytes, first.Proof, cancelled.Token));
        var elsewhere = await ((IResidentJournalReader)second).ReadResidentAsync("base", bytes, first.Proof, default);
        CollectionAssert.AreEqual(replacement, elsewhere.Bytes);
        Assert.IsNull(elsewhere.Proof);
        var wrong = await reader.ReadResidentAsync("other", bytes, first.Proof, default);
        CollectionAssert.AreEqual(replacement, wrong.Bytes);
        Assert.IsNull(wrong.Proof);

        var refreshed = await reader.ReadResidentAsync("base", bytes, null, default);
        var differentCandidate = await reader.ReadResidentAsync("base", replacement, refreshed.Proof, default);
        CollectionAssert.AreEqual(bytes, differentCandidate.Bytes);
        Assert.IsNull(differentCandidate.Proof);
        var old = await reader.ReadResidentAsync("base", bytes, null, default);
        Assert.IsNotNull(old.Proof);
        using var pinned = ((IJournalSnapshotSource<BlockRecord>)store).OpenReadSnapshot();
        await using (var batch = await store.BeginBatchAsync())
        {
            await batch.SaveAsync("base", replacement);
            await batch.CommitAsync();
        }
        var updated = await reader.ReadResidentAsync("base", bytes, old.Proof, default);
        CollectionAssert.AreEqual(replacement, updated.Bytes);
        Assert.IsNull(updated.Proof);
        var prior = await ((IResidentJournalReader)pinned).ReadResidentAsync("base", bytes, old.Proof, default);
        Assert.AreSame(bytes, prior.Bytes);
        Assert.AreSame(old.Proof, prior.Proof);

        await using (var batch = await store.BeginBatchAsync())
        {
            await batch.DeleteAsync("base");
            await batch.CommitAsync();
        }
        Assert.IsNull((await reader.ReadResidentAsync("base", bytes, old.Proof, default)).Bytes);
        await using (var batch = await store.BeginBatchAsync())
        {
            await batch.SaveAsync("base", bytes);
            await batch.CommitAsync();
        }
        var recreated = await reader.ReadResidentAsync("base", bytes, old.Proof, default);
        Assert.AreSame(bytes, recreated.Bytes);
        Assert.AreNotSame(old.Proof, recreated.Proof);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(4096)]
    [DataRow(8192)]
    public async Task LosingEvenOneBackingPageRequiresFreshVerification(int cacheBytes)
    {
        using var root = new ScratchDirectory();
        var factory = new BlockStoreFactory().Journal;
        await using var store = await factory.OpenAsync(root.Path, new() { BlockSize = 4096, CacheBytes = cacheBytes });
        var bytes = new byte[6000];
        bytes[^1] = 42;
        await using (var batch = await store.BeginBatchAsync())
        {
            await batch.SaveAsync("base", bytes);
            await batch.CommitAsync();
        }
        var reader = (IResidentJournalReader)store;
        var first = await reader.ReadResidentAsync("base", bytes, null, default);
        Assert.AreEqual(cacheBytes >= 8192, first.Proof is not null);
        await using (var batch = await store.BeginBatchAsync())
        {
            await batch.SaveAsync("other", new byte[] { 3 });
            await batch.CommitAsync();
        }
        await store.GetAsync("other");
        var before = ((IBlockStore)store).Statistics.PageReads;
        var read = await reader.ReadResidentAsync("base", bytes, first.Proof, default);
        Assert.AreSame(bytes, read.Bytes);
        Assert.IsTrue(((IBlockStore)store).Statistics.PageReads > before);
        if (first.Proof is null) Assert.IsNull(read.Proof);
        else
        {
            Assert.IsNotNull(read.Proof);
            Assert.AreNotSame(first.Proof, read.Proof);
            Assert.AreSame(read.Proof, (await reader.ReadResidentAsync("base", bytes, read.Proof, default)).Proof);
        }
    }

    [TestMethod]
    public async Task FailingIndexInitializationReleasesTheStoreAndRetainsItsData()
    {
        using var root = new ScratchDirectory();
        await using (var owner = await Open(root.Path))
            await owner.PutAsync("before", [7]);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Open(root.Path, new BrokenIndex()).AsTask());
        await using var reopened = await Open(root.Path);
        CollectionAssert.AreEqual(new byte[] { 7 }, await reopened.GetAsync("before"));
    }

    [TestMethod]
    public async Task StagingAndCommitCapacityRejectionsKeepTheJournalUsable()
    {
        using var root = new ScratchDirectory();
        await using var owner = await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(
            new BlockStoreFactory().Journal, root.Path, new BlockStoreOptions
            {
                MaximumRecords = 2, MaximumRecordBytes = 2048
            });
        await owner.PutAsync("kept", [3]); // One live key and one journal.
        var start = await owner.ExecuteAsync(new() { Command = EncodedStoreCommand.Changes, PageSize = 8 });
        foreach (var mutation in new[] { new EncodedMutation("kept", new byte[2049]), new EncodedMutation("extra", [4]) })
        {
            var rejected = await Assert.ThrowsAsync<EncodedStoreRequestRejectedException>(() =>
                owner.ApplyBatchAsync([mutation]).AsTask());
            Assert.AreEqual(RemoteErrorCode.LimitExceeded, rejected.Code);
            CollectionAssert.AreEqual(new byte[] { 3 }, await owner.GetAsync("kept"));
            Assert.IsNull(await owner.GetAsync("extra"));
        }
        await owner.PutAsync("kept", [5]);
        var changes = await owner.ExecuteAsync(new()
        {
            Command = EncodedStoreCommand.Changes, PageSize = 8, AfterKey = Encoding.UTF8.GetString(start.Payload!)
        });
        CollectionAssert.AreEqual(new[] { "kept" }, changes.Records!.Select(c => c.Key).ToArray());
    }

    [TestMethod]
    public async Task FailureAfterSubmissionMustNeverBeTreatedAsARejection()
    {
        using var root = new ScratchDirectory();
        using var files = new SharedFlushTests.ControlledFlush();
        await using var owner = await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(
            new BlockStoreFactory(files).Journal, root.Path, new BlockStoreOptions());
        files.Release.Set();
        files.Arm("admission");
        await owner.PutAsync("one", [3]);
        var error = await Assert.ThrowsAsync<IOException>(() => owner.PutAsync("two", [5]).AsTask());
        Assert.IsFalse(error is EncodedStoreRequestRejectedException);
        await Assert.ThrowsAsync<IOException>(() => owner.GetAsync("one").AsTask());
    }

    private sealed class BrokenIndex : IPartitionKeyIndexFactory
    {
        public IPartitionKeyIndex Create() => throw new InvalidOperationException("Injected factory failure.");
    }
}
