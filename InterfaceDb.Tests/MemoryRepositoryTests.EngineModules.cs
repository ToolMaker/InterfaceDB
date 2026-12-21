using Idb.Core.Abstractions.Indexes;
using Idb.Core.Indexes;
using Idb.Core.Reads;
using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Extensions;
using Idb.Storage.Abstractions.Files;
using Idb.Storage.Abstractions.Memory;
using Idb.Storage.Abstractions.Records;
using Idb.Storage.Files;
using Idb.Storage.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDb.Tests;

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

        // The managed planner resolves Default before translating the explicit feature bits.
        foreach (var mode in Enum.GetValues<SearchIndexMode>().Where(mode => mode != SearchIndexMode.Default))
            Assert.AreEqual((int)mode, (int)Enum.Parse<IndexFeatures>(mode.ToString()));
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

    private sealed class DecliningIndexFactory : IPropertyIndexFactory
    {
        public int Declined;
        public int DeclinedRanges;

        public IPropertyIndex Create(Type valueType, IndexFeatures features)
            => new DecliningIndex(ManagedPropertyIndexFactory.Instance.Create(valueType, features), this);

        private sealed class DecliningIndex(IPropertyIndex inner, DecliningIndexFactory probe) : IPropertyIndex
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
            public int? EstimateRange(ObjectRangeQuery query) => inner.EstimateRange(query);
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
