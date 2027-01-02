// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class MemoryRepositoryTests
{
    private sealed class PendingSnapshot : ICommittedEnvelopeSnapshot<IEntry>
    {
        public int ByteLength => 8;
        public IEntry Materialize(bool attachEnvelope = true) => throw new AssertFailedException("Unexpected decoding.");
    }

    private sealed class WindowProbe : IMemoryBacking<IEntry>
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<string> Windows = [];
        internal bool FailOnGroup { get; init; }
        public string Name => "target";
        public StorageDurabilityMode Durability => StorageDurabilityMode.Durable;
        public (int Count, int Bytes) QueuedSaveLimits { get; init; } = (3, 10000);
        public long ReadRevisionFloor() => 0;
        public IAsyncEnumerable<IEntry> LoadAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask ReleaseOnShutdownFailureAsync() => ValueTask.CompletedTask;

        public async ValueTask<int> ApplyWindowAsync(ReadOnlyMemory<MemoryChange<IEntry>> changes)
        {
            Windows.Add(string.Join(",", changes.ToArray().Select(change => change.Key)));
            if (Windows.Count == 1)
            {
                Started.TrySetResult();
                await Resume.Task.WaitAsync(Deadline);
            }
            if (changes.Length > 1 && FailOnGroup) throw new IOException("Acknowledgement lost.");
            return changes.Length;
        }
    }

    private static MemoryDelivery<IEntry> StreamFor(WindowProbe probe, long bytes = 100, WindowProbe? second = null)
        => new(new MemoryRepositoryOptions
        {
            Mode = MemoryWriteMode.WriteBehind, MaximumDeliveryBatchSize = 8, MaximumCoalescedSaveBytes = bytes
        }, second is null ? [probe] : [probe, second], null);

    private static async Task Enqueue(MemoryDelivery<IEntry> stream, string key, bool quiet = false,
        bool metadata = false, bool delete = false, bool standalone = true)
    {
        var snapshot = new PendingSnapshot();
        var row = new MemoryRecord<IEntry>(key, key, 2, snapshot, StorageObjectCacheMode.MetadataOnly);
        var change = new MemoryChange<IEntry>(key, 1, delete ? null : row, metadata ? snapshot : null, quiet);
        stream.Published(await stream.AcceptAsync([change], change.PendingBytes, standalone));
    }

    [TestMethod]
    public void GroupedSavesRequireWriteBehindAndExplicitLimits()
    {
        Assert.AreEqual(0L, new MemoryRepositoryOptions().MaximumCoalescedSaveBytes);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            Paired("unused", MemoryWriteMode.WriteBehind, deliveryBatchSize: 4, coalescedBytes: -1));
        Assert.ThrowsExactly<ArgumentException>(() =>
            Paired("unused", MemoryWriteMode.WriteBehind, coalescedBytes: 1024));
        Assert.ThrowsExactly<ArgumentException>(() =>
            Paired("unused", MemoryWriteMode.WriteThrough, deliveryBatchSize: 4, coalescedBytes: 1024));
    }

    [TestMethod]
    public async Task GroupingStopsAtProviderLimitsRepeatedKeysSpecialWritesAndAncestry()
    {
        var probe = new WindowProbe();
        var stream = StreamFor(probe);
        await Enqueue(stream, "0");
        await probe.Started.Task.WaitAsync(Deadline);
        try
        {
            foreach (var key in new[] { "a", "b", "c", "d", "d", "e" }) await Enqueue(stream, key);
            await Enqueue(stream, "q", quiet: true);
            await Enqueue(stream, "u");
            await Enqueue(stream, "m", metadata: true);
            await Enqueue(stream, "v");
            await Enqueue(stream, "x", delete: true);
            await Enqueue(stream, "w");
            await Enqueue(stream, "s", standalone: false);
            await Enqueue(stream, "n");
            using (NotificationWriteContext.Enter(Guid.NewGuid(), null))
            {
                await Enqueue(stream, "p");
                await Enqueue(stream, "r");
            }
            await Enqueue(stream, "t");
        }
        finally { probe.Resume.TrySetResult(); }
        await stream.FlushAsync(false, default).AsTask().WaitAsync(Deadline);
        CollectionAssert.AreEqual(new[] { "0", "a,b,c", "d", "d,e", "q", "u", "m", "v", "x", "w", "s", "n", "p,r", "t" },
            probe.Windows);
        Assert.AreEqual((0, 0L, false), stream.State);
    }

    [TestMethod]
    [DataRow(20, false, false, "0|a,b|c,d|e")]
    [DataRow(0, false, false, "0|a|b|c|d|e")]
    [DataRow(100, true, false, "0|a|b|c|d|e")]
    [DataRow(100, false, true, "0|a|b|c|d|e")]
    public async Task OnlyOneEligibleTargetMayGroupWithinItsByteBudget(int bytes, bool multiple, bool unsupported, string expected)
    {
        var probe = new WindowProbe { QueuedSaveLimits = unsupported ? default : (4, 1000) };
        var second = multiple ? new WindowProbe() : null;
        var stream = StreamFor(probe, bytes, second);
        await Enqueue(stream, "0");
        await probe.Started.Task.WaitAsync(Deadline);
        try
        {
            foreach (var key in new[] { "a", "b", "c", "d", "e" }) await Enqueue(stream, key);
            Assert.AreEqual((6, 60L, false), stream.State);
        }
        finally
        {
            second?.Resume.TrySetResult();
            probe.Resume.TrySetResult();
        }
        await stream.FlushAsync(false, default).AsTask().WaitAsync(Deadline);
        Assert.AreEqual(expected, string.Join("|", probe.Windows));
        if (second is not null) CollectionAssert.AreEqual(probe.Windows, second.Windows);
        Assert.AreEqual((0, 0L, false), stream.State);
    }

    [TestMethod]
    public async Task EarlierFlushSucceedsWhenTheNextGroupFailsAndNoUncertainWorkIsRetried()
    {
        var probe = new WindowProbe { FailOnGroup = true };
        var stream = StreamFor(probe);
        await Enqueue(stream, "0");
        await probe.Started.Task.WaitAsync(Deadline);
        await Enqueue(stream, "a");
        var one = stream.FlushAsync(false, default).AsTask();
        using var cancellation = new CancellationTokenSource();
        var canceled = stream.FlushAsync(false, cancellation.Token).AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => canceled);
        await Enqueue(stream, "b");
        await Enqueue(stream, "c");
        var two = stream.FlushAsync(false, default).AsTask();
        await Enqueue(stream, "d");
        probe.Resume.TrySetResult();
        var failure = await Assert.ThrowsExactlyAsync<MemoryPersistenceException>(() => two.WaitAsync(Deadline));
        await one.WaitAsync(Deadline);
        Assert.AreEqual(0, failure.CompletedChangesOnTarget);
        Assert.AreEqual((3, 30L, true), stream.State);
        Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<MemoryPersistenceException>(() => Enqueue(stream, "e")));
        Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<MemoryPersistenceException>(() => stream.FlushAsync(false, default).AsTask()));
        CollectionAssert.AreEqual(new[] { "0", "a", "b,c" }, probe.Windows);
    }

    [TestMethod]
    public async Task EarlierPublicFlushIgnoresALaterPublicationFailure()
    {
        using var scratch = new Scratch();
        await using var provider = Build(Paired(scratch.Root, MemoryWriteMode.WriteBehind,
            stores: ["segment"], observeBacking: true, deliveryBatchSize: 8, coalescedBytes: 64 * 1024));
        var db = Memory(provider);
        var control = Control(provider);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var held = provider.GetRequiredKeyedService<IEnvelopeRepository<IEntry>>("segment").SubscribeToStored(async e =>
        {
            if (e.ObjectInstance!.Code != "hold") return;
            started.TrySetResult();
            await resume.Task.WaitAsync(Deadline);
        });

        await db.SaveAsync(new Entry { Code = "hold" });
        Task earlier;
        try
        {
            await started.Task.WaitAsync(Deadline);
            earlier = control.FlushAsync().AsTask();
            Assert.IsFalse(earlier.IsCompleted);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await db.SaveAsync(new FailingSetter()));
            Assert.IsTrue(control.Status.IsFaulted);
        }
        finally { resume.TrySetResult(); }

        await earlier.WaitAsync(Deadline);
        // Rehydration on the backing target also calls the failing setter. The
        // next boundary observes that delivery failure before the publication fault.
        var later = await Assert.ThrowsExactlyAsync<MemoryPersistenceException>(
            () => control.FlushAsync().AsTask().WaitAsync(Deadline));
        Assert.IsInstanceOfType<InvalidOperationException>(later.InnerException);
        Assert.AreEqual("Custom envelope setter failed.", later.InnerException.Message);
        Assert.IsNotNull(await provider.GetInterfaceDbRepository<IEntry>("segment").QuerySingleAsync(e => e.Code == "hold"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GroupedSingleSavesPreserveRevisionChecksAndNotificationsOnSegmentCore(bool conflict)
    {
        using var scratch = new Scratch();
        var registration = Paired(scratch.Root, MemoryWriteMode.WriteBehind, stores: ["segment"], observeBacking: true,
            deliveryBatchSize: 8, coalescedBytes: 64 * 1024);
        await using var provider = Build(registration);
        var db = Memory(provider);
        var control = Control(provider);
        var pair = await db.SaveManyAsync([new Entry { Code = "a" }, new Entry { Code = "b" }]);
        await control.FlushAsync();
        var disk = provider.GetInterfaceDbRepository<IEntry>("segment");
        if (conflict)
        {
            var changed = await disk.QuerySingleAsync(x => x.Code == "b");
            changed.Amount = 99;
            await disk.SaveAsync(changed);
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<string>();
        using var held = provider.GetRequiredKeyedService<IEnvelopeRepository<IEntry>>("segment").SubscribeToStored(async e =>
        {
            var code = e.ObjectInstance!.Code;
            seen.Enqueue(code);
            if (code != "hold") return;
            started.TrySetResult();
            await resume.Task.WaitAsync(Deadline);
        });
        await db.SaveAsync(new Entry { Code = "hold" });
        await started.Task.WaitAsync(Deadline);
        try
        {
            foreach (var item in pair)
            {
                item.Amount = 7;
                await db.SaveAsync(item);
            }
        }
        finally { resume.TrySetResult(); }
        if (conflict)
        {
            await Assert.ThrowsExactlyAsync<MemoryPersistenceException>(() => control.FlushAsync().AsTask());
            Assert.AreEqual(2, control.Status.PendingChanges);
        }
        else
        {
            await control.FlushAsync();
            Assert.AreEqual(0, control.Status.PendingChanges);
        }
        var first = await disk.QuerySingleAsync(x => x.Code == "a");
        var second = await disk.QuerySingleAsync(x => x.Code == "b");
        Assert.AreEqual(conflict ? 0 : 7, first.Amount);
        Assert.AreEqual(conflict ? 99 : 7, second.Amount);
        if (!conflict)
        {
            Assert.AreEqual(pair[0].Envelope!.RevisionTimestampUtcMicroseconds, first.Envelope!.RevisionTimestampUtcMicroseconds);
            Assert.AreEqual(pair[1].Envelope!.RevisionTimestampUtcMicroseconds, second.Envelope!.RevisionTimestampUtcMicroseconds);
        }
        CollectionAssert.AreEqual(conflict ? new[] { "hold" } : new[] { "hold", "a", "b" }, seen.ToArray());
    }
}
