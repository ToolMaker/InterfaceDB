// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Resident;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ControlledFlush = InterfaceDB.Development.Tests.Storage.Blocks.SharedFlushTests.ControlledFlush;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

public sealed partial class ResidentSessionTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [TestMethod]
    [DataRow(false, 1, 9)] [DataRow(true, 1, 9)]
    [DataRow(false, 2, 5)] [DataRow(true, 2, 5)]
    [DataRow(false, 16, 2)] [DataRow(true, 16, 2)]
    public async Task IndependentTwoRowTransactionsCanShareARealFlush(bool tree, int groupSize, int barriers)
    {
        using var path = new ScratchDirectory();
        using var files = new ControlledFlush();
        var options = new ResidentOptions { MaximumTransactionsPerFlush = groupSize };
        await using (var store = await Open(tree, path.Path, options, files))
        {
            files.Arm();
            using var afterSubmission = new CancellationTokenSource();
            var leader = Task.Run(async () => await store.SaveOwnedAsync("start", [1], afterSubmission.Token));
            await files.InFlight.Task.WaitAsync(Deadline);
            try
            {
                afterSubmission.Cancel();
                using var whilePending = new CancellationTokenSource();
                var writes = Enumerable.Range(0, 8).Select(i => WritePair(i)).ToArray();
                var cancelled = WritePair(8, whilePending.Token);
                whilePending.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled.WaitAsync(Deadline));
                Assert.AreEqual(8, store.Statistics.PendingTransactions);
                Assert.IsFalse(writes.Any(t => t.IsCompleted));
                Assert.AreEqual(0, await store.CountAsync());
                files.Release.Set();
                await Task.WhenAll(writes.Append(leader)).WaitAsync(Deadline);
            }
            finally { files.Release.Set(); }
            Assert.AreEqual(barriers, files.Calls);
            var stats = store.Statistics;
            Assert.AreEqual((long)barriers, stats.Publications);
            Assert.AreEqual(9L, stats.Transactions);
            Assert.AreEqual(groupSize == 1 ? 0L : barriers - 1L, stats.SharedPublications);

            async Task WritePair(int i, CancellationToken token = default)
            {
                await using var batch = await store.BeginBatchAsync(token);
                await batch.SaveOwnedAsync($"item-{i}", [(byte)i], token);
                await batch.SaveOwnedAsync($"history-{i}", [(byte)(i + 10)], token);
                await batch.CommitAsync(token);
            }
        }
        await using var reopened = await Open(tree, path.Path);
        Assert.AreEqual(17, await reopened.CountAsync());
        for (var i = 0; i < 8; i++)
        {
            Assert.AreEqual((byte)i, (await reopened.GetAsync($"item-{i}"))![0]);
            Assert.AreEqual((byte)(i + 10), (await reopened.GetAsync($"history-{i}"))![0]);
        }
        Assert.IsNull(await reopened.GetAsync("item-8"));
        Assert.IsNull(await reopened.GetAsync("history-8"));
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task OverlapRefusalAndDeletesResolveInAdmissionOrder(bool tree)
    {
        using var path = new ScratchDirectory();
        using var files = new ControlledFlush();
        await using var store = await Open(tree, path.Path, files: files, records: 2);
        files.Arm();
        var first = Task.Run(async () => await store.SaveOwnedAsync("base", [0]));
        await files.InFlight.Task.WaitAsync(Deadline);
        try
        {
            var owned = store.SaveOwnedAsync("next", [1]).AsTask();
            var rejected = store.SaveOwnedAsync("excess", [2]).AsTask();
            var replace = store.SaveOwnedAsync("base", [3]).AsTask();
            var delete = store.DeleteAsync("next").AsTask();
            var absent = store.DeleteAsync("next").AsTask();
            var reuse = store.SaveOwnedAsync("next", [4]).AsTask();
            files.Release.Set();
            await first.WaitAsync(Deadline);
            await owned.WaitAsync(Deadline);
            await Assert.ThrowsAsync<ResidentAdmissionException>(() => rejected.WaitAsync(Deadline));
            await replace.WaitAsync(Deadline);
            Assert.IsTrue(await delete.WaitAsync(Deadline));
            Assert.IsFalse(await absent.WaitAsync(Deadline));
            await reuse.WaitAsync(Deadline);
            Assert.AreEqual((byte)3, (await store.GetAsync("base"))![0]);
            Assert.AreEqual((byte)4, (await store.GetAsync("next"))![0]);
            Assert.IsNull(await store.GetAsync("excess"));
            Assert.AreEqual(5, files.Calls);
        }
        finally { files.Release.Set(); }
    }

    [TestMethod]
    [DataRow(false, "io")] [DataRow(true, "io")]
    [DataRow(false, "cancellation")] [DataRow(true, "cancellation")]
    [DataRow(false, "admission")] [DataRow(true, "admission")]
    public async Task UncertainFlushInvalidatesPinnedAndCurrentReadsAndNeverRetries(bool tree, string error)
    {
        using var path = new ScratchDirectory();
        using var files = new ControlledFlush();
        await using (var store = await Open(tree, path.Path, files: files))
        {
            await store.SaveOwnedAsync("before", [20]);
            using var pinned = store.OpenReadSnapshot();
            files.Arm(error);
            var leader = Task.Run(async () => await store.SaveOwnedAsync("leader", [0]));
            await files.InFlight.Task.WaitAsync(Deadline);
            try
            {
                var a = store.SaveOwnedAsync("a", [1]).AsTask();
                var b = store.SaveOwnedAsync("b", [2]).AsTask();
                var later = store.SaveOwnedAsync("a", [3]).AsTask();
                files.Release.Set();
                await leader.WaitAsync(Deadline);
                foreach (var pending in new[] { a, b, later })
                    await Assert.ThrowsAsync<IOException>(() => pending.WaitAsync(Deadline));
                Assert.AreEqual(2, files.Calls);
                Assert.Throws<IOException>(() => pinned.GetKeysSnapshot());
                await Assert.ThrowsAsync<IOException>(() => pinned.GetAsync("before").AsTask());
                await Assert.ThrowsAsync<IOException>(() => store.GetAsync("leader").AsTask());
                await Assert.ThrowsAsync<IOException>(() => store.SaveOwnedAsync("again", [4]).AsTask());
            }
            finally { files.Release.Set(); }
        }
        await using var reopened = await Open(tree, path.Path);
        Assert.IsTrue(await reopened.ContainsKeyAsync("leader"));
        Assert.AreEqual(await reopened.ContainsKeyAsync("a"), await reopened.ContainsKeyAsync("b"));
        if (await reopened.GetAsync("a") is { } aValue) Assert.AreEqual((byte)1, aValue[0]);
        Assert.IsFalse(await reopened.ContainsKeyAsync("again"));
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task BackpressureCancellationAndCloseDrainOnlyAdmittedWrites(bool tree)
    {
        using var path = new ScratchDirectory();
        using var files = new ControlledFlush();
        var limits = new ResidentOptions { MaximumPendingTransactions = 1, MaximumPendingBytes = 20 };
        await using var store = await Open(tree, path.Path, limits, files);
        await Assert.ThrowsAsync<ResidentAdmissionException>(() => store.SaveOwnedAsync("too-long", [1]).AsTask());
        files.Arm();
        var leader = Task.Run(async () => await store.SaveOwnedAsync("start", [1]));
        await files.InFlight.Task.WaitAsync(Deadline);
        try
        {
            using var cancel = new CancellationTokenSource();
            var queued = store.SaveOwnedAsync("cancel", [2], cancel.Token).AsTask();
            await Assert.ThrowsAsync<ResidentAdmissionException>(() => store.SaveOwnedAsync("other", [3]).AsTask());
            cancel.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(Deadline));
            var final = store.SaveOwnedAsync("final", [4]).AsTask();
            var stop = store.DisposeAsync().AsTask();
            Assert.IsFalse(stop.IsCompleted);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => store.SaveOwnedAsync("late", [5]).AsTask());
            files.Release.Set();
            await Task.WhenAll(leader, final, stop).WaitAsync(Deadline);
        }
        finally { files.Release.Set(); }
        await using var reopened = await Open(tree, path.Path);
        CollectionAssert.AreEquivalent(new[] { "start", "final" }, (await reopened.GetKeysSnapshotAsync()).ToArray());
    }

    private sealed class PausedPlacement : IResidentPayloadPolicy, IDisposable
    {
        internal readonly TaskCompletionSource Selecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Resume = new(false);
        public bool Retain(int bytes)
        {
            if (bytes == 3 && Selecting.TrySetResult() && !Resume.Wait(Deadline))
                throw new TimeoutException("Test did not release a staged write.");
            return true;
        }
        public void Dispose() => Resume.Dispose();
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task CancellationDuringGroupPreparationAffectsOnlyTheCancelledTransaction(bool tree)
    {
        using var path = new ScratchDirectory();
        using var pause = new PausedPlacement();
        using var files = new ControlledFlush();
        using var token = new CancellationTokenSource();
        await using var store = await Open(tree, path.Path, new() { PayloadPolicy = pause }, files);
        files.Arm();
        var leader = Task.Run(async () => await store.SaveOwnedAsync("start", [0]));
        await files.InFlight.Task.WaitAsync(Deadline);
        try
        {
            var cancelled = store.SaveOwnedAsync("cancelled", [1, 2, 3], token.Token).AsTask();
            var sibling = store.SaveOwnedAsync("keep", [4]).AsTask();
            files.Release.Set();
            await pause.Selecting.Task.WaitAsync(Deadline);
            token.Cancel();
            pause.Resume.Set();
            await Task.WhenAll(leader, sibling).WaitAsync(Deadline);
            await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled.WaitAsync(Deadline));
            Assert.AreEqual(2, files.Calls);
            Assert.IsFalse(await store.ContainsKeyAsync("cancelled"));
            Assert.IsTrue(await store.ContainsKeyAsync("keep"));
        }
        finally { pause.Resume.Set(); files.Release.Set(); }
    }
}
