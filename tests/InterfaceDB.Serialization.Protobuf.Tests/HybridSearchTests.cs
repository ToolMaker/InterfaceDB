// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using InterfaceDB.Serialization.Protobuf;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Serialization.Protobuf;

public sealed partial class StringFieldTests
{
    private static readonly string First = string.Concat(Enumerable.Repeat("rabbit in the forest ", 100));
    private static MultiIndexQuery<IArticle> Hybrid => new MultiIndexQuery<IArticle>()
        .Where(x => x.Category == "visible")
        .Exact(x => x.Text, First)
        .FullText(x => x.Text, "forest rabbit")
        .Vector(x => x.Text, "wild bunny", 2);

    [TestMethod]
    [DataRow(ContractRepositoryType.Memory, false, false, VectorMetric.CosineSimilarity)]
    [DataRow(ContractRepositoryType.Memory, true, true, VectorMetric.EuclideanDistance)]
    [DataRow(ContractRepositoryType.SegmentCore, false, true, VectorMetric.CosineSimilarity)]
    [DataRow(ContractRepositoryType.SegmentCore, true, false, VectorMetric.EuclideanDistance)]
    [DataRow(ContractRepositoryType.AtlasCore, false, false, VectorMetric.EuclideanDistance)]
    [DataRow(ContractRepositoryType.AtlasCore, true, true, VectorMetric.CosineSimilarity)]
    [DataRow(ContractRepositoryType.FileSystem, false, false, VectorMetric.CosineSimilarity)]
    [DataRow(ContractRepositoryType.FileSystem, true, true, VectorMetric.EuclideanDistance)]
    public async Task HybridSearchHonorsAuthorizationAndCommit(ContractRepositoryType engine, bool protobuf,
        bool rank, VectorMetric metric)
    {
        using var fixture = new Articles(engine, protobuf, metric, rank);
        await using var first = fixture.Open();
        var db = first.GetRequiredKeyedService<IRepository<IArticle>>("articles");
        await db.InitializeAsync();
        await Seed(db);
        var model = fixture.Provider;
        int count = model.Count;
        Assert.IsTrue(count is 3 or 4, $"Expected one embedding per distinct text or row. Actual {count}.");
        Assert.AreEqual(0, fixture.Codec.Expansions);
        Assert.AreEqual(2, fixture.Codec.Packs); // Only A and D exceed the compression threshold.

        var stream = db.SearchIndexesAsync(Hybrid);
        Assert.AreEqual(SearchIndexMode.FullText | SearchIndexMode.Exact | SearchIndexMode.Vector, stream.RequestedIndexes);
        Assert.IsFalse(stream.Plan.Contains("rabbit", StringComparison.Ordinal));
        Assert.IsFalse(stream.Plan.Contains("visible", StringComparison.Ordinal));
        Assert.AreEqual(0, fixture.Ranker.Count);
        var page = await stream.ToGroupsAsync();
        Assert.AreEqual(3, page.Combined.Count);
        Assert.AreEqual(1, page.Exact.Count);
        Assert.AreEqual(2, page.FullText.Count);
        Assert.AreEqual(2, page.Vector.Count);
        CollectionAssert.AreEquivalent(new[] { "A", "B" }, page.FullText.Select(x => x.Entity.Title).ToArray());
        CollectionAssert.AreEqual(new[] { "A", "C" }, page.Vector.Select(x => x.Entity.Title).ToArray());
        var a = page.Exact.Single();
        Assert.AreEqual("A", a.Entity.Title);
        Assert.AreSame(a, page.FullText.Single(x => x.Entity.Title == "A"));
        Assert.AreSame(a, page.Vector[0]);
        Assert.AreSame(a, page.Combined[0]);
        Assert.AreEqual(3, a.Matches.Count);
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, a.Matches.Select(x => x.Clause).ToArray());
        Assert.AreEqual(1, a.Matches[2].NativeRank);
        Assert.AreEqual(metric, a.Matches[2].Metric);
        Assert.AreEqual(metric == VectorMetric.CosineSimilarity ? 1d : 0d, a.Matches[2].NativeScore!.Value, 1e-6);
        Assert.AreEqual(rank ? 1 : 0, fixture.Ranker.Count);
        if (rank)
        {
            Assert.AreEqual(3, fixture.Ranker.LastCandidates);
            Assert.AreEqual(3d, a.Score);
            Assert.AreEqual(1, a.Rank);
        }
        else Assert.IsTrue(page.Combined.All(r => r.Score is null && r.Rank is null));
        Assert.AreEqual(count + 1, model.Count);
        Assert.AreEqual(0, fixture.Codec.Expansions, "Indexed search opened a stored body.");

        var second = await db.SearchIndexesAsync(Hybrid with { Limit = 1, Offset = 1 }).ToGroupsAsync();
        Assert.AreEqual(page.Combined[1].Entity.Title, second.Combined.Single().Entity.Title);
        var words = new MultiIndexQuery<IArticle>().Where(x => x.Category == "visible").FullText(x => x.Text, "rab* forest");
        count = model.Count;
        Assert.AreEqual(2, (await db.SearchIndexesAsync(words).ToGroupsAsync()).Combined.Count);
        Assert.AreEqual(count, model.Count, "A plain word search ran an embedding.");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await db.SearchIndexesAsync(words with { Limit = 1, MaximumCandidates = 1 }).ToGroupsAsync());
        using var cancelled = new CancellationTokenSource();
        var pending = db.SearchIndexesAsync(words, cancelled.Token);
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await pending.ToGroupsAsync());

        var stale = await db.QuerySingleAsync(x => x.Title == "A");
        a.Entity.Title = "A2";
        var edited = await db.SaveAsync(a.Entity);
        Assert.AreEqual(count, model.Count, "Re-embedded an unchanged field.");
        Assert.AreEqual(0, fixture.Codec.Expansions);
        Assert.AreEqual(2, fixture.Codec.Packs); // Only A and D exceed the compression threshold.
        stale.Text = "discarded change";
        await Assert.ThrowsExactlyAsync<WriteConflictException<IArticle>>(() => db.SaveAsync(stale).AsTask());
        var discarded = new MultiIndexQuery<IArticle>().FullText(x => x.Text, "discarded");
        Assert.AreEqual(0, (await db.SearchIndexesAsync(discarded).ToGroupsAsync()).Combined.Count);
        edited.Text = "private provider failure";
        model.Fail = true;
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => db.SaveAsync(edited).AsTask());
        Assert.IsFalse(failure.ToString().Contains("private provider failure", StringComparison.Ordinal));
        model.Fail = false;
        Assert.AreEqual(2, (await db.SearchIndexesAsync(words).ToGroupsAsync()).Combined.Count);
        edited.Text = "swim in the lake";
        await db.SaveAsync(edited);
        Assert.IsTrue(await db.DeleteAsync(page.Vector[1].Entity));
        Assert.AreEqual("B", (await db.SearchIndexesAsync(words).ToGroupsAsync()).Combined.Single().Entity.Title);
        var expected = await db.SearchIndexesAsync(Hybrid).ToGroupsAsync();
        Assert.AreEqual(2, expected.Combined.Count);
        Assert.AreEqual(0, expected.Exact.Count);
        if (engine == ContractRepositoryType.Memory) return;
        await first.DisposeAsync();
        count = model.Count;
        int expansions = fixture.Codec.Expansions;
        await using (var next = fixture.Open())
        {
            var reopened = next.GetRequiredKeyedService<IRepository<IArticle>>("articles");
            await reopened.InitializeAsync();
            if (engine != ContractRepositoryType.FileSystem)
            {
                Assert.AreEqual(count, model.Count, "A current catalog should not re-embed.");
                Assert.AreEqual(expansions, fixture.Codec.Expansions, "A current catalog opened source bodies.");
            }
            var after = await reopened.SearchIndexesAsync(Hybrid).ToGroupsAsync();
            CollectionAssert.AreEqual(expected.Combined.Select(r => r.Entity.Title).ToArray(),
                after.Combined.Select(r => r.Entity.Title).ToArray());
            Assert.AreEqual("B", after.FullText.Single().Entity.Title);
            model.Model = model.Model with { Version = "2" };
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await reopened.SearchIndexesAsync(Hybrid).ToGroupsAsync());
        }
        await using var changed = fixture.Open();
        count = model.Count;
        var rebuilt = changed.GetRequiredKeyedService<IRepository<IArticle>>("articles");
        await rebuilt.InitializeAsync();
        Assert.AreEqual(count + 3, model.Count, "A model change must rebuild the three remaining records.");
        Assert.AreEqual(2, (await rebuilt.SearchIndexesAsync(Hybrid).ToGroupsAsync()).Combined.Count);
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.SegmentCore, true)]
    [DataRow(ContractRepositoryType.AtlasCore, false)]
    public async Task CatalogKeyRotationAndStaleOrMissingCopiesRespectCommittedRecords(ContractRepositoryType engine, bool protobuf)
    {
        using var fixture = new Articles(engine, protobuf, VectorMetric.CosineSimilarity, false);
        var words = new MultiIndexQuery<IArticle>().Where(x => x.Category == "visible").FullText(x => x.Text, "rabbit forest");
        await using (var seed = fixture.Open())
        {
            var db = seed.GetRequiredKeyedService<IRepository<IArticle>>("articles");
            await db.InitializeAsync();
            await Seed(db);
        }
        string Checkpoint() => Directory.GetFiles(fixture.Root, "catalog-protected-*.idbsidx", SearchOption.AllDirectories).Single();
        var path = Checkpoint();
        byte[] prior = File.ReadAllBytes(path);
        int count = fixture.Provider.Count;
        fixture.Keys.Active = "new";
        await using (var connection = fixture.Open())
        {
            var db = connection.GetRequiredKeyedService<IRepository<IArticle>>("articles");
            await db.InitializeAsync();
            Assert.AreEqual(2, (await db.SearchIndexesAsync(words).ToGroupsAsync()).Combined.Count);
            Assert.AreEqual(count, fixture.Provider.Count);
            Assert.AreEqual(0, fixture.Codec.Expansions);
        }
        byte[] rotated = File.ReadAllBytes(path);
        Assert.IsFalse(rotated.SequenceEqual(prior));
        Assert.IsTrue(rotated.AsSpan().StartsWith("IDBE"u8));
        Assert.IsTrue(rotated.AsSpan().IndexOf("new"u8) >= 0);
        await using (var connection = fixture.Open())
        {
            var db = connection.GetRequiredKeyedService<IRepository<IArticle>>("articles");
            await db.InitializeAsync();
            var story = await db.QuerySingleAsync(x => x.Title == "A");
            story.Text = "ocean";
            await db.SaveAsync(story);
        }
        foreach (var stale in new[] { true, false })
        {
            if (stale) File.WriteAllBytes(path, rotated);
            else File.Delete(path);
            count = fixture.Provider.Count;
            await using var next = fixture.Open();
            var db = next.GetRequiredKeyedService<IRepository<IArticle>>("articles");
            await db.InitializeAsync();
            Assert.AreEqual(count + 4, fixture.Provider.Count);
            Assert.AreEqual("B", (await db.SearchIndexesAsync(words).ToGroupsAsync()).Combined.Single().Entity.Title);
            Assert.AreEqual("A", (await db.SearchIndexesAsync(new MultiIndexQuery<IArticle>()
                .FullText(x => x.Text, "ocean")).ToGroupsAsync()).Combined.Single().Entity.Title);
            Assert.IsTrue(File.ReadAllBytes(Checkpoint()).AsSpan().StartsWith("IDBE"u8));
        }
        fixture.Keys.DenyAccess = true;
        await using (var denied = fixture.Open())
        {
            var db = denied.GetRequiredKeyedService<IRepository<IArticle>>("articles");
            await Assert.ThrowsAsync<System.Security.Cryptography.CryptographicException>(() => db.InitializeAsync().AsTask());
            await Assert.ThrowsAsync<System.Security.Cryptography.CryptographicException>(async () =>
                await db.SearchIndexesAsync(words).ToGroupsAsync());
        }
        fixture.Keys.DenyAccess = false;
        await using var final = fixture.Open();
        var restored = final.GetRequiredKeyedService<IRepository<IArticle>>("articles");
        Assert.AreEqual("ocean", (await restored.QuerySingleAsync(x => x.Title == "A")).Text);
    }

    private static async Task Seed(IRepository<IArticle> db)
    {
        await db.SaveManyAsync(new Article[]
        {
            new() { Title = "A", Text = First },
            new() { Title = "B", Text = "forest rabbit on a hill" },
            new() { Title = "C", Text = "a hare in the woods" },
            new() { Title = "D", Text = First, Category = "restricted" }
        });
    }

    private sealed class Articles(ContractRepositoryType engine, bool protobuf, VectorMetric metric, bool rank) : IDisposable
    {
        private static readonly string Scratch = OperatingSystem.IsWindows() ? @"C:\Temp\InterfaceDB-StringFields"
            : Path.Combine(Path.GetTempPath(), "InterfaceDB-StringFields");
        internal readonly string Root = Path.Combine(Scratch, Guid.NewGuid().ToString("N"));
        internal readonly Keys Keys = new();
        internal readonly CountingCompressor Codec = new();
        internal readonly FixtureModel Provider = new(metric);
        internal readonly Ranker Ranker = new();

        internal ServiceProvider Open(bool enableModel = true, IWriteConflictStrategy<IArticle>? conflicts = null,
            StorageObjectCacheMode cacheMode = StorageObjectCacheMode.MetadataOnly, IVectorIndexFactory? vectors = null)
        {
            var config = new ArticleConfig(Root, engine, conflicts is not null, cacheMode);
            var services = new ServiceCollection();
            IEncryptor encryption = conflicts is null ? new AesGcmEncryptor(Keys) : new RequireContext(new(Keys));
            if (conflicts is not null) services.AddKeyedSingleton<IWriteConflictStrategy<IArticle>>("articles", conflicts);
            IBoundedRevisionObjectSerializer<IArticle> serializer = protobuf ?
                new ProtobufSchema<IArticle>().Map<Article>("article", (1, "Title"), (2, "Text"), (3, "Category")).Build()
                : new BinaryObjectSerializer<IArticle>();
            services.AddKeyedSingleton<IStorageCompressor>("articles", Codec);
            services.AddKeyedSingleton<IObjectSerializer<IArticle>>("articles", new EncryptingObjectSerializer<IArticle>(serializer, encryption));
            services.AddKeyedSingleton<IEncryptor>("articles", encryption);
            if (enableModel) services.AddKeyedSingleton<ITextEmbeddingProvider>("articles", Provider);
            if (rank) services.AddKeyedSingleton<IMultiIndexRanker>("articles", Ranker);
            if (vectors is not null) services.AddKeyedSingleton<IVectorIndexFactory>("articles", vectors);
            switch (engine)
            {
                case ContractRepositoryType.SegmentCore: services.AddSegmentCoreRepository(config); break;
                case ContractRepositoryType.AtlasCore: services.AddAtlasCoreRepository(config); break;
                case ContractRepositoryType.Memory: services.AddMemoryRepository(config); break;
                case ContractRepositoryType.FileSystem: services.AddFileRepository(config); break;
                default: throw new ArgumentOutOfRangeException(nameof(engine));
            }
            return services.BuildServiceProvider();
        }
        public void Dispose()
        {
            if (Directory.Exists(Root)) DeleteOwned(new(Root), Path.GetFullPath(Scratch) + Path.DirectorySeparatorChar);
        }
    }

    private sealed class FixtureModel(VectorMetric metric) : ITextEmbeddingProvider
    {
        internal int Count;
        internal bool Fail;
        public bool SupportsProtectedInput => true;
        public EmbeddingModel Model { get; set; } = new("LocalFixture", "1", 2, metric);
        public ReadOnlyMemory<float> Embed(string text, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Fail) throw new ArgumentException(text);
            Interlocked.Increment(ref Count);
            return text switch
            {
                "wild bunny" => new float[] { 1, 0 },
                "a hare in the woods" => new float[] { 1, .05f },
                _ when text == First => new float[] { 1, 0 },
                _ => new float[] { 0, 1 }
            };
        }
    }

    private sealed class Ranker : IMultiIndexRanker
    {
        public int Count, LastCandidates;
        public IReadOnlyList<double> Score(IReadOnlyList<IReadOnlyList<IndexMatch>> rows, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Count++;
            LastCandidates = rows.Count;
            return rows.Select(row => (double)row.Count).ToArray();
        }
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface IArticle : IStoredContract<IArticle>
    {
        [SearchIndex] string Title { get; set; }
        [SearchIndex] string Category { get; set; }
#pragma warning disable IDB008 // Explicitly exercise opt-in for all three protected search modes.
        [CompressedStorageField, EncryptedStorageField(AllowSearchIndex = true, CacheDecryptedString = true)]
        [SearchIndex(SearchIndexMode.Exact | SearchIndexMode.FullText | SearchIndexMode.Vector)]
        string Text { get; set; }
#pragma warning restore IDB008
    }
    public sealed class Article : IArticle
    {
        public string Title { get; set; } = "";
        public string Category { get; set; } = "visible";
        public string Text { get; set; } = "";
        public IObjectEnvelope<IArticle>? Envelope { get; private set; }
    }
    private sealed record ArticleConfig(string DataRoot, ContractRepositoryType RepositoryType, bool Notify = false,
        StorageObjectCacheMode CacheMode = StorageObjectCacheMode.MetadataOnly) : IDbContractConfigDto<IArticle>
    {
        public string EnvelopeDICacheKey => "articles";
        public string ContractName => "Article";
        public string FileExtension => ".bin";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? ActiveVersion => "1.0.0";
        public StoragePolicy StoragePolicy => new() { ObjectCacheMode = CacheMode,
            UsePersistentSearchIndexCatalog = true,
            SearchIndexStartup = InterfaceDB.Engine.Indexes.IndexStartupStrategy.ValidateAndRepair, WatchStorageChanges = false, RepositoryNotifications = Notify ? new() : null };
    }
}
