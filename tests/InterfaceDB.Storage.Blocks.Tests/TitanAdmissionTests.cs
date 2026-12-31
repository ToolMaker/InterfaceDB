using InterfaceDB.Engine.Storage.Titan;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

[TestClass]
public sealed class TitanAdmissionTests
{
    private static BlockStoreOptions Community => new() { Edition = TitanEdition.Community };

    [TestMethod]
    public async Task BusyCallerAndConcurrentReadersShareOnePauseAndOneCancellationDoesNotWakeOthers()
    {
        using var root = new ScratchDirectory();
        var clock = new ManualTime();
        var factory = new BlockStoreFactory(null, null, clock);
        await using var store = await factory.OpenAsync(root.Path, Community);
        await store.SaveOwnedAsync("one", [1]);
        var first = StartPause(store, clock);
        using var stop = new CancellationTokenSource();
        var cancelled = store.SaveOwnedAsync("two", [2], stop.Token).AsTask();
        var pending = Enumerable.Range(0, 8).Select(_ => store.GetAsync("one").AsTask()).ToArray();
        Assert.IsTrue(pending.All(t => !t.IsCompleted));
        Assert.AreEqual(1, clock.Scheduled);
        Assert.AreEqual(10L, store.Statistics.Admission.Deferred);
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled);
        Assert.IsFalse(first.IsCompleted);
        Assert.AreEqual(1L, store.Statistics.Commits);
        clock.Release();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        foreach (var result in await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5)))
            CollectionAssert.AreEqual(new byte[] { 1 }, result);
        Assert.IsFalse(await store.ContainsKeyAsync("two"));
        Assert.AreEqual(1L, store.Statistics.Admission.Pauses);
        Assert.IsTrue(store.Statistics.Admission.Paused > TimeSpan.Zero);
    }

    [TestMethod]
    public async Task IdleAndFullBypassDelayAndStoresDoNotShareBudgets()
    {
        using var root = new ScratchDirectory();
        var clock = new ManualTime();
        var factory = new BlockStoreFactory(null, null, clock);
        await using var a = await factory.OpenAsync(Path.Combine(root.Path, "a"), Community);
        await using var b = await factory.OpenAsync(Path.Combine(root.Path, "b"), Community);
        await using var full = await factory.OpenAsync(Path.Combine(root.Path, "c"), new());
        for (int i = 0; i < 12; i++)
        {
            Assert.IsTrue(a.CountAsync().IsCompletedSuccessfully);
            clock.Advance(1_000);
        }
        var paused = StartPause(a, clock);
        Assert.IsTrue(b.CountAsync().IsCompletedSuccessfully);
        for (int i = 0; i < 100; i++)
        {
            clock.Advance(1);
            Assert.AreEqual(0, await full.CountAsync());
        }
        Assert.AreEqual(1, clock.Scheduled);
        Assert.AreEqual(default, full.Statistics.Admission);
        clock.Release();
        await paused.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(a.CountAsync().IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task WaitingForAdmissionNeverHoldsFileOrWriterLeaseAfterClose()
    {
        using var root = new ScratchDirectory();
        var clock = new ManualTime();
        var factory = new BlockStoreFactory(null, null, clock);
        await using var store = await factory.OpenAsync(root.Path, Community);
        await store.SaveOwnedAsync("one", [1]);
        var read = StartPause(store, clock);
        var write = store.SaveOwnedAsync("one", [99]).AsTask();
        var delete = store.DeleteAsync("one").AsTask();
        await using var batch = await store.BeginBatchAsync();
        await batch.SaveAsync("late", new byte[] { 3 });
        var commit = batch.CommitAsync().AsTask();
        await store.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        foreach (var pending in new Task[] { read, write, delete, commit })
            await Assert.ThrowsAsync<ObjectDisposedException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        await using var reopened = await factory.OpenAsync(root.Path, new());
        Assert.AreEqual(1, await reopened.CountAsync());
        CollectionAssert.AreEqual(new byte[] { 1 }, await reopened.GetAsync("one"));
        Assert.IsNull(await reopened.GetAsync("late"));
        Assert.AreEqual(1L, reopened.Statistics.Commits);
    }

    [TestMethod]
    public async Task CancellationBeforeBatchCommitDoesNotStageAnyBytesOnDisk()
    {
        using var root = new ScratchDirectory();
        var clock = new ManualTime();
        var factory = new BlockStoreFactory(null, null, clock);
        await using var store = await factory.OpenAsync(root.Path, Community);
        await using var batch = await store.BeginBatchAsync();
        await batch.SaveAsync("new", new byte[] { 2 });
        var blocked = StartPause(store, clock);
        using var stop = new CancellationTokenSource();
        var commit = batch.CommitAsync(stop.Token).AsTask();
        Assert.IsFalse(commit.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => commit);
        clock.Release();
        await blocked.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, await store.CountAsync());
        Assert.AreEqual(0L, store.Statistics.Commits);
        await store.SaveOwnedAsync("new", [3]);
        CollectionAssert.AreEqual(new byte[] { 3 }, await store.GetAsync("new"));
    }

    [TestMethod]
    public async Task NewWritesWaitForTheAdmittedGroupToDrainButReadersCanStillSeeThePreviousVersion()
    {
        using var root = new ScratchDirectory();
        using var files = new SharedFlushTests.ControlledFlush();
        var clock = new ManualTime();
        await using var store = await new BlockStoreFactory(files, null, clock).OpenAsync(root.Path, Community);
        await store.SaveOwnedAsync("old", [1]);
        files.Arm();
        var inFlight = Task.Run(async () => await store.SaveOwnedAsync("old", [2]));
        await files.InFlight.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task queued;
        Task late;
        try
        {
            queued = store.SaveOwnedAsync("queued", [3]).AsTask();
            clock.Advance(50);
            late = store.SaveOwnedAsync("late", [4]).AsTask();
            Assert.IsFalse(late.IsCompleted);
            Assert.AreEqual(0, clock.Scheduled, "A blocked drive cannot consume the idle budget.");
            CollectionAssert.AreEqual(new byte[] { 1 },
                await store.GetAsync("old").AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { files.Release.Set(); }
        await Task.WhenAll(inFlight, queued).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, clock.Scheduled);
        Assert.IsFalse(late.IsCompleted);
        Assert.AreEqual(3L, store.Statistics.Commits);
        clock.Release();
        await late.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(4L, store.Statistics.Commits);
        CollectionAssert.AreEqual(new byte[] { 2 }, await store.GetAsync("old"));
        CollectionAssert.AreEqual(new byte[] { 4 }, await store.GetAsync("late"));
    }

    [TestMethod]
    public async Task PausedScanKeepsItsOriginalVersionAndNeverHoldsTheOnlyReadSlot()
    {
        using var root = new ScratchDirectory();
        var clock = new ManualTime();
        var settings = Community with { ScanBatchRecords = 1, MaximumParallelReads = 1 };
        await using var store = await new BlockStoreFactory(null, null, clock).OpenAsync(root.Path, settings);
        await store.SaveOwnedAsync("first", [1]);
        await store.SaveOwnedAsync("last", [2]);
        await using var scan = store.StreamAllAsync().GetAsyncEnumerator();
        Assert.IsTrue(await scan.MoveNextAsync());
        Assert.AreEqual("first", scan.Current.Key);

        await store.SaveOwnedAsync("last", [3]);
        var blocked = StartPause(store, clock);
        var next = scan.MoveNextAsync().AsTask();
        var current = store.ReadManyAsync(["first", "last"]).AsTask();
        var keys = store.GetKeysSnapshotAsync().AsTask();
        Assert.IsFalse(next.IsCompleted);
        Assert.IsFalse(current.IsCompleted);
        Assert.IsFalse(keys.IsCompleted);
        Assert.AreEqual(1, clock.Scheduled);
        clock.Release();
        await Task.WhenAll(blocked, next, current, keys).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(await next);
        Assert.AreEqual("last", scan.Current.Key);
        CollectionAssert.AreEqual(new byte[] { 2 }, scan.Current.Payload);
        CollectionAssert.AreEqual(new byte[] { 3 }, (await current).Single(x => x.Key == "last").Payload);
        Assert.AreEqual(2, (await keys).Count);
        Assert.IsFalse(await scan.MoveNextAsync());
    }

    [TestMethod]
    public async Task DelayedTimerDoesNotAccumulateUnlimitedCreditOrBlockTheNextIdleBurst()
    {
        using var root = new ScratchDirectory();
        var clock = new ManualTime();
        await using var store = await new BlockStoreFactory(null, null, clock).OpenAsync(root.Path, Community);
        var first = StartPause(store, clock);
        clock.Advance(60_000);
        clock.Release();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(store.CountAsync().IsCompletedSuccessfully);
        var second = StartPause(store, clock);
        Assert.AreEqual(2, clock.Scheduled);
        clock.Release();
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(60_000);
        Assert.IsTrue(store.CountAsync().IsCompletedSuccessfully);
        Assert.AreEqual(2L, store.Statistics.Admission.Pauses);
    }

    private static Task StartPause(IBlockStore store, ManualTime clock)
    {
        // The test deliberately knows nothing about the selected time quantum.
        for (int i = 0; i < 1000; i++)
        {
            var read = store.CountAsync();
            if (!read.IsCompleted) return read.AsTask();
            _ = read.Result;
            clock.Advance(1);
        }
        throw new AssertFailedException("No admission pause under sustained demand.");
    }

    // No sleep or wall-clock timing assertion. A timer only fires when the test advances it.
    private sealed class ManualTime : TimeProvider
    {
        private long _ticks;
        private Timer? _pending;
        internal int Scheduled { get; private set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        internal void Advance(int ms) => Interlocked.Add(ref _ticks, ms * TimeSpan.TicksPerMillisecond);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.AreEqual(Timeout.InfiniteTimeSpan, period);
            var timer = new Timer(callback, state, dueTime);
            Assert.IsNull(Interlocked.CompareExchange(ref _pending, timer, null));
            Scheduled++;
            return timer;
        }
        internal void Release()
        {
            var timer = Interlocked.Exchange(ref _pending, null) ?? throw new AssertFailedException("No active timer.");
            Interlocked.Add(ref _ticks, timer.Due.Ticks);
            timer.Fire();
        }
        private sealed class Timer(TimerCallback callback, object? state, TimeSpan due) : ITimer
        {
            internal TimeSpan Due { get; } = due;
            private int _disposed;
            internal void Fire()
            {
                if (Volatile.Read(ref _disposed) == 0) callback(state);
            }
            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
            public ValueTask DisposeAsync() { Dispose(); return default; }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        }
    }
}
