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
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.Protobuf;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Serialization.Protobuf;

public sealed partial class StringFieldTests
{
    [TestMethod]
    [DataRow(ContractRepositoryType.Memory, false)]
    [DataRow(ContractRepositoryType.SegmentCore, false)]
    [DataRow(ContractRepositoryType.AtlasCore, true)]
    [DataRow(ContractRepositoryType.FileSystem, false)]
    public async Task ResolvedTextIsPreparedBeforeCommitAndTitleEditsReusePlainVectors(ContractRepositoryType engine, bool protobuf)
    {
        using var fixture = new Articles(engine, protobuf, VectorMetric.CosineSimilarity, false);
        var config = new BriefConfig(fixture.Root, engine);
        var resolver = new ResolveText();
        var model = new FinalModel();
        ServiceProvider Open()
        {
            var services = new ServiceCollection();
            if (protobuf)
                services.AddKeyedSingleton<IObjectSerializer<IBrief>>("briefs",
                    new ProtobufSchema<IBrief>().Map<Brief>("story", (1, "Title"), (2, "Body")).Build());
            services.AddKeyedSingleton<ITextEmbeddingProvider>("briefs", model);
            services.AddKeyedSingleton<IWriteConflictStrategy<IBrief>>("briefs", resolver);
            switch (engine)
            {
                case ContractRepositoryType.SegmentCore: services.AddSegmentCoreRepository(config, runtimeTypeAllowlist: new(typeof(Brief))); break;
                case ContractRepositoryType.AtlasCore: services.AddAtlasCoreRepository(config, runtimeTypeAllowlist: new(typeof(Brief))); break;
                case ContractRepositoryType.Memory: services.AddMemoryRepository(config); break;
                case ContractRepositoryType.FileSystem: services.AddFileRepository(config); break;
                default: throw new ArgumentOutOfRangeException(nameof(engine));
            }
            return services.BuildServiceProvider();
        }

        await using var first = Open();
        var db = first.GetRequiredKeyedService<IRepository<IBrief>>("briefs");
        await db.InitializeAsync();
        var current = await db.SaveAsync(new Brief { Title = "A", Body = "initial" });
        var stale = await db.QuerySingleAsync(x => x.Title == "A");
        Assert.AreEqual(1, model.Count);
        current.Title = "B";
        await db.SaveAsync(current);
        Assert.AreEqual(1, model.Count, "An unchanged uncompressed string was embedded again.");

        stale.Body = "proposed";
        resolver.Answer = "unavailable";
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => db.SaveAsync(stale).AsTask());
        Assert.AreEqual("initial", (await db.QuerySingleAsync(x => x.Title == "B")).Body);
        var discarded = new MultiIndexQuery<IBrief>().FullText(x => x.Body, "proposed unavailable", WordMatch.Any);
        Assert.IsEmpty((await db.SearchIndexesAsync(discarded).ToGroupsAsync()).Combined);

        resolver.Answer = "accepted";
        var saved = await db.SaveAsync(stale);
        Assert.AreEqual("accepted", saved.Body);
        Assert.IsEmpty((await db.SearchIndexesAsync(discarded).ToGroupsAsync()).Combined);
        var selected = new MultiIndexQuery<IBrief>().FullText(x => x.Body, "accepted").Vector(x => x.Body, "river", 1);
        var hit = (await db.SearchIndexesAsync(selected).ToGroupsAsync()).Combined.Single();
        Assert.AreEqual("accepted", hit.Entity.Body);
        Assert.AreEqual(2, hit.Matches.Count);
        Assert.AreEqual(1d, hit.Matches[1].NativeScore);
        if (engine == ContractRepositoryType.Memory) return;

        await first.DisposeAsync();
        await using var next = Open();
        var reopened = next.GetRequiredKeyedService<IRepository<IBrief>>("briefs");
        await reopened.InitializeAsync();
        int calls = model.Count;
        hit = (await reopened.SearchIndexesAsync(selected).ToGroupsAsync()).Combined.Single();
        hit.Entity.Title = "C";
        await reopened.SaveAsync(hit.Entity);
        Assert.AreEqual(calls + 1, model.Count, "Only the query vector is new.");
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.SegmentCore, false)]
    [DataRow(ContractRepositoryType.AtlasCore, true)]
    [DataRow(ContractRepositoryType.FileSystem, false)]
    [DataRow(ContractRepositoryType.Memory, true)]
    public async Task ProtectedResolutionBindsBothSnapshotsAndPublishesOnlyFinalText(ContractRepositoryType engine, bool protobuf)
    {
        using var fixture = new Articles(engine, protobuf, VectorMetric.CosineSimilarity, false);
        await using var store = fixture.Open(conflicts: new ResolveProtected());
        var repository = store.GetRequiredKeyedService<IRepository<IArticle>>("articles");
        await repository.InitializeAsync();
        var saved = await repository.SaveAsync(new Article { Title = "Draft", Text = "original" });
        var stale = await repository.QuerySingleAsync(x => x.Title == "Draft");
        saved.Title = "Published";
        await repository.SaveAsync(saved);

        var changes = new System.Collections.Concurrent.ConcurrentQueue<RepositoryChange<IArticle>>();
        using var listener = store.GetRequiredKeyedService<IRepositoryNotifications<IArticle>>("articles")
            .SubscribeChanged(change => { changes.Enqueue(change); return ValueTask.CompletedTask; }, x => true);
        await listener.Ready.WaitAsync(TimeSpan.FromSeconds(10));
        stale.Text = "proposed";
        var accepted = await repository.SaveAsync(stale);
        Assert.AreEqual("Published", accepted.Title);
        Assert.AreEqual(First, accepted.Text);
        await listener.WaitForIdleAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(1, changes.Count);
        CollectionAssert.AreEqual(new[] { "Text" }, changes.Single().ChangedProperties.ToArray());
        Assert.AreEqual(First, changes.Single().Entity.Text);
        var combined = (await repository.SearchIndexesAsync(Hybrid).ToGroupsAsync()).Combined.Single();
        Assert.AreEqual(3, combined.Matches.Count);
        Assert.AreEqual(First, combined.Entity.Text);
        var excluded = new MultiIndexQuery<IArticle>().FullText(x => x.Text, "original proposed", WordMatch.Any);
        Assert.IsEmpty((await repository.SearchIndexesAsync(excluded).ToGroupsAsync()).Combined);
    }

    private sealed class ResolveProtected : IWriteConflictStrategy<IArticle>
    {
        public async ValueTask<EnvelopeWriteDecision<IArticle>> DecideAsync(EnvelopeWriteConflict<IArticle> conflict,
            CancellationToken token = default)
        {
            if (conflict.IsInsert || conflict.ExpectedRevision == conflict.CurrentRevision) return new(true);
            var submitted = await conflict.ReadIncomingAsync(token);
            Assert.AreEqual("proposed", submitted.Text);
            var current = (await conflict.ReadCurrentAsync(token))!;
            Assert.AreEqual("original", current.Text);
            current.Text = First;
            return new(true, await conflict.PrepareResolvedAsync(current, token));
        }
    }

    private sealed class RequireContext(AesGcmEncryptor inner) : IContextualEncryptor
    {
        public byte[] Encrypt(ReadOnlySpan<byte> plain) => throw new InvalidOperationException("Missing write context.");
        public byte[] Decrypt(ReadOnlySpan<byte> cipher) => throw new InvalidOperationException("Missing read context.");
        public byte[] Encrypt(ReadOnlySpan<byte> plain, ReadOnlySpan<byte> context) => inner.Encrypt(plain, context);
        public byte[] Decrypt(ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> context) => inner.Decrypt(cipher, context);
        public EncryptionDecryptionResult DecryptWithMetadata(ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> context)
            => inner.DecryptWithMetadata(cipher, context);
    }

    private sealed class ResolveText : IWriteConflictStrategy<IBrief>
    {
        internal string Answer = "";
        public async ValueTask<EnvelopeWriteDecision<IBrief>> DecideAsync(EnvelopeWriteConflict<IBrief> context,
            CancellationToken token = default)
        {
            if (context.IsInsert || context.ExpectedRevision == context.CurrentRevision) return new(true);
            var final = (await context.ReadCurrentAsync(token))!;
            final.Body = Answer;
            return new(true, await context.PrepareResolvedAsync(final, token));
        }
    }

    private sealed class FinalModel : ITextEmbeddingProvider
    {
        public EmbeddingModel Model => new("replacement", "1", 2);
        internal int Count;
        public ReadOnlyMemory<float> Embed(string text, CancellationToken token)
        {
            Count++;
            return text switch
            {
                "unavailable" => throw new InvalidOperationException("Provider unavailable"),
                "accepted" or "river" => new float[] { 1, 0 },
                _ => new float[] { 0, 1 }
            };
        }
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface IBrief : IStoredContract<IBrief>
    {
        [SearchIndex] string Title { get; set; }
        [SearchIndex(SearchIndexMode.FullText | SearchIndexMode.Vector)] string Body { get; set; }
    }
    public sealed class Brief : IBrief
    {
        public string Title { get; set; } = "";
        public string Body { get; set; } = "";
        public IObjectEnvelope<IBrief>? Envelope { get; private set; }
    }
    private sealed record BriefConfig(string DataRoot, ContractRepositoryType RepositoryType) : IDbContractConfigDto<IBrief>
    {
        public string EnvelopeDICacheKey => "briefs";
        public string ContractName => "Brief";
        public string FileExtension => ".bin";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? ActiveVersion => "1.0.0";
        public StoragePolicy StoragePolicy => new() { ObjectCacheMode = StorageObjectCacheMode.MetadataOnly,
            UsePersistentSearchIndexCatalog = true,
            SearchIndexStartup = InterfaceDB.Engine.Indexes.IndexStartupStrategy.ValidateAndRepair, WatchStorageChanges = false,
            CaptureSerializedIndexValues = true, UseScalarEnvelopeReads = true };
    }
}
