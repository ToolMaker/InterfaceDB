// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using InterfaceDB.Serialization.Protobuf;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Serialization.Protobuf;

public sealed partial class StringFieldTests
{
    [TestMethod]
    [DataRow(ContractRepositoryType.Memory, false, StorageObjectCacheMode.StrongObject)]
    [DataRow(ContractRepositoryType.Memory, true, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(ContractRepositoryType.SegmentCore, false, StorageObjectCacheMode.WeakObject)]
    [DataRow(ContractRepositoryType.SegmentCore, true, StorageObjectCacheMode.StrongObject)]
    [DataRow(ContractRepositoryType.AtlasCore, false, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(ContractRepositoryType.AtlasCore, true, StorageObjectCacheMode.WeakObject)]
    public async Task CompressedIndexHonorsScalarSettingsAndNoChange(ContractRepositoryType engine, bool protobuf,
        StorageObjectCacheMode cache)
    {
        using var owner = new Articles(engine, protobuf, VectorMetric.CosineSimilarity, false);
        var config = new ChapterConfig(owner.Root, engine, new()
        {
            ObjectCacheMode = cache, CaptureSerializedIndexValues = true, UseScalarEnvelopeReads = true,
            UsePersistentSearchIndexCatalog = true,
            SearchIndexStartup = InterfaceDB.Engine.Indexes.IndexStartupStrategy.ValidateAndRepair, SkipUnchangedSaves = true, WatchStorageChanges = false
        });
        ServiceProvider Open()
        {
            var services = new ServiceCollection();
            IBoundedRevisionObjectSerializer<IChapter> serializer = protobuf
                ? new ProtobufSchema<IChapter>().Map<Chapter>("chapter", (1, "Title"), (2, "Body"), (3, "Caption")).Build()
                : new BinaryObjectSerializer<IChapter>(runtimeTypeAllowlist: new(typeof(Chapter)));
            services.AddKeyedSingleton<IStorageCompressor>("chapters", owner.Codec);
            services.AddKeyedSingleton<IObjectSerializer<IChapter>>("chapters", serializer);
            services.AddKeyedSingleton<ITextEmbeddingProvider>("chapters", owner.Provider);
            switch (engine)
            {
                case ContractRepositoryType.SegmentCore: services.AddSegmentCoreRepository(config); break;
                case ContractRepositoryType.AtlasCore: services.AddAtlasCoreRepository(config); break;
                case ContractRepositoryType.Memory: services.AddMemoryRepository(config); break;
                default: throw new ArgumentOutOfRangeException(nameof(engine));
            }
            return services.BuildServiceProvider();
        }

        var query = new MultiIndexQuery<IChapter>().FullText(x => x.Body, "forest rabbit")
            .Vector(x => x.Body, "wild bunny", 1).Exact(x => x.Body, First).FullText(x => x.Caption, "leaf");
        await using var connection = Open();
        var db = connection.GetRequiredKeyedService<IRepository<IChapter>>("chapters");
        await db.InitializeAsync();
        var created = await db.SaveAsync(new Chapter { Title = "one", Body = First, Caption = "leaf" });
        long before = created.Envelope!.RevisionTimestampUtcMicroseconds;
        Assert.AreEqual(1, owner.Provider.Count);
        var unchanged = await db.SaveAsync(created);
        Assert.AreEqual(before, unchanged.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.AreEqual(1, owner.Provider.Count);
        unchanged.Title = "two";
        var changed = await db.SaveAsync(unchanged);
        Assert.IsGreaterThan(before, changed.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.AreEqual(1, owner.Provider.Count);
        Assert.AreEqual(1, owner.Codec.Packs);
        var page = await db.SearchIndexesAsync(query).ToGroupsAsync();
        Assert.AreEqual(4, page.Combined.Single().Matches.Count);
        Assert.AreEqual("two", page.Exact.Single().Entity.Title);
        Assert.AreEqual(0, owner.Codec.Expansions);
        if (engine != ContractRepositoryType.Memory)
        {
            await connection.DisposeAsync();
            await using var next = Open();
            var reopened = next.GetRequiredKeyedService<IRepository<IChapter>>("chapters");
            await reopened.InitializeAsync();
            Assert.AreEqual(2, owner.Provider.Count, "A compatible catalog should restore current embeddings.");
            Assert.AreEqual(0, owner.Codec.Expansions);
            var hit = (await reopened.SearchIndexesAsync(query).ToGroupsAsync()).Combined.Single();
            Assert.AreEqual(4, hit.Matches.Count);
            Assert.AreEqual(0, owner.Codec.Expansions);
            Assert.AreEqual("two", (await reopened.QuerySingleAsync(x => x.Body == First)).Title);
            hit.Entity.Body = null;
            hit.Entity.Caption = "winter";
            await reopened.SaveAsync(hit.Entity);
            Assert.IsEmpty((await reopened.SearchIndexesAsync(query).ToGroupsAsync()).Combined);
            Assert.IsNull((await reopened.QuerySingleAsync(x => x.Title == "two")).Body);
        }
        Assert.AreEqual(First, page.Combined.Single().Entity.Body);
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface IChapter : IStoredContract<IChapter>
    {
        [SearchIndex] string Title { get; set; }
        [CompressedStorageField, SearchIndex(SearchIndexMode.Exact | SearchIndexMode.FullText | SearchIndexMode.Vector)]
        string? Body { get; set; }
        [SearchIndex(SearchIndexMode.FullText)] string Caption { get; set; }
    }
    public sealed class Chapter : IChapter
    {
        public string Title { get; set; } = "";
        public string? Body { get; set; }
        public string Caption { get; set; } = "";
        public IObjectEnvelope<IChapter>? Envelope { get; private set; }
    }
    private sealed record ChapterConfig(string DataRoot, ContractRepositoryType RepositoryType, StoragePolicy StoragePolicy)
        : IDbContractConfigDto<IChapter>
    {
        public string EnvelopeDICacheKey => "chapters";
        public string ContractName => "Chapter";
        public string FileExtension => ".bin";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? ActiveVersion => "1.0.0";
    }
}
