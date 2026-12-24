using System.Diagnostics.CodeAnalysis;
using Idb.Libraries.Abstractions.Services.Indexes;
using Idb.Libraries.Implementation.Extensions;
using Idb.Storage.Abstractions.Memory;
using Idb.Storage.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDb.Tests;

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

    private sealed class ObservedIndexFactory : IIndexRepositoryFactory
    {
        internal int Created, Disposed, Upserts, Removals, FailedWrites;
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
