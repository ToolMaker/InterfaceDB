// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

public sealed partial class BlockRepositoryTests
{
    [TestMethod]
    [DataRow("Titan", false, StorageObjectCacheMode.WeakObject)]
    [DataRow("Titan", true, StorageObjectCacheMode.MetadataOnly)]
    [DataRow("Orion", false, StorageObjectCacheMode.StrongObject)]
    [DataRow("Orion", true, StorageObjectCacheMode.WeakObject)]
    public async Task IndexedStoriesSurviveCommitAndRestart(string store, bool protobuf, StorageObjectCacheMode cache)
    {
        using var root = new ScratchDirectory();
        var settings = Policy(cache) with { UseScalarEnvelopeReads = true };
        var config = new StoryConfig(root.Path, settings);
        var model = new StoryModel();
        var encryption = new AesGcmEncryptor(new FixedKey());
        ServiceProvider Open()
        {
            var services = new ServiceCollection();
            services.AddSingleton<ITextEmbeddingProvider>(model);
            if (protobuf)
            {
                var codec = new ProtobufSchema<IBook>().Map<Book>("book", (1, "Title"), (2, "Text")).Build();
                services.AddKeyedSingleton<IObjectSerializer<IBook>>("books",
                    new EncryptingObjectSerializer<IBook>(codec, encryption));
            }
            if (store == "Orion")
                services.AddOrderedTreeRepository(config, storagePolicy: settings, encryptor: encryption, runtimeTypeAllowlist: new(typeof(Book)));
            else
                services.AddTitanRepository(config, storagePolicy: settings,
                    encryptor: encryption, runtimeTypeAllowlist: new(typeof(Book)));
            return services.BuildServiceProvider(true);
        }

        var body = string.Concat(Enumerable.Repeat("forest rabbit ", 512));
        var query = new MultiIndexQuery<IBook>().FullText(x => x.Text, "rabbit forest").Vector(x => x.Text, "forest", 1);
        await using (var connection = Open())
        {
            var db = connection.GetRequiredKeyedService<IRepository<IBook>>("books");
            await db.InitializeAsync();
            await db.SaveManyAsync([new Book { Title = "A", Text = body }, new Book { Title = "B", Text = "river" }]);
            Assert.AreEqual(2, model.Count);
            var results = await db.SearchIndexesAsync(query).ToGroupsAsync();
            var article = results.Combined.Single().Entity;
            Assert.AreSame(article, results.FullText.Single().Entity);
            Assert.AreSame(article, results.Vector.Single().Entity);
            var bytes = article.Envelope!.EncryptedFields["Text"].Ciphertext.ToArray();
            article.Title = "edited";
            var saved = await db.SaveAsync(article);
            CollectionAssert.AreEqual(bytes, saved.Envelope!.EncryptedFields["Text"].Ciphertext);
            Assert.AreEqual(3, model.Count, "The title edit must reuse its vector.");
            Assert.AreEqual(body, saved.Text);
        }
        await using var reopened = Open();
        var restored = reopened.GetRequiredKeyedService<IRepository<IBook>>("books");
        await restored.InitializeAsync();
        Assert.AreEqual(5, model.Count, "These providers rebuild live indexes at startup.");
        var hit = (await restored.SearchIndexesAsync(query).ToGroupsAsync()).Combined.Single();
        Assert.AreEqual("edited", hit.Entity.Title);
        Assert.AreEqual(body, hit.Entity.Text);

        ValueTask<IMultiIndexPage<IBook>> Read(string? token = null) => restored.QueryPageAsync(
            branches: [x => x.Text.SimilarTo("forest", 2), x => x.Text.FullText("rabbit")],
            pageSize: 1, continuation: token);
        var beforePages = model.Count;
        var first = await Read();
        Assert.AreEqual("edited", first.Combined.Single().Title);
        Assert.AreSame(first.Vector.Single(), first.FullText.Single());
        Assert.IsNotNull(first.NextToken);
        var second = await Read(first.NextToken);
        Assert.AreEqual("B", second.Vector.Single().Title);
        Assert.IsEmpty(second.FullText);
        Assert.IsFalse(second.HasMore);
        Assert.IsNotNull(second.PreviousToken);
        Assert.AreEqual("edited", (await Read(second.PreviousToken)).Items.Single().Title);
        Assert.AreEqual(beforePages + 1, model.Count);
        Assert.AreEqual(0L, second.Diagnostics.DistanceEvaluations);

        var order = QueryOrder<IBook>.By(x => x.Title);
        var live = await restored.QueryPageAsync(pageSize: 1, order: order, consistency: PageConsistency.Live);
        Assert.AreEqual("B", live.Items.Single().Title);
        Assert.IsNotNull(live.NextToken);
        var jump = await restored.QueryPageAsync(pageSize: 1, order: order, pageNumber: 2,
            pagination: p => p.CombinedResults().Use<PositionalStrategy>());
        Assert.AreEqual("edited", jump.Items.Single().Title);
        Assert.AreEqual(1L, jump.Diagnostics.KeysExamined);
        Assert.IsNotNull(jump.PreviousToken);
        Assert.IsTrue(await restored.DeleteAsync(hit.Entity));
        var stale = await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () => await Read(first.NextToken));
        Assert.AreEqual(ContinuationFailure.Stale, stale.Failure);
        var latest = await restored.QueryPageAsync(pageSize: 1, continuation: live.NextToken,
            order: order, consistency: PageConsistency.Live);
        Assert.IsEmpty(latest.Items);
        Assert.IsFalse(latest.HasMore);
        var rest = await restored.SearchIndexesAsync(query).ToGroupsAsync();
        Assert.IsEmpty(rest.FullText);
        Assert.AreEqual("B", rest.Vector.Single().Entity.Title);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task StoryIndexAndObjectPublishTogetherAfterFlush(bool tree, bool batch)
    {
        using var root = new ScratchDirectory();
        using var files = new SharedFlushTests.ControlledFlush();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        var settings = Policy(StorageObjectCacheMode.MetadataOnly) with { DurabilityMode = StorageDurabilityMode.Durable };
        var config = new StoryConfig(root.Path, settings);
        var services = new ServiceCollection();
        var encryption = new AesGcmEncryptor(new FixedKey());
        services.AddKeyedSingleton<IDurableFileSystem>("books", files);
        services.AddSingleton<ITextEmbeddingProvider>(new StoryModel());
        if (tree)
            services.AddOrderedTreeRepository(config, storagePolicy: settings, encryptor: encryption, runtimeTypeAllowlist: new(typeof(Book)));
        else
            services.AddTitanRepository(config, storagePolicy: settings, encryptor: encryption, runtimeTypeAllowlist: new(typeof(Book)));
        await using var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredKeyedService<IRepository<IBook>>("books");
        await db.InitializeAsync(token);
        var original = await db.SaveManyAsync([new Book { Title = "A", Text = "forest rabbit" },
            new Book { Title = "B", Text = "stream" }], token);
        var prior = original[0].Envelope!.RevisionTimestampUtcMicroseconds;
        var stale = await db.QuerySingleAsync(x => x.Title == "A", token);
        var changes = new ConcurrentQueue<RepositoryChange<IBook>>();
        var notices = sp.GetRequiredKeyedService<IRepositoryNotifications<IBook>>("books");
        using var listener = notices.SubscribeChanged(change => { changes.Enqueue(change); return default; }, x => true,
            receiveOwnWrites: true);
        await listener.Ready.WaitAsync(token);
        original[0].Text = "river";
        original[1].Text = "river";
        var old = new MultiIndexQuery<IBook>().FullText(x => x.Text, "forest rabbit").Vector(x => x.Text, "forest", 1);
        var current = new MultiIndexQuery<IBook>().FullText(x => x.Text, "river");
        files.Arm();
        var write = Task.Run(async () =>
        {
            if (batch) await db.SaveManyAsync(original, token);
            else await db.SaveAsync(original[0], token);
        }, token);
        try
        {
            await files.InFlight.Task.WaitAsync(token);
            var page = await db.SearchIndexesAsync(old, token).ToGroupsAsync();
            var hit = page.Combined.Single();
            Assert.AreEqual(2, hit.Matches.Count);
            Assert.AreEqual(prior, hit.Entity.Envelope!.RevisionTimestampUtcMicroseconds);
            Assert.AreEqual("forest rabbit", hit.Entity.Text);
            Assert.IsEmpty((await db.SearchIndexesAsync(current, token).ToGroupsAsync()).Combined);
            Assert.IsFalse(write.IsCompleted);
            Assert.IsEmpty(changes);
        }
        finally
        {
            files.Release.Set();
            await write.WaitAsync(token);
        }
        int accepted = batch ? 2 : 1;
        Assert.AreEqual(accepted, (await db.SearchIndexesAsync(current, token).ToGroupsAsync()).Combined.Count);
        Assert.IsEmpty((await db.SearchIndexesAsync(old, token).ToGroupsAsync()).FullText);
        var b = await db.QuerySingleAsync(x => x.Title == "B", token);
        b.Text = stale.Text = "rejected";
        await Assert.ThrowsAsync<WriteConflictException<IBook>>(() => db.SaveManyAsync([b, stale], token).AsTask());
        var rejected = new MultiIndexQuery<IBook>().FullText(x => x.Text, "rejected");
        Assert.IsEmpty((await db.SearchIndexesAsync(rejected, token).ToGroupsAsync()).Combined);
        Assert.AreEqual(accepted, (await db.SearchIndexesAsync(current, token).ToGroupsAsync()).Combined.Count);
        // Save completes at commit. Its callbacks run independently on the subscription dispatcher.
        await listener.WaitForIdleAsync(token);
        Assert.IsFalse(listener.Completion.IsCompleted);
        Assert.AreEqual(accepted, changes.Count);
        CollectionAssert.AreEquivalent(batch ? new[] { "A", "B" } : new[] { "A" },
            changes.Select(change => change.Entity.Title).ToArray());
        foreach (var change in changes)
        {
            Assert.AreEqual("river", change.Entity.Text);
            CollectionAssert.AreEqual(new[] { nameof(IBook.Text) }, change.ChangedProperties.ToArray());
        }
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface IBook : IStoredContract<IBook>
    {
        [SearchIndex] string Title { get; set; }
#pragma warning disable IDB008 // An intentional test of explicit protected indexes in memory.
        [CompressedStorageField, EncryptedStorageField(AllowSearchIndex = true)]
        [SearchIndex(SearchIndexMode.FullText | SearchIndexMode.Vector)] string Text { get; set; }
#pragma warning restore IDB008
    }

    public sealed class Book : IBook
    {
        public string Title { get; set; } = "";
        public string Text { get; set; } = "";
        public IObjectEnvelope<IBook>? Envelope { get; private set; }
    }

    private sealed record StoryConfig(string DataRoot, StoragePolicy StoragePolicy) : IDbContractConfigDto<IBook>
    {
        public string EnvelopeDICacheKey => "books";
        public string ContractName => "Book";
        public string FileExtension => ".bin";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => ContractRepositoryType.None;
    }

    private sealed class StoryModel : ITextEmbeddingProvider
    {
        internal int Count;
        public bool SupportsProtectedInput => true;
        public EmbeddingModel Model => new("local-test", "1", 2);
        public ReadOnlyMemory<float> Embed(string text, CancellationToken token)
        {
            Interlocked.Increment(ref Count);
            return text.StartsWith("forest", StringComparison.Ordinal) ? new float[] { 1, 0 } : new float[] { 0, 1 };
        }
    }
}
