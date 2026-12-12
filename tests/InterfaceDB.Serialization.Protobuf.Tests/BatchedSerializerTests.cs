using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Serialization;
using Idb.Serialization.Protobuf;
using Idb.Storage.AtlasCore;
using Idb.Storage.SegmentCore;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf.Meta;

namespace InterfaceDB.Serialization.Protobuf.Tests;

[TestClass]
public sealed class BatchedSerializerTests
{
    [TestMethod]
    [DataRow(false, false, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(false, true, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(true, false, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(true, true, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(false, true, StorageObjectCacheMode.StrongObject)]
    [DataRow(true, true, StorageObjectCacheMode.StrongObject)]
    [DataRow(false, true, StorageObjectCacheMode.WeakObject)]
    [DataRow(true, true, StorageObjectCacheMode.WeakObject)]
    public async Task ConcurrentPolymorphicReadsPreserveOrderIsolationAndCancellationAfterReopen(
        bool atlas, bool protobuf, StorageObjectCacheMode mode)
    {
        var scratch = OperatingSystem.IsWindows() ? @"C:\Temp\InterfaceDBProtobufTests" : Path.Combine(Path.GetTempPath(), "InterfaceDBProtobufTests");
        var root = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        const int count = 620;
        var options = new Config(root, atlas, mode);
        try
        {
            string[] keys;
            await using (var writer = Build(options, protobuf))
            {
                var store = writer.GetRequiredKeyedService<IEnvelopeRepository<IIndexedRow>>(options.EnvelopeDICacheKey);
                var rows = await store.WriteManyAsync(Enumerable.Range(0, count).Select(i => i % 2 == 0
                    ? (IIndexedRow)new RowA { Code = i, Name = $"Test {i}" }
                    : new RowB { Code = i, Name = $"Test {i}" }));
                keys = rows.Select(row => row.Envelope!.EnvelopeCacheKey).ToArray();
            }
            await using var provider = Build(options, protobuf);
            var repository = provider.GetRequiredKeyedService<IRepository<IIndexedRow>>(options.EnvelopeDICacheKey);
            var envelopes = provider.GetRequiredKeyedService<IEnvelopeRepository<IIndexedRow>>(options.EnvelopeDICacheKey);
            await repository.InitializeAsync();
            var batches = (IBatchedEnvelopeRepository<IIndexedRow>)envelopes;
            var expected = keys.Take(400).Reverse().Append(keys[5]).ToArray();
            var requested = expected.Prepend("missing").ToArray();
            var reads = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => batches.GetPhysicalManyAsync(requested).AsTask()));
            foreach (var read in reads)
            {
                CollectionAssert.AreEqual(expected, read.Select(item => item.EnvelopeCacheKey).ToArray());
                Assert.AreSame(read[394], read[^1]);
                Assert.AreEqual(399, read[0].ObjectInstance!.Code);
                read[0].ObjectInstance!.Code = -1;
            }
            var seen = new HashSet<int>();
            await foreach (var row in repository.SearchManyAsync(item => item.Code >= 0))
            {
                Assert.IsTrue(seen.Add(row.Code));
                Assert.IsTrue(row.Envelope!.RevisionTimestampUtcMicroseconds > 0);
                Assert.AreEqual(row.Code % 2 == 0 ? typeof(RowA) : typeof(RowB), row.GetType());
                Assert.AreEqual($"Test {row.Code}", row.Name);
            }
            Assert.HasCount(count, seen);
            using var source = new CancellationTokenSource();
            await using var iterator = repository.SearchManyAsync(item => item.Code >= 0, source.Token).GetAsyncEnumerator();
            Assert.IsTrue(await iterator.MoveNextAsync());
            source.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await iterator.MoveNextAsync());
            GC.KeepAlive(reads);
        }
        finally
        {
            if (Path.GetDirectoryName(Path.GetFullPath(root)) == Path.GetFullPath(scratch)
                && Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(root, recursive: true);
        }
    }

    private static ServiceProvider Build(Config config, bool protobuf)
    {
        var services = new ServiceCollection();
        IObjectSerializer<IIndexedRow> serializer;
        if (protobuf)
        {
            var model = RuntimeTypeModel.Create();
            var types = new Dictionary<string, Type> { ["row-a"] = typeof(RowA), ["row-b"] = typeof(RowB) };
            foreach (var type in types.Values)
                model.Add(type, false).Add(1, nameof(IIndexedRow.Code)).Add(2, nameof(IIndexedRow.Name));
            serializer = new ProtobufObjectSerializer<IIndexedRow>(model, types);
        }
        else serializer = new BinaryObjectSerializer<IIndexedRow>(runtimeTypeAllowlist: new(typeof(RowA), typeof(RowB)));
        Assert.IsTrue(((IParallelEnvelopeDecoder)serializer).SupportsParallelReads);
        services.AddKeyedSingleton(config.EnvelopeDICacheKey, serializer);
        if (config.RepositoryType == ContractRepositoryType.AtlasCore)
            services.AddAtlasCoreRepository<IIndexedRow>(config, new AtlasCoreRepositoryOptions
            {
                HardwareProfile = StorageHardwareProfile.Custom,
                StoreOptions = new AtlasCoreOptions
                {
                    MaximumReadWindowBytes = 4096, MaximumReadGapBytes = 512, MaximumOpenReadHandles = 2
                }
            });
        else
            services.AddSegmentCoreRepository<IIndexedRow>(config, new SegmentCoreRepositoryOptions
            {
                HardwareProfile = StorageHardwareProfile.Custom,
                StoreOptions = new SegmentCoreOptions
                {
                    ReadOptions = new() { MaximumReadWindowBytes = 4096, MaximumReadGapBytes = 512, MaximumOpenReadHandles = 2 }
                }
            });
        return services.BuildServiceProvider();
    }

    private sealed class Config(string root, bool atlas, StorageObjectCacheMode mode) : IDbContractConfigDto<IIndexedRow>
    {
        public string EnvelopeDICacheKey => "batched";
        public string ContractName => "IndexedRow";
        public string FileExtension => ".batch";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? DataRoot => root;
        public string? ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => atlas ? ContractRepositoryType.AtlasCore : ContractRepositoryType.SegmentCore;
        public StoragePolicy StoragePolicy => StoragePolicy.Default with
        {
            ObjectCacheMode = mode, MaxReadConcurrency = 2, RaiseNotifications = false
        };
    }

    [StorageScope(VersionTag = "1.0.0")]
    [SearchIndex]
    public interface IIndexedRow : IStoredContract<IIndexedRow>
    {
        [SearchIndex] int Code { get; set; }
        string Name { get; set; }
    }

    public sealed class RowA : IIndexedRow
    {
        public int Code { get; set; }
        public string Name { get; set; } = "";
        public IObjectEnvelope<IIndexedRow>? Envelope { get; set; }
    }

    public sealed class RowB : IIndexedRow
    {
        public int Code { get; set; }
        public string Name { get; set; } = "";
        public IObjectEnvelope<IIndexedRow>? Envelope { get; set; }
    }
}
