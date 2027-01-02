// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Repositories.Envelopes;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class MemoryRepositoryTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddDays(1);
    }

    [TestMethod]
    [DataRow("file")]
    [DataRow("segment")]
    public async Task RestartAfterDeletingTheLastRecordHonorsThePersistentRevisionClock(string store)
    {
        using var scratch = new Scratch();
        var services = Paired(scratch.Root, MemoryWriteMode.WriteBehind, stores: [store]);
        services.AddSingleton<TimeProvider>(new FixedTime());
        long first;
        await using (var provider = Build(services))
        {
            var db = Memory(provider);
            var initial = await db.SaveAsync(new Entry());
            first = initial.Envelope!.RevisionTimestampUtcMicroseconds;
            Assert.IsTrue(await db.DeleteAsync(initial));
            await Control(provider).FlushAsync();
        }
        await using var reopened = Build(services);
        var next = await Memory(reopened).SaveAsync(new Entry());
        await Control(reopened).FlushAsync();
        Assert.IsGreaterThan(first, next.Envelope!.RevisionTimestampUtcMicroseconds);
    }

    // Hold the real backing repository's acknowledgement. No scheduler delays decide test results.
    private sealed class HeldCommit : IDisposable
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly IDisposable _subscription;
        internal Task Started => _started.Task.WaitAsync(Deadline);
        internal readonly ConcurrentQueue<int> Seen = new();

        internal HeldCommit(IServiceProvider services)
        {
            _subscription = services.GetRequiredKeyedService<IEnvelopeRepository<IEntry>>("segment").SubscribeToStored(async e =>
            {
                Seen.Enqueue(e.ObjectInstance!.Amount);
                _started.TrySetResult();
                await _release.Task.WaitAsync(Deadline + Deadline);
            });
        }

        internal void Release() => _release.TrySetResult();
        public void Dispose() { Release(); _subscription.Dispose(); }
    }

    [TestMethod]
    public async Task PendingChangesAreImmutableOrderedAndBoundedAndAnAwaiterCanCancel()
    {
        using var scratch = new Scratch();
        await using var provider = Build(Paired(scratch.Root, MemoryWriteMode.WriteBehind,
            stores: ["segment"], observeBacking: true, pending: 2));
        var db = Memory(provider);
        var control = Control(provider);
        using var held = new HeldCommit(provider);
        var value = await db.SaveAsync(new Entry { Amount = 1 }).AsTask().WaitAsync(Deadline);
        await held.Started;
        value.Amount = 2;
        var saved = await db.SaveAsync(value).AsTask().WaitAsync(Deadline);
        saved.Amount = 999;
        Assert.AreEqual(2, (await db.SearchFirstAsync(r => r.Code == "A"))!.Amount);
        Assert.AreEqual(2, control.Status.PendingChanges);
        Assert.IsGreaterThan(0L, control.Status.PendingBytes);
        var snapshot = control.SnapshotId;
        var full = await Assert.ThrowsExactlyAsync<MemoryRepositoryLimitException>(async () =>
            await db.SaveAsync(new Entry { Code = "too many" }));
        Assert.AreEqual("MaximumPendingChanges", full.Limit);
        await Assert.ThrowsExactlyAsync<MemoryRepositoryLimitException>(async () => await db.DeleteAsync(saved));
        Assert.AreEqual(snapshot, control.SnapshotId);
        Assert.AreEqual(1, control.Status.Records);
        Assert.IsFalse(control.Status.IsFaulted);
        using var waiter = new CancellationTokenSource();
        var canceled = control.FlushAsync(waiter.Token).AsTask();
        Assert.IsFalse(canceled.IsCompleted);
        waiter.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await canceled);
        var flush = control.FlushAsync().AsTask();
        Assert.IsFalse(flush.IsCompleted);
        held.Release();
        await flush.WaitAsync(Deadline);
        Assert.AreEqual(0, control.Status.PendingChanges);
        Assert.AreEqual(0L, control.Status.PendingBytes);
        CollectionAssert.AreEqual(new[] { 1, 2 }, held.Seen.ToArray());
        Assert.AreEqual(2, (await provider.GetInterfaceDbRepository<IEntry>("segment").QuerySingleAsync(_ => true)).Amount);
        Assert.IsTrue(await db.DeleteAsync(saved));
        await control.FlushAsync();
        Assert.IsNull(await provider.GetInterfaceDbRepository<IEntry>("segment").QueryFirstAsync(_ => true));
    }

    [TestMethod]
    public async Task WriteThroughCommitsBeforePublishingTheNewValue()
    {
        using var scratch = new Scratch();
        await using var provider = Build(Paired(scratch.Root, MemoryWriteMode.WriteThrough, observeBacking: true));
        var db = Memory(provider);
        var edit = await db.SaveAsync(new Entry { Amount = 1 });
        var snapshot = Control(provider).SnapshotId;
        using var held = new HeldCommit(provider);
        edit.Amount = 2;
        var writing = db.SaveAsync(edit).AsTask();
        await held.Started;
        Assert.IsFalse(writing.IsCompleted);
        Assert.AreEqual(snapshot, Control(provider).SnapshotId);
        Assert.AreEqual(1, (await db.QuerySingleAsync(_ => true).AsTask().WaitAsync(Deadline)).Amount);
        held.Release();
        await writing.WaitAsync(Deadline);
        Assert.AreEqual(2, (await db.QuerySingleAsync(_ => true)).Amount);
        Assert.AreNotEqual(snapshot, Control(provider).SnapshotId);
    }

    [TestMethod]
    public async Task PendingByteLimitRejectsAnEntireBatchBeforePublication()
    {
        using var scratch = new Scratch();
        await using var provider = Build(Paired(scratch.Root, MemoryWriteMode.WriteBehind, pendingBytes: 128));
        var item = new Entry();
        var full = await Assert.ThrowsExactlyAsync<MemoryRepositoryLimitException>(async () =>
            await Memory(provider).SaveManyAsync([item, new Entry { Code = new string('x', 1024) }]));
        Assert.AreEqual("MaximumPendingBytes", full.Limit);
        Assert.IsNull(item.Envelope);
        Assert.AreEqual(0, Control(provider).Status.PendingChanges);
        foreach (var name in new[] { "file", "segment", "memory" })
            Assert.IsNull(await provider.GetInterfaceDbRepository<IEntry>(name).QueryFirstAsync(_ => true));
    }

    [TestMethod]
    [DataRow(MemoryWriteMode.WriteThrough, false)]
    [DataRow(MemoryWriteMode.WriteBehind, false)]
    [DataRow(MemoryWriteMode.WriteThrough, true)]
    [DataRow(MemoryWriteMode.WriteBehind, true)]
    public async Task ForeignEditsStopDeliveryWithoutOverwritingOrBlindlyRetrying(MemoryWriteMode mode, bool delete)
    {
        using var scratch = new Scratch();
        var services = Paired(scratch.Root, mode);
        await using (var provider = Build(services))
        {
            var db = Memory(provider);
            var control = Control(provider);
            var saved = await db.SaveAsync(new Entry { Amount = 1 });
            await control.FlushAsync();
            var other = provider.GetInterfaceDbRepository<IEntry>("segment");
            var conflict = await other.QuerySingleAsync(_ => true);
            conflict.Amount = 7;
            await other.SaveAsync(conflict);
            saved.Amount = 9;
            var error = await Assert.ThrowsExactlyAsync<MemoryPersistenceException>(async () =>
            {
                if (delete) await db.DeleteAsync(saved);
                else await db.SaveAsync(saved);
                Assert.AreEqual(MemoryWriteMode.WriteBehind, mode);
                await control.FlushAsync();
            });
            Assert.AreEqual("segment", error.Target);
            Assert.AreEqual(1, error.CompletedTargets);
            Assert.AreEqual(0, error.CompletedChangesOnTarget);
            Assert.AreEqual(mode == MemoryWriteMode.WriteBehind, error.AcceptedInMemory);
            Assert.IsTrue(control.Status.IsFaulted);
            Assert.IsNull(control.SnapshotId);
            Assert.AreEqual(7, (await other.QuerySingleAsync(_ => true)).Amount);
            await Assert.ThrowsExactlyAsync<MemoryPersistenceException>(async () => await db.SaveAsync(new Entry()));
            if (mode == MemoryWriteMode.WriteBehind)
            {
                Assert.AreEqual(1, control.Status.PendingChanges);
                Assert.AreEqual(delete ? null : (int?)9, (await db.QueryFirstAsync(_ => true))?.Amount);
            }
            else
            {
                await Assert.ThrowsExactlyAsync<MemoryPersistenceException>(async () => await db.QueryFirstAsync(_ => true));
                await Assert.ThrowsExactlyAsync<MemoryPersistenceException>(async () =>
                    await db.SearchFirstAsync(e => e.Code == "absent"));
            }
        }
        await using var next = Build(services);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await Memory(next).InitializeAsync());
    }

    [TestMethod]
    [DataRow(MemoryWriteMode.WriteThrough, true)]
    [DataRow(MemoryWriteMode.WriteBehind, true)]
    [DataRow(MemoryWriteMode.WriteThrough, false)]
    [DataRow(MemoryWriteMode.WriteBehind, false)]
    public async Task ConcurrentWritersKeepSeparateFileAndSegmentLocationsInEitherOrder(MemoryWriteMode mode, bool segmentFirst)
    {
        using var scratch = new Scratch();
        var services = new ServiceCollection();
        var fileRoot = Path.Combine(scratch.Root, "files");
        void RegisterSegment() => services.AddSegmentCoreRepository(
            new Store<IEntry>("segment", Path.Combine(scratch.Root, "sg"), ContractRepositoryType.SegmentCore, Notifying));
        if (segmentFirst) RegisterSegment();
        services.AddFileRepository(new Store<IEntry>("file", fileRoot, ContractRepositoryType.FileSystem, Notifying));
        if (!segmentFirst) RegisterSegment();
        services.AddMemoryRepository<IEntry>("memory", new() { Mode = mode, BackingRepositories = ["segment", "file"] }, Notifying);
        await using (var provider = Build(services))
        {
            var db = Memory(provider);
            var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(1, 8).Select(async id =>
            {
                await begin.Task;
                var value = await db.SaveAsync(new Entry { Code = $"key-{id}", Amount = id });
                value.Amount += 10;
                var saved = await db.SaveAsync(value);
                if (id % 4 == 0) Assert.IsTrue(await db.DeleteAsync(saved));
            }).ToArray();
            begin.SetResult();
            await Task.WhenAll(tasks).WaitAsync(Deadline);
            await Control(provider).FlushAsync().AsTask().WaitAsync(Deadline);
            var file = provider.GetInterfaceDbRepository<IEntry>("file");
            var first = await file.SearchFirstAsync(e => e.Code == "key-1");
            Assert.IsNotNull(first);
            Assert.StartsWith(fileRoot + Path.DirectorySeparatorChar, first.Envelope!.Location);
            Assert.IsTrue(File.Exists(first.Envelope.Location));
        }
        await using var next = Build(services);
        var rows = await Memory(next).QueryManyAsync(_ => true).ToListAsync();
        CollectionAssert.AreEquivalent(new[] { 11, 12, 13, 15, 16, 17 }, rows.Select(r => r.Amount).ToArray());
    }

    [TestMethod]
    public async Task UnobservedFailureSurfacesAtShutdownAndReleasesTheStore()
    {
        using var scratch = new Scratch();
        var services = Paired(scratch.Root, MemoryWriteMode.WriteBehind, stores: ["segment"]);
        var provider = Build(services);
        var db = Memory(provider);
        var saved = await db.SaveAsync(new Entry { Amount = 1 });
        await Control(provider).FlushAsync();
        var other = provider.GetInterfaceDbRepository<IEntry>("segment");
        var conflict = await other.QuerySingleAsync(_ => true);
        conflict.Amount = 7;
        await other.SaveAsync(conflict);
        saved.Amount = 9;
        await db.SaveAsync(saved);
        var error = await Assert.ThrowsExactlyAsync<MemoryPersistenceException>(async () =>
            await provider.DisposeAsync().AsTask().WaitAsync(Deadline));
        Assert.AreEqual("segment", error.Target);
        Assert.IsTrue(error.AcceptedInMemory);
        await using var reopened = Build(services);
        Assert.AreEqual(7, (await Memory(reopened).QuerySingleAsync(_ => true).AsTask().WaitAsync(Deadline)).Amount);
    }

    [TestMethod]
    public async Task AsyncShutdownDrainsAllAcceptedChangesBeforeClosingTheBackingStore()
    {
        using var scratch = new Scratch();
        var services = Paired(scratch.Root, MemoryWriteMode.WriteBehind, observeBacking: true);
        var provider = Build(services);
        Task? closing = null;
        try
        {
            var db = Memory(provider);
            using var held = new HeldCommit(provider);
            await db.SaveAsync(new Entry { Amount = 1 });
            await held.Started;
            await db.SaveAsync(new Entry { Amount = 2 });
            closing = provider.DisposeAsync().AsTask();
            Assert.IsFalse(closing.IsCompleted);
            held.Release();
            await closing.WaitAsync(Deadline);
        }
        finally
        {
            if (closing is null) await provider.DisposeAsync();
        }
        await using var reopened = Build(services);
        Assert.AreEqual(3, (await Memory(reopened).QueryManyAsync(_ => true).ToListAsync()).Sum(r => r.Amount));
    }
}
