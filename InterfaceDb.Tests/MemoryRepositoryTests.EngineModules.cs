// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Memory;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class MemoryRepositoryTests
{
    [TestMethod]
    public void EngineModules_HaveOneWayDependencies()
    {
        Check(typeof(IPropertyIndexFactory), "InterfaceDB.Core.Abstractions");
        Check(typeof(ManagedPropertyIndexFactory), "InterfaceDB.Core", "InterfaceDB.Core.Abstractions");
        Check(typeof(IRecordReader), "InterfaceDB.Storage.Abstractions");
        Check(typeof(FileRecordStorage), "InterfaceDB.Storage.File", "InterfaceDB.Storage.Abstractions");
        Check(typeof(ResidentStoreFactory), "InterfaceDB.Storage.Memory", "InterfaceDB.Storage.Abstractions");

        static void Check(Type anchor, string assembly, params string[] dependencies)
        {
            Assert.AreEqual(assembly, anchor.Assembly.GetName().Name);
            var references = anchor.Assembly.GetReferencedAssemblies().Select(reference => reference.Name!)
                .Where(name => name.StartsWith("Idb.", StringComparison.Ordinal)
                    || name.StartsWith("InterfaceDB.", StringComparison.Ordinal)).ToArray();
            CollectionAssert.AreEquivalent(dependencies, references, assembly);
        }

        // Only scalar flags cross the property-index factory boundary. Document
        // modes compose with them and never change a pre-existing All declaration.
        Assert.AreEqual(31, (int)SearchIndexMode.All);
        Assert.AreEqual(32, (int)SearchIndexMode.FullText);
        Assert.AreEqual(64, (int)SearchIndexMode.Vector);
        foreach (var mode in Enum.GetValues<SearchIndexMode>().Except(
            [SearchIndexMode.Default, SearchIndexMode.FullText, SearchIndexMode.Vector]))
        {
            var scalar = Enum.Parse<IndexFeatures>(mode.ToString());
            Assert.AreEqual((int)mode, (int)scalar);
            var hybrid = mode | SearchIndexMode.FullText | SearchIndexMode.Vector;
            Assert.AreEqual(scalar, (IndexFeatures)(hybrid & SearchIndexMode.All));
        }
    }

    [TestMethod]
    public void EngineModules_ExtendingAReadWindowPreservesTheConfiguredBoundaries()
    {
        long end = 110;
        Assert.IsTrue(BulkReadWindow.TryExtend(100, ref end, 105, 3, 1, 20));
        Assert.AreEqual(110L, end);
        Assert.IsFalse(BulkReadWindow.TryExtend(100, ref end, 112, 2, 1, 20));
        Assert.IsFalse(BulkReadWindow.TryExtend(100, ref end, 111, 10, 1, 20));
        Assert.IsFalse(BulkReadWindow.TryExtend(100, ref end, 99, 2, 1, 20));
        Assert.AreEqual(110L, end);
        Assert.IsTrue(BulkReadWindow.TryExtend(100, ref end, 111, 9, 1, 20));
        Assert.AreEqual(120L, end);
        Assert.ThrowsExactly<OverflowException>(() => BulkReadWindow.TryExtend(100, ref end, long.MaxValue, 8, 1, 20));
    }

    [TestMethod]
    public async Task EngineModules_SameContractResolvesIndependentStorageAndIndexesByKey()
    {
        using var scratch = new Scratch();
        var services = new ServiceCollection();
        var global = new IndexProbe();
        var keyed = new IndexProbe();
        var memory = new ResidentProbe();
        var file = new FileProbe();
        services.AddSingleton<IPropertyIndexFactory>(global);
        services.AddKeyedSingleton<IPropertyIndexFactory>("memory", keyed);
        services.AddKeyedSingleton<IResidentStoreFactory>("memory", memory);
        services.AddKeyedSingleton<IFileRecordReader>("file", file);
        services.AddKeyedSingleton<IFileProposalWriter>("file", file);
        services.AddRepository(new Store<IEntry>("memory", scratch.Root, ContractRepositoryType.Memory, Notifying));
        services.AddFileRepository(new Store<IEntry>("file", Path.Combine(scratch.Root, "files"),
            ContractRepositoryType.FileSystem, Notifying with { ObjectCacheMode = StorageObjectCacheMode.MetadataOnly }));

        await using var provider = Build(services);
        var resident = Memory(provider);
        await resident.InitializeAsync();
        await resident.SaveAsync(new Entry { Code = "resident" });
        Assert.IsNotNull(await resident.SearchFirstAsync(item => item.Code == "resident"));
        Assert.IsGreaterThan(0, keyed.Created);
        Assert.IsGreaterThan(0, memory.Created);
        Assert.AreEqual(0, file.Writes);

        var disk = provider.GetInterfaceDbRepository<IEntry>("file");
        await disk.InitializeAsync();
        var result = await disk.SaveAsync(new Entry { Code = "on-disk" });
        var key = result.Envelope!.EnvelopeCacheKey;
        Assert.IsGreaterThan(0, file.Writes);
        Assert.AreEqual("on-disk", (await disk.QueryFirstByStorageKeyAsync(key))!.Code);
        Assert.IsGreaterThan(0, file.Reads);
        Assert.IsNotNull(await disk.SearchFirstAsync(item => item.Code == "on-disk"));
        Assert.IsGreaterThan(0, global.Created);
        Assert.IsNull(await disk.SearchFirstAsync(item => item.Code == "resident"));
        Assert.IsNull(await resident.SearchFirstAsync(item => item.Code == "on-disk"));
    }

    [TestMethod]
    public async Task EngineModules_DecliningAnEstimatedSearchFallsBackWithoutLosingRows()
    {
        var services = new ServiceCollection();
        var factory = new DecliningIndexFactory();
        services.AddKeyedSingleton<IPropertyIndexFactory>("memory", factory);
        services.AddMemoryRepository<IIndexedRecord>("memory");
        await using var provider = Build(services);
        var repository = provider.GetInterfaceDbRepository<IIndexedRecord>("memory");
        await repository.InitializeAsync();
        await repository.SaveManyAsync([
            new IndexedRecord { Id = "first", Value = 5 },
            new IndexedRecord { Id = "second", Value = 10 },
            new IndexedRecord { Id = "other", Value = 15 }
        ]);

        var exact = await repository.SearchFirstAsync(item => item.Id == "second");
        Assert.IsGreaterThan(0, factory.Declined);
        Assert.AreEqual(10, exact?.Value);

        var range = await repository.SearchManyAsync(item => item.Value >= 5 && item.Value < 15).ToArrayAsync();
        Assert.IsGreaterThan(0, factory.DeclinedRanges);
        CollectionAssert.AreEquivalent(new[] { 5, 10 }, range.Select(item => item.Value).ToArray());

        var previousRanges = factory.RangeEstimates;
        var repeated = await repository.SearchManyAsync(item =>
            item.Value < 15 && item.Value >= 1 && item.Value <= 20 && item.Value > 5).ToArrayAsync();
        Assert.AreEqual(4, factory.RangeEstimates - previousRanges);
        CollectionAssert.AreEqual(new[] { 10 }, repeated.Select(item => item.Value).ToArray());

        var previous = factory.Declined;
        var union = await repository.SearchManyAsync(item => item.Id == "first" || item.Id == "second").ToArrayAsync();
        Assert.IsGreaterThan(previous, factory.Declined);
        CollectionAssert.AreEquivalent(new[] { 5, 10 }, union.Select(item => item.Value).ToArray());
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface IIndexedRecord : IStoredContract<IIndexedRecord>
    {
        [SearchIndex(SearchIndexMode.Exact)] string Id { get; set; }
        [SearchIndex(SearchIndexMode.Range)] int Value { get; set; }
    }

    public sealed class IndexedRecord : IIndexedRecord
    {
        public string Id { get; set; } = "";
        public int Value { get; set; }
        public IObjectEnvelope<IIndexedRecord>? Envelope { get; private set; }
    }

    [TestMethod]
    public void EngineModules_OptionalRangeOrderingUsesOneEstimateAndHandlesDeclines()
    {
        var provider = new DecliningIndexFactory(exposeOrder: true);
        var services = SearchIndexServices.Default with { Properties = provider };
        using var store = new SearchIndexStore<IIndexedRecord>(services: services);
        for (var i = 0; i < 10; i++)
            store.Upsert(i.ToString(), new IndexedRecord { Id = i.ToString(), Value = i });

        System.Linq.Expressions.Expression<Func<IIndexedRecord, bool>> query =
            item => item.Value > 1 && item.Value >= 3 && item.Value < 7 && item.Value <= 8;
        var plan = store.ExplainPlan(query);
        Assert.AreEqual(4, plan.EstimatedCandidateCount);
        Assert.AreEqual(0, plan.ResidualPredicateCount);
        Assert.AreEqual(1, provider.RangeEstimates);
        Assert.IsNull(store.TryEvaluate(query), "A declined range must allow the caller to scan.");

        provider.DeclineEstimates = true;
        var fallback = store.ExplainPlan(query);
        Assert.IsTrue(fallback.UsesIndexes, "Single conditions must remain available.");
        Assert.IsGreaterThan(0, fallback.ResidualPredicateCount);
    }

    private sealed class DecliningIndexFactory(bool exposeOrder = false) : IPropertyIndexFactory
    {
        public int Declined;
        public int DeclinedRanges;
        public int RangeEstimates;
        public bool DeclineEstimates;

        public IPropertyIndex Create(Type valueType, IndexFeatures features)
        {
            var inner = ManagedPropertyIndexFactory.Instance.Create(valueType, features);
            return exposeOrder && inner is IPropertyIndexRangeOrder { RangeComparer: { } order }
                ? new OrderedIndex(inner, this, order)
                : new DecliningIndex(inner, this);
        }

        private sealed class OrderedIndex(IPropertyIndex inner, DecliningIndexFactory probe, System.Collections.IComparer order)
            : DecliningIndex(inner, probe), IPropertyIndexRangeOrder
        {
            public System.Collections.IComparer RangeComparer => order;
        }

        private class DecliningIndex(IPropertyIndex inner, DecliningIndexFactory probe) : IPropertyIndex
        {
            public HashSet<string>? Search(SearchComparisonOperator op, object value)
            {
                if (value is not "second") return inner.Search(op, value);
                Interlocked.Increment(ref probe.Declined);
                return null;
            }

            public HashSet<string>? SearchRange(ObjectRangeQuery query)
            {
                Interlocked.Increment(ref probe.DeclinedRanges);
                return null;
            }

            public bool TryIntersect(HashSet<string> target, int total, SearchComparisonOperator op, object value) => false;
            public bool TryIntersect(HashSet<string> target, int total, ObjectRangeQuery query) => false;
            public int? EstimateCount(SearchComparisonOperator op, object value) => inner.EstimateCount(op, value);
            public int? EstimateRange(ObjectRangeQuery query)
            {
                Interlocked.Increment(ref probe.RangeEstimates);
                return probe.DeclineEstimates ? null : inner.EstimateRange(query);
            }
            public bool TryNormalizeValue(object value, out object normalized) => inner.TryNormalizeValue(value, out normalized);
            public HashSet<string>? BorrowExact(object value) => inner.BorrowExact(value);
            public void Clear() => inner.Clear();
            public void BeginBulkLoad() => inner.BeginBulkLoad();
            public void CompleteBulkLoad() => inner.CompleteBulkLoad();
            public void Add(object value, string physicalKey) => inner.Add(value, physicalKey);
            public void Remove(object value, string physicalKey) => inner.Remove(value, physicalKey);
            public void Dispose() => inner.Dispose();
        }
    }

    private sealed class IndexProbe : IPropertyIndexFactory
    {
        public int Created;
        public IPropertyIndex Create(Type valueType, IndexFeatures features)
        {
            Interlocked.Increment(ref Created);
            return ManagedPropertyIndexFactory.Instance.Create(valueType, features);
        }
    }

    private sealed class ResidentProbe : IResidentStoreFactory
    {
        public int Created;
        public IResidentStore<TRecord> Create<TRecord>() where TRecord : class, IResidentRecord
        {
            Interlocked.Increment(ref Created);
            return new ResidentStoreFactory().Create<TRecord>();
        }
    }

    private sealed class FileProbe : IFileRecordReader, IFileProposalWriter
    {
        public int Reads;
        public int Writes;

        public ValueTask<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Reads);
            return FileRecordStorage.Instance.OpenReadAsync(path, cancellationToken);
        }

        public Stream CreateProposal(string path, int bufferSize, bool writeThrough)
        {
            Interlocked.Increment(ref Writes);
            return FileRecordStorage.Instance.CreateProposal(path, bufferSize, writeThrough);
        }

        public ValueTask WriteProposalAsync(string path, ReadOnlyMemory<byte> payload, bool writeThrough, CancellationToken token)
        {
            Interlocked.Increment(ref Writes);
            return FileRecordStorage.Instance.WriteProposalAsync(path, payload, writeThrough, token);
        }
    }
}
