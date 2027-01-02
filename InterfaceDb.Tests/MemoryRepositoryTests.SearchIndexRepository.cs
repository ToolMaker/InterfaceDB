// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics.CodeAnalysis;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Memory;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Relationships;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class MemoryRepositoryTests
{
    [TestMethod]
    public async Task IndexRepository_KeyedAndDefaultOwnersKeepSeparateRowsAcrossReadsAndMutations()
    {
        var left = new ObservedIndexFactory();
        var fallback = new ObservedIndexFactory();
        var services = new ServiceCollection();
        services.AddSingleton<IIndexRepositoryFactory>(fallback);
        services.AddKeyedSingleton<IIndexRepositoryFactory>("left", left);
        services.AddMemoryRepository<IIndexedRecord>("left");
        services.AddMemoryRepository<IIndexedRecord>("right");
        await using (var provider = Build(services))
        {
            var a = provider.GetInterfaceDbRepository<IIndexedRecord>("left");
            var b = provider.GetInterfaceDbRepository<IIndexedRecord>("right");
            await a.InitializeAsync();
            await b.InitializeAsync();
            var saved = await a.SaveAsync(new IndexedRecord { Id = "one", Value = 1 });
            await b.SaveAsync(new IndexedRecord { Id = "one", Value = 20 });
            var owners = (left.Created, fallback.Created);
            var upserts = (left.Upserts, fallback.Upserts);
            Assert.IsGreaterThan(0, left.Upserts);
            Assert.IsGreaterThan(0, fallback.Upserts);

            Assert.AreEqual(1, (await a.SearchFirstAsync(r => r.Id == "one"))?.Value);
            Assert.IsNull(await a.SearchFirstAsync(r => r.Value > 10));
            Assert.AreEqual(20, (await b.SearchFirstAsync(r => r.Id == "one"))?.Value);
            Assert.AreEqual(owners, (left.Created, fallback.Created));
            Assert.AreEqual(upserts, (left.Upserts, fallback.Upserts));

            saved.Value = 7;
            var edited = await a.SaveAsync(saved);
            Assert.IsNull(await a.SearchFirstAsync(r => r.Value < 2));
            Assert.AreEqual(7, (await a.SearchFirstAsync(r => r.Value >= 7))?.Value);
            Assert.IsTrue(await a.DeleteAsync(edited));
            Assert.IsNull(await a.SearchFirstAsync(r => r.Id == "one"));
            Assert.IsGreaterThan(0, left.Removals);
            Assert.AreEqual(0, fallback.Removals);
            Assert.AreEqual(20, (await b.SearchFirstAsync(r => r.Id == "one"))?.Value);
            Assert.AreEqual(owners, (left.Created, fallback.Created));
        }
        Assert.AreEqual(left.Created, left.Disposed);
        Assert.AreEqual(fallback.Created, fallback.Disposed);
    }

    [TestMethod]
    public async Task IndexRepository_ConcurrentFirstQueriesCreateOneRuntimeOwner()
    {
        var factory = new ObservedIndexFactory();
        var services = new ServiceCollection();
        services.AddSingleton<IIndexRepositoryFactory>(factory);
        services.AddMemoryRepository<IIndexedRecord>("memory");
        await using (var provider = Build(services))
        {
            var repository = provider.GetInterfaceDbRepository<IIndexedRecord>("memory");
            await repository.InitializeAsync();
            var before = factory.Created;
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readers = Enumerable.Range(0, 8).Select(async _ =>
            {
                await start.Task;
                var matches = await repository.SearchManyAsync<IndexedRecord>(r => r.Value >= 0).ToArrayAsync();
                Assert.IsEmpty(matches);
            }).ToArray();
            start.SetResult();
            await Task.WhenAll(readers);
            Assert.AreEqual(before + 1, factory.Created);
            await repository.SaveAsync(new IndexedRecord { Id = "one", Value = 7 });
            Assert.AreEqual("one", (await repository.SearchManyAsync<IndexedRecord>(r => r.Value >= 7)
                .ToArrayAsync()).Single().Id);
            Assert.AreEqual(before + 1, factory.Created);
        }
        Assert.AreEqual(factory.Created, factory.Disposed);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IndexRepository_MaintenanceFailureCannotHideCommittedRecords(bool delete)
    {
        var factory = new ObservedIndexFactory();
        var services = new ServiceCollection();
        services.AddSingleton<IIndexRepositoryFactory>(factory);
        services.AddMemoryRepository<IIndexedRecord>("memory");
        await using var provider = Build(services);
        var repository = provider.GetInterfaceDbRepository<IIndexedRecord>("memory");
        await repository.InitializeAsync();
        var item = await repository.SaveAsync(new IndexedRecord { Id = "a", Value = 2 });
        var manager = provider.GetRequiredKeyedService<IIndexManager<IIndexedRecord>>("memory");
        Assert.IsTrue(manager.ExplainSearch(r => r.Id == "a").UsesIndexes);
        factory.FailWrites = true;
        if (delete)
        {
            Assert.IsTrue(await repository.DeleteAsync(item));
        }
        else
        {
            item.Value = 9;
            await repository.SaveAsync(item);
        }
        Assert.IsGreaterThan(0, factory.FailedWrites);
        Assert.IsFalse(manager.ExplainSearch(r => r.Id == "a").UsesIndexes);
        Assert.IsNull(await repository.SearchFirstAsync(r => r.Value <= 2));
        if (!delete) Assert.AreEqual(9, (await repository.SearchFirstAsync(r => r.Value >= 9))?.Value);
    }

    [TestMethod]
    public void IndexRepository_PhysicalKeysAreOrdinalAndCopiedRowsSurviveReplacement()
    {
        using var first = ResidentStoreFactory.Instance.CreateIndexRepository<int>();
        using var second = ResidentStoreFactory.Instance.CreateIndexRepository<int>();
        first.Upsert("A-1", 1);
        first.Upsert("a-1", 2);
        Assert.AreEqual(2, first.Count);
        Assert.AreEqual(0, second.Count);
        var snapshot = new KeyValuePair<string, int>[2];
        first.CopyTo(snapshot);
        CollectionAssert.AreEqual(first.Rows.ToArray(), snapshot);
        CollectionAssert.AreEqual(first.Keys.ToArray(), snapshot.Select(row => row.Key).ToArray());
        Assert.ThrowsExactly<ArgumentException>(() => first.CopyTo(new KeyValuePair<string, int>[1]));
        first.Upsert("A-1", 3);
        Assert.IsTrue(first.TryGetValue("A-1", out int value));
        Assert.AreEqual(3, value);
        Assert.IsTrue(first.Remove("a-1"));
        Assert.IsFalse(first.Remove("a-1"));
        first.Clear();
        Assert.AreEqual(0, first.Count);
        Assert.AreEqual(1, snapshot.Single(row => row.Key == "A-1").Value);
        Assert.AreEqual(2, snapshot.Single(row => row.Key == "a-1").Value);
    }

    [TestMethod]
    public async Task IndexTransaction_ConcurrentScalarQueryWaitsForWholeCommittedBatchAndCanCancel()
    {
        var probe = new ObservedIndexFactory();
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IIndexRepositoryFactory>("observed", probe);
        var policy = StoragePolicy.Default with { RaiseNotifications = false };
        services.AddMemoryRepository<IIndexedRecord>("observed", storagePolicy: policy);
        services.AddMemoryRepository<IIndexedRecord>("independent", storagePolicy: policy);
        await using var provider = Build(services);
        var repository = provider.GetInterfaceDbRepository<IIndexedRecord>("observed");
        var other = provider.GetInterfaceDbRepository<IIndexedRecord>("independent");
        await repository.InitializeAsync();
        await other.SaveAsync(new IndexedRecord { Id = "unrelated", Value = 42 });
        var saved = await repository.SaveManyAsync([
            new IndexedRecord { Id = "first", Value = 1 }, new IndexedRecord { Id = "second", Value = 1 }]);
        var writes = probe.Upserts;
        foreach (var item in saved) item.Value = 2;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(10);
        probe.OnUpsert = () =>
        {
            if (entered.TrySetResult() && !release.Wait(timeout))
                throw new TimeoutException("The test did not release index publication.");
        };
        var save = Task.Run(async () => await repository.SaveManyAsync(saved));
        Task<int> count;
        try
        {
            await entered.Task.WaitAsync(timeout);
            count = CountAsync();
            Assert.IsFalse(count.IsCompleted, "The first posting must not expose a partial batch.");
            using var cancellation = new CancellationTokenSource();
            var cancelled = repository.SearchFirstAsync(row => row.Value >= 2, cancellation.Token).AsTask();
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await cancelled.WaitAsync(timeout));
            Assert.AreEqual(42, (await other.SearchFirstAsync(row => row.Value >= 2))!.Value);
        }
        finally { release.Set(); }
        await save.WaitAsync(timeout);
        Assert.AreEqual(2, await count.WaitAsync(timeout));
        Assert.AreEqual(writes * 2, probe.Upserts, "The notification path must not replay a committed mutation.");
        Assert.IsNull(await repository.SearchFirstAsync(row => row.Value < 2));

        async Task<int> CountAsync()
            => (await repository.SearchManyAsync(row => row.Value >= 2).ToListAsync()).Count;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IndexTransaction_CancelledBatchAndNoOpLeaveIndexUntouched(bool notifications)
    {
        var probe = new ObservedIndexFactory();
        var services = new ServiceCollection();
        services.AddSingleton<IIndexRepositoryFactory>(probe);
        services.AddMemoryRepository<IIndexedRecord>("indexed", storagePolicy: StoragePolicy.Default with
        {
            RaiseNotifications = notifications, SkipUnchangedSaves = true
        });
        await using var provider = Build(services);
        var repository = provider.GetInterfaceDbRepository<IIndexedRecord>("indexed");
        await repository.InitializeAsync();
        var saved = await repository.SaveAsync(new IndexedRecord { Id = "first", Value = 1 });
        var initial = probe.Upserts;
        Assert.IsGreaterThan(0, initial);
        var same = await repository.SaveAsync(saved);
        Assert.AreEqual(initial, probe.Upserts);
        same.Value = 2;
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await repository.SaveManyAsync(
            [same, new IndexedRecord { Id = "second", Value = 2 }], new CancellationToken(true)));
        Assert.AreEqual(initial, probe.Upserts);
        Assert.IsNull(await repository.SearchFirstAsync(row => row.Value >= 2));
        Assert.IsTrue(await repository.DeleteAsync(await repository.QuerySingleAsync(row => row.Id == "first")));
        Assert.AreEqual(initial, probe.Removals);
        Assert.IsNull(await repository.SearchFirstAsync(row => row.Id == "first"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IndexTransaction_PreparedRowsAndDeletesStayPrivateUntilCommit(bool duringStartup)
    {
        var services = new ServiceCollection();
        services.AddMemoryRepository<IIndexedRecord>("local");
        await using var provider = Build(services);
        var repository = provider.GetInterfaceDbRepository<IIndexedRecord>("local");
        var manager = provider.GetRequiredKeyedService<IIndexManager<IIndexedRecord>>("local");
        var participant = (IIndexTransactionParticipant<IIndexedRecord>)manager;
        var indexes = ((IRelationshipIndexProvider<IIndexedRecord>)manager).AvailableIndexes!;
        if (!duringStartup) await repository.InitializeAsync();

        var row = new IndexedRecord { Id = "first", Value = 3 };
        var initial = participant.Prepare("key", row, null);
        Assert.IsTrue(initial.IsPrepared);
        Assert.AreEqual(0, indexes.IndexedObjectCount);
        row.Id = "edited";
        participant.ApplyCommitted("key", row, 1, initial);
        if (duringStartup) await repository.InitializeAsync();
        Assert.AreEqual("key", indexes.TryEvaluate(r => r.Id == "first")!.Single());

        // Abandoning a prepared delete leaves the previous value searchable.
        _ = participant.Prepare("key", null, null);
        var edit = participant.Prepare("key", row, null);
        row.Id = "later";
        Assert.AreEqual("key", indexes.TryEvaluate(r => r.Id == "first")!.Single());
        Assert.IsEmpty(indexes.TryEvaluate(r => r.Id == "edited")!);
        participant.ApplyCommitted("key", row, 2, edit);
        Assert.IsEmpty(indexes.TryEvaluate(r => r.Id == "first")!);
        Assert.AreEqual("key", indexes.TryEvaluate(r => r.Id == "edited")!.Single());

        var delete = participant.Prepare("key", null, null);
        Assert.IsTrue(delete.IsPrepared);
        Assert.AreEqual("key", indexes.TryEvaluate(r => r.Id == "edited")!.Single());
        participant.ApplyCommitted("key", null, 3, delete);
        participant.ApplyCommitted("key", row, 2, edit);
        Assert.AreEqual(0, indexes.IndexedObjectCount);
    }

    [TestMethod]
    public async Task IndexTransaction_RejectsInvalidProjectionBeforePublicationAndReusesCapturedScalars()
    {
        var services = new ServiceCollection();
        services.AddMemoryRepository<IIndexedRecord>("captured");
        await using var provider = Build(services);
        await provider.GetInterfaceDbRepository<IIndexedRecord>("captured").InitializeAsync();
        var manager = provider.GetRequiredKeyedService<IIndexManager<IIndexedRecord>>("captured");
        var participant = (IIndexTransactionParticipant<IIndexedRecord>)manager;
        var indexes = ((IRelationshipIndexProvider<IIndexedRecord>)manager).AvailableIndexes!;
        var row = new IndexedRecord { Id = "saved", Value = 7 };
        var captured = indexes.ExtractValues(row);
        row.Id = "later";
        Assert.ThrowsExactly<ArgumentException>(() => participant.Prepare("key", row, []));
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            participant.Prepare("key", null, null, new CancellationToken(true)));
        Assert.AreEqual(0, indexes.IndexedObjectCount);
        var change = participant.Prepare("key", row, captured);
        Assert.AreSame(captured, change.Values);
        participant.ApplyCommitted("key", row, 1, change);
        Assert.AreEqual("key", indexes.TryEvaluate(r => r.Id == "saved")!.Single());
        Assert.IsEmpty(indexes.TryEvaluate(r => r.Id == "later")!);
    }

    private sealed class ObservedIndexFactory : IIndexRepositoryFactory
    {
        internal int Created, Disposed, Upserts, Removals, FailedWrites;
        internal Action? OnUpsert;
        internal bool FailWrites;

        public IIndexRepository<TRow> CreateIndexRepository<TRow>() where TRow : notnull
        {
            Interlocked.Increment(ref Created);
            return new ObservedRows<TRow>(this, ResidentStoreFactory.Instance.CreateIndexRepository<TRow>());
        }

        private sealed class ObservedRows<TRow>(ObservedIndexFactory owner, IIndexRepository<TRow> rows)
            : IIndexRepository<TRow> where TRow : notnull
        {
            public int Count => rows.Count;
            public IEnumerable<string> Keys => rows.Keys;
            public IEnumerable<KeyValuePair<string, TRow>> Rows => rows.Rows;
            public bool TryGetValue(string physicalKey, [MaybeNullWhen(false)] out TRow row)
                => rows.TryGetValue(physicalKey, out row);
            public void CopyTo(Span<KeyValuePair<string, TRow>> destination) => rows.CopyTo(destination);
            public void Clear() => rows.Clear();
            public void Upsert(string physicalKey, TRow row)
            {
                if (owner.FailWrites)
                {
                    Interlocked.Increment(ref owner.FailedWrites);
                    throw new InvalidOperationException("Test index failure.");
                }
                rows.Upsert(physicalKey, row);
                Interlocked.Increment(ref owner.Upserts);
                owner.OnUpsert?.Invoke();
            }

            public bool Remove(string physicalKey)
            {
                if (owner.FailWrites)
                {
                    Interlocked.Increment(ref owner.FailedWrites);
                    return false;
                }
                if (!rows.Remove(physicalKey)) return false;
                Interlocked.Increment(ref owner.Removals);
                return true;
            }

            public void Dispose()
            {
                rows.Dispose();
                Interlocked.Increment(ref owner.Disposed);
            }
        }
    }
}
