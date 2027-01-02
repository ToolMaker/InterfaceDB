// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Embedded;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using InterfaceDB.Serialization.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using global::ProtoBuf.Meta;

namespace InterfaceDB.Development.Tests.Serialization.Protobuf;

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

    [TestMethod]
    [DataRow(false, true, false, true)]
    [DataRow(true, false, true, false)]
    [DataRow(true, true, false, false)]
    [DataRow(true, true, true, true)]
    public async Task RelationshipsJoinIndependentProvidersAndFormatsWithExactMultiplicity(
        bool leftAtlas, bool rightAtlas, bool leftProtobuf, bool rightProtobuf)
    {
        var scratch = OperatingSystem.IsWindows() ? @"C:\Temp\InterfaceDBProtobufTests" : Path.Combine(Path.GetTempPath(), "InterfaceDBProtobufTests");
        var root = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var services = new ServiceCollection();
            Register(services, new Config(Path.Combine(root, "a"), leftAtlas, StorageObjectCacheMode.StrongObject, "a"), leftProtobuf);
            Register(services, new Config(Path.Combine(root, "b"), rightAtlas, StorageObjectCacheMode.WeakObject, "b", "2.0.0"), rightProtobuf);
            services.AddRelationship<IIndexedRow, IIndexedRow, int>("codes", "a", "b", a => a.Code, b => b.Code);
            var rows = Enumerable.Range(0, 140).Select(i => (IIndexedRow)new RowA { Code = i % 21, Name = $"A{i}" }).ToArray();
            var refs = Enumerable.Range(0, 66).Select(i => (IIndexedRow)new RowB { Code = i % 19, Name = $"B{i}" }).ToArray();
            foreach (var seed in new[] { true, false })
            {
                await using var db = services.BuildServiceProvider();
                using var scope = db.CreateScope();
                var link = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<IIndexedRow, IIndexedRow, int>>("codes");
                var left = db.GetRequiredKeyedService<IEnvelopeRepository<IIndexedRow>>("a");
                var right = db.GetRequiredKeyedService<IEnvelopeRepository<IIndexedRow>>("b");
                if (seed)
                {
                    Assert.IsEmpty(await link.JoinAsync().ToListAsync());
                    await left.WriteManyAsync(rows);
                    await right.WriteManyAsync(refs);
                }
                var query = from a in link.Source
                            where a.Code >= 4 && a.Code <= 16
                            join b in link.Target.Where(b => b.Code == 7 || b.Code == 12)
                                on a.Code equals b.Code
                            select (a.Name, b.Name);
                var expected = rows.Where(a => a.Code >= 4 && a.Code <= 16)
                    .Join(refs.Where(b => b.Code is 7 or 12), a => a.Code, b => b.Code, (a, b) => (a.Name, b.Name)).ToArray();
                CollectionAssert.AreEquivalent(expected, (await query.ToListAsync()).ToArray());
                Assert.AreEqual(14, await link.WhereRelatedAsync(null, b => b.Code == 7 || b.Code == 12).CountAsync());
                if (seed) continue;
                var pair = await link.JoinAsync(a => a.Name == "A7", b => b.Name == "B7").SingleAsync();
                pair.Source.Code = 11;
                await left.WriteAsync(pair.Source);
                Assert.AreEqual(0, await link.JoinAsync(a => a.Name == "A7", b => b.Name == "B7").CountAsync());
                Assert.IsTrue(await right.DeleteAsync(pair.Target));
                Assert.AreEqual(0, await link.JoinAsync(null, b => b.Name == "B7").CountAsync());
            }
        }
        finally
        {
            if (Path.GetDirectoryName(Path.GetFullPath(root)) == Path.GetFullPath(scratch)
                && Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task AttributedLinksReuseTheRegisteredSerializersAcrossAtlasAndSegmentCore(bool sourceAtlas, bool sourceProtobuf)
    {
        var scratch = OperatingSystem.IsWindows() ? @"C:\Temp\InterfaceDBProtobufTests" : Path.Combine(Path.GetTempPath(), "InterfaceDBProtobufTests");
        var root = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var services = new ServiceCollection();
            var source = new LinkConfig(Path.Combine(root, "source"), sourceAtlas);
            if (sourceProtobuf)
            {
                var model = RuntimeTypeModel.Create();
                model.Add(typeof(Link), false).Add(1, nameof(Link.Key));
                services.AddKeyedSingleton<IObjectSerializer<ILink>>(source.EnvelopeDICacheKey,
                    new ProtobufObjectSerializer<ILink>(model, new Dictionary<string, Type> { ["link"] = typeof(Link) }));
            }
            else
                services.AddKeyedSingleton<IObjectSerializer<ILink>>(source.EnvelopeDICacheKey,
                    new BinaryObjectSerializer<ILink>(runtimeTypeAllowlist: new(typeof(Link))));

            if (sourceAtlas) services.AddAtlasCoreRepository<ILink>(source);
            else services.AddSegmentCoreRepository<ILink>(source);
            Register(services, new Config(Path.Combine(root, "target"), !sourceAtlas,
                StorageObjectCacheMode.StrongObject, "rows"), !sourceProtobuf);
            foreach (var seed in new[] { true, false })
            {
                await using var db = services.BuildServiceProvider();
                await using var scope = db.CreateAsyncScope();
                var match = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<ILink, IIndexedRow, int>>("Key");
                var links = db.GetRequiredKeyedService<IRepository<ILink>>("links");
                var rows = db.GetRequiredKeyedService<IRepository<IIndexedRow>>("rows");
                if (seed)
                {
                    await links.SaveAsync(new Link { Key = 9 });
                    await rows.SaveAsync(new RowA { Code = 9, Name = "matched" });
                }
                var item = await match.JoinAsync().SingleAsync();
                Assert.AreEqual("matched", item.Target.Name);
                if (seed) continue;
                item.Source.Key = 7;
                await links.SaveAsync(item.Source);
                Assert.IsEmpty(await match.JoinAsync().ToListAsync());
                await rows.SaveAsync(new RowB { Code = 7, Name = "changed" });
                Assert.AreEqual("changed", (await match.JoinAsync().SingleAsync()).Target.Name);
            }
        }
        finally
        {
            if (Path.GetDirectoryName(Path.GetFullPath(root)) == Path.GetFullPath(scratch)
                && Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(MemoryWriteMode.WriteBehind, true)]
    [DataRow(MemoryWriteMode.WriteThrough, false)]
    public async Task MemoryJoinsRespectSerializerBoundariesAndRestartWithAtlas(MemoryWriteMode mode, bool memoryProtobuf)
    {
        var parent = OperatingSystem.IsWindows() ? @"C:\Temp\InterfaceDBProtobufTests" : Path.Combine(Path.GetTempPath(), "InterfaceDBProtobufTests");
        var root = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        try
        {
            var services = new ServiceCollection();
            Register(services, new Config(root, true, StorageObjectCacheMode.MetadataOnly, "atlas"), !memoryProtobuf);
            var serializer = CreateSerializer(memoryProtobuf);
            services.AddKeyedSingleton("rows", serializer);
            services.AddMemoryRepository<IIndexedRow>("rows", new() { Mode = mode, BackingRepositories = ["atlas"] });
            services.AddMemoryRepository<ILink>("links");
            // Exercise both automatic discovery and manual selection of the same primary.
            if (memoryProtobuf)
                services.AddRelationship<ILink, IIndexedRow, int>("Key", "links", "rows", item => item.Key, item => item.Code);
            foreach (var seed in new[] { true, false })
            {
                await using var db = services.BuildServiceProvider(validateScopes: true);
                await using var scope = db.CreateAsyncScope();
                var relationship = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<ILink, IIndexedRow, int>>("Key");
                var rows = db.GetInterfaceDbRepository<IIndexedRow>("rows");
                Assert.AreSame(rows, db.GetRequiredService<IRepository<IIndexedRow>>());
                Assert.AreSame(serializer, db.GetRequiredKeyedService<IObjectSerializer<IIndexedRow>>("rows"));
                await db.GetInterfaceDbRepository<ILink>("links").SaveAsync(new Link { Key = 5 });
                if (seed)
                    await rows.SaveManyAsync([new RowA { Code = 5, Name = "kept" }, new RowB { Code = 6, Name = "other" }]);
                var result = await relationship.JoinAsync().SingleAsync();
                Assert.AreEqual("kept", result.Target.Name);
                Assert.IsInstanceOfType<RowB>(await rows.SearchFirstAsync(item => item.Code == 6));
                if (!seed)
                {
                    result.Target.Code = 7;
                    var updated = await rows.SaveAsync(result.Target);
                    Assert.IsEmpty(await relationship.JoinAsync().ToListAsync());
                    Assert.IsTrue(await rows.DeleteAsync(updated));
                }
                await db.GetRequiredKeyedService<IMemoryRepositoryControl<IIndexedRow>>("rows").FlushAsync();
                Assert.AreEqual(seed ? 2 : 1, await db.GetInterfaceDbRepository<IIndexedRow>("atlas").QueryManyAsync(_ => true).CountAsync());
            }
        }
        finally
        {
            if (Path.GetDirectoryName(Path.GetFullPath(root)) == Path.GetFullPath(parent) && Directory.Exists(root))
                DeleteOwned(new DirectoryInfo(root));
        }

        static void DeleteOwned(DirectoryInfo folder)
        {
            if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Unexpected link.");
            foreach (var child in folder.EnumerateDirectories()) DeleteOwned(child);
            foreach (var file in folder.EnumerateFiles()) file.Delete();
            folder.Delete();
        }
    }

    private static ServiceProvider Build(Config config, bool protobuf)
    {
        var services = new ServiceCollection();
        Register(services, config, protobuf);
        return services.BuildServiceProvider();
    }

    private static IObjectSerializer<IIndexedRow> CreateSerializer(bool protobuf)
    {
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
        return serializer;
    }

    private static void Register(ServiceCollection services, Config config, bool protobuf)
    {
        var serializer = CreateSerializer(protobuf);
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
    }

    private sealed class Config(string root, bool atlas, StorageObjectCacheMode mode, string alias = "batched",
        string version = "1.0.0") : IDbContractConfigDto<IIndexedRow>
    {
        public string EnvelopeDICacheKey => alias;
        public string ContractName => "IndexedRow";
        public string FileExtension => ".batch";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? DataRoot => root;
        public string? ActiveVersion => version;
        public ContractRepositoryType RepositoryType => atlas ? ContractRepositoryType.AtlasCore : ContractRepositoryType.SegmentCore;
        public StoragePolicy StoragePolicy => StoragePolicy.Default with
        {
            ObjectCacheMode = mode, MaxReadConcurrency = 2, RaiseNotifications = false
        };
    }

    private sealed class LinkConfig(string root, bool atlas) : IDbContractConfigDto<ILink>
    {
        public string EnvelopeDICacheKey => "links";
        public string ContractName => nameof(ILink);
        public string FileExtension => ".batch";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string DataRoot => root;
        public string ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => atlas ? ContractRepositoryType.AtlasCore : ContractRepositoryType.SegmentCore;
        public StoragePolicy StoragePolicy => StoragePolicy.Default with { RaiseNotifications = false };
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface ILink : IStoredContract<ILink>
    {
        [StorageRelationship(typeof(IIndexedRow), nameof(IIndexedRow.Code))]
        int Key { get; set; }
    }

    public sealed class Link : ILink
    {
        public int Key { get; set; }
        public IObjectEnvelope<ILink>? Envelope { get; set; }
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
