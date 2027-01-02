// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Repositories.Resilient;
using MonotonicRevisionTimestampGenerator = InterfaceDB.Engine.Revisions.MonotonicRevisionTimestampGenerator;

namespace InterfaceDB.Development.Tests.Repositories.Resilient;

[TestClass]
public sealed class SynchronizationStateTests
{
    [TestMethod]
    public void MonotonicRevisionTimestampGenerator_AdvancesAcrossSameTickAndClockRollback()
    {
        var timeProvider = new MutableTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(1_000));
        var generator = new MonotonicRevisionTimestampGenerator(timeProvider);

        var first = generator.Next(0);
        var second = generator.Next(0);
        timeProvider.UtcNow = DateTimeOffset.FromUnixTimeMilliseconds(500);
        var afterRollback = generator.Next(0);

        Assert.AreEqual(1_000_000, first);
        Assert.AreEqual(first + 1, second);
        Assert.AreEqual(second + 1, afterRollback);
    }

    [TestMethod]
    public void MonotonicRevisionTimestampGenerator_RejectsNegativeAndOverflowingObservedValues()
    {
        var generator = new MonotonicRevisionTimestampGenerator(
            new MutableTimeProvider(DateTimeOffset.UnixEpoch));

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => generator.Next(-1));
        Assert.ThrowsExactly<OverflowException>(() => generator.Next(long.MaxValue));
    }

    [TestMethod]
    public async Task ChangeHints_AdvanceObservedButNotAppliedCheckpoint()
    {
        var stateStore = new InMemoryResilientSynchronizationStateStore();

        await stateStore.MarkChangedAsync(new RepositoryChangeSignal("dataset", "one", 100, 9));
        await stateStore.MarkStorageKeySynchronizedAsync("dataset", "one", 9);
        var afterHintRefresh = await stateStore.GetAsync("dataset");

        Assert.AreEqual(9, afterHintRefresh.LatestObservedCheckpoint);
        Assert.AreEqual(0, afterHintRefresh.LastAppliedCheckpoint);
        Assert.AreEqual(0, afterHintRefresh.DirtyStorageKeys.Count);

        await stateStore.AdvanceAppliedCheckpointAsync("dataset", 9);
        var afterAppliedPage = await stateStore.GetAsync("dataset");
        Assert.AreEqual(9, afterAppliedPage.LatestObservedCheckpoint);
        Assert.AreEqual(9, afterAppliedPage.LastAppliedCheckpoint);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(10_000)]
    public async Task SummaryAndSingleKeyReadsDoNotCopyUnrelatedDirtyKeys(int count)
    {
        IResilientSynchronizationStateStore store = new InMemoryResilientSynchronizationStateStore();
        for (int n = 1; n <= count; n++)
            await store.MarkChangedAsync(new RepositoryChangeSignal("dataset", n.ToString(), n, n));
        var first = await store.GetSummaryAsync("dataset", "1");
        Assert.IsTrue(first.HasPendingChanges);
        Assert.AreEqual(count, first.DirtyKeyCount);
        Assert.AreEqual(1, first.DirtyKey!.Checkpoint);
        Assert.AreEqual(count, first.LatestObservedCheckpoint);
        Assert.IsNull((await store.GetSummaryAsync("dataset", "missing")).DirtyKey);

        // A single full snapshot of 10,000 entries would exceed the entire allowance.
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (int n = 0; n < 64; n++)
            _ = store.GetSummaryAsync("dataset", "1").GetAwaiter().GetResult();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.IsLessThan(4096L, bytes);
        await store.MarkChangedAsync(new RepositoryChangeSignal("dataset", null, count + 1, count + 1));
        var all = await store.GetSummaryAsync("dataset");
        Assert.IsTrue(all.IsDatasetDirty && all.HasPendingChanges);
        Assert.IsFalse((await store.GetSummaryAsync("other")).HasPendingChanges);
    }

    [TestMethod]
    public async Task DirtyKeyLimit_CollapsesToBoundedDatasetInvalidation()
    {
        var stateStore = new InMemoryResilientSynchronizationStateStore(maximumDirtyStorageKeys: 2);
        await stateStore.MarkChangedAsync(new RepositoryChangeSignal("dataset", "one", 1, 10));
        await stateStore.MarkChangedAsync(new RepositoryChangeSignal("dataset", "two", 2, 11));
        await stateStore.MarkChangedAsync(new RepositoryChangeSignal("dataset", "three", 3, 12));

        var overflowed = await stateStore.GetAsync("dataset");
        Assert.AreEqual(12, overflowed.LatestObservedCheckpoint);
        Assert.AreEqual(0, overflowed.LastAppliedCheckpoint);
        Assert.AreEqual(12, overflowed.DatasetDirtyThroughCheckpoint);
        Assert.AreEqual(0, overflowed.DirtyStorageKeys.Count);

        await stateStore.AdvanceAppliedCheckpointAsync("dataset", 11);
        var partiallyApplied = await stateStore.GetAsync("dataset");
        Assert.AreEqual(12, partiallyApplied.DatasetDirtyThroughCheckpoint);

        await stateStore.AdvanceAppliedCheckpointAsync("dataset", 12);
        var fullyApplied = await stateStore.GetAsync("dataset");
        Assert.IsFalse(fullyApplied.IsDatasetDirty);
        Assert.AreEqual(12, fullyApplied.LastAppliedCheckpoint);
    }
}
