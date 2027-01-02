// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Relationships;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed partial class QueryPageTests
{
    [StorageScope(VersionTag = "1.0.0")]
    public interface IProduct : IStoredContract<IProduct>
    {
        [SearchIndex] int Id { get; set; }
        [SearchIndex] int Price { get; set; }
        [SearchIndex] string? Category { get; set; }
        [SearchIndex(SearchIndexMode.Exact | SearchIndexMode.Vector | SearchIndexMode.FullText)]
        string Description { get; set; }
        string? Notes { get; set; }
    }

    public sealed class Product : IProduct
    {
        public int Id { get; set; }
        public int Price { get; set; }
        public string? Category { get; set; } = "Electronics";
        public string Description { get; set; } = "";
        public string? Notes { get; set; }
        public IObjectEnvelope<IProduct>? Envelope { get; private set; }
    }

    private sealed class Model : ITextEmbeddingProvider
    {
        internal int Calls;
        public EmbeddingModel ModelInfo { get; set; } = new("catalogue", "1", 1, VectorMetric.EuclideanDistance);
        EmbeddingModel ITextEmbeddingProvider.Model => ModelInfo;
        public ReadOnlyMemory<float> Embed(string text, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Calls);
            return new float[] { text == "origin" ? 0 : int.Parse(text.Split(' ')[0]) };
        }
    }

    private static Product Item(int id, int? price = null, string? category = "Electronics") =>
        new() { Id = id, Price = price ?? id, Category = category, Description = id + (id is 2 or 3 or 4 ? " gaming" : " computer") };

    private static ServiceProvider Open(Model model, Action<IServiceCollection>? register = null)
    {
        var services = new ServiceCollection().AddKeyedSingleton<ITextEmbeddingProvider>("products", model);
        register?.Invoke(services);
        services.AddMemoryRepository<IProduct>("products");
        return services.BuildServiceProvider();
    }

    private static async Task<IRepository<IProduct>> Seed(ServiceProvider provider, int count = 4)
    {
        var repository = provider.GetRequiredKeyedService<IRepository<IProduct>>("products");
        await repository.InitializeAsync();
        await repository.SaveManyAsync(Enumerable.Range(1, count).Select(i => Item(i)));
        return repository;
    }

    private static int[] Ids(IEnumerable<IProduct> items) => items.Select(i => i.Id).ToArray();
    private static readonly Expression<Func<IProduct, bool>> Eligible =
        x => x.Category == "Electronics" && x.Price < 25000;

    [TestMethod]
    public async Task IndexTransaction_PreparesSearchDocumentOnceAndPublishesAllModesTogether()
    {
        var model = new Model();
        await using var provider = Open(model);
        await provider.GetRequiredKeyedService<IRepository<IProduct>>("products").InitializeAsync();
        var manager = provider.GetRequiredKeyedService<IIndexManager<IProduct>>("products");
        var participant = (IIndexTransactionParticipant<IProduct>)manager;
        var indexes = ((IRelationshipIndexProvider<IProduct>)manager).AvailableIndexes!;
        var row = Item(2);
        var captured = SearchIndexDiscovery.Discover(typeof(IProduct)).Select(d => d.Getter(row)).ToArray();
        var change = participant.Prepare("key", row, captured);
        Assert.AreEqual(1, model.Calls);
        CollectionAssert.Contains(captured, "2 gaming");
        var text = new MultiIndexQuery<IProduct>().FullText(p => p.Description, "gaming");
        var vector = new MultiIndexQuery<IProduct>().Vector(p => p.Description, "origin", 1);
        Assert.IsEmpty(indexes.Select(text, null, default));
        row.Description = "8 computing";
        participant.ApplyCommitted("key", row, 1, change);
        Assert.AreEqual(1, model.Calls);
        Assert.AreEqual("key", indexes.TryEvaluate(p => p.Description == "2 gaming")!.Single());
        Assert.AreEqual("key", indexes.Select(text, null, default).Single().Key);
        Assert.AreEqual(2d, indexes.Select(vector, null, default).Single().Matches.Single().NativeScore);
        var delete = participant.Prepare("key", null, null);
        Assert.AreEqual("key", indexes.Select(text, null, default).Single().Key);
        participant.ApplyCommitted("key", null, 2, delete);
        Assert.IsEmpty(indexes.Select(text, null, default));
        Assert.IsEmpty(indexes.Select(vector, null, default));
    }

    [TestMethod]
    public async Task TypedBooleanResultsRespectEligibilityAndTopK()
    {
        var model = new Model();
        await using var provider = Open(model);
        var products = await Seed(provider);
        await products.SaveManyAsync([Item(0, 25_000), Item(-1, 1, "Other")]);
        int calls = model.Calls;
        IPage<IProduct> scalar = await products.QueryPageAsync(x => x.Id == 3);
        Assert.AreEqual(3, scalar.Items.Single().Id);
        Assert.AreEqual(PageTraversal.OrderedSeek, scalar.Diagnostics.Traversal);
        IPage<IProduct> words = await products.QueryPageAsync(filter: Eligible, match: x => x.Description.FullText("gaming"));
        Assert.AreEqual(3, words.Items.Count);
        Assert.AreEqual(calls, model.Calls);

        IPage<IProduct> nearest = await products.QueryPageAsync(filter: Eligible, match: x => x.Description.SimilarTo("origin", 3));
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, Ids(nearest.Items));
        Assert.AreEqual(4L, nearest.Diagnostics.DistanceEvaluations);
        Assert.AreEqual(1L, nearest.Diagnostics.ModelCalls);
        Assert.IsTrue(nearest.Evidence.All(e => e.Rank is null && e.Score is null && e.Matches.Count == 1));
        Assert.AreEqual(2, nearest.Evidence[1].Matches[0].NativeRank);
        IPage<IProduct> both = await products.QueryPageAsync(filter: Eligible,
            match: x => x.Description.SimilarTo("origin", 3) && x.Description.FullText("gaming"));
        IPage<IProduct> either = await products.QueryPageAsync(filter: Eligible,
            match: x => ((x.Description.SimilarTo("origin", 3) || x.Description.FullText("gaming"))));
        IPage<IProduct> exclusive = await products.QueryPageAsync(filter: Eligible,
            match: x => x.Description.SimilarTo("origin", 3) ^ x.Description.FullText("gaming"));
        CollectionAssert.AreEqual(new[] { 2, 3 }, Ids(both.Items));
        CollectionAssert.AreEqual(new[] { 1, 2, 3, 4 }, Ids(either.Items));
        CollectionAssert.AreEqual(new[] { 1, 4 }, Ids(exclusive.Items));
        var limited = await products.QueryPageAsync(filter: Eligible,
            match: x => x.Description.SimilarTo("origin", 2) && x.Description.FullText("gaming"));
        Assert.AreEqual(2, limited.Items.Single().Id);
        Assert.IsFalse(both is IMultiIndexPage<IProduct>);
        Assert.ThrowsExactly<NotSupportedException>(() => "ordinary".FullText("q"));
    }

    [TestMethod]
    public async Task SingleBranchReusesTheReadOnlyPageWhenOrderAndMembershipMatch()
    {
        await using var provider = Open(new Model());
        var products = await Seed(provider);
        var exact = await products.QueryPageAsync(filter: Eligible, branches: [p => p.Id == 4], pageSize: 5);
        Assert.AreEqual(4, exact.Items.Single().Id);
        Assert.AreSame(exact.Items, exact.Exact);
        Assert.AreSame(exact.Items, exact.Branch(0));
        Assert.IsEmpty(exact.FullText);
        var words = await products.QueryPageAsync(filter: Eligible,
            branches: [p => p.Description.FullText("gaming")], pageSize: 5);
        Assert.IsTrue(words.Items.Count > 0);
        Assert.AreSame(words.Items, words.FullText);
        Assert.AreSame(words.Items, words.Branch(0));
        Assert.IsEmpty(words.ToSingleCollection(exclude: SearchIndexMode.FullText));
    }

    [TestMethod]
    public async Task GroupedPagesShareOneSelectionOneInstanceAndOneBookmark()
    {
        var model = new Model();
        await using var provider = Open(model);
        var products = await Seed(provider);
        Expression<Func<IProduct, bool>>[] searches = [
            p => p.Description.SimilarTo("origin", 3), p => p.Description.FullText("gaming"),
            p => p.Description.FullText("gaming"), p => p.Id == 4 ];
        var first = await products.QueryPageAsync(filter: Eligible, branches: searches, pageSize: 2);
        CollectionAssert.AreEqual(new[] { 1, 2 }, Ids(first.Combined));
        Assert.AreSame(first.Combined, first.Items);
        Assert.HasCount(2, first.Vector);
        Assert.AreSame(first.Vector[1], first.FullText.Single());
        Assert.AreSame(first.Branch(2).Single(), first.Branch(1).Single());
        Assert.HasCount(3, first.Evidence[1].Matches);
        Assert.IsEmpty(first.Exact);
        Assert.IsTrue(first.HasMore);
        Assert.IsTrue(first.Diagnostics.RetainedBytes > 0);
        int calls = model.Calls;
        var selected = first.ToSingleCollection(exclude: SearchIndexMode.Vector);
        CollectionAssert.AreEqual(new[] { 2 }, Ids(selected));
        int keys = 0;
        var indexed = first.ToDictionary(p => { keys++; return p.Id; },
            include: SearchIndexMode.Vector | SearchIndexMode.FullText);
        Assert.AreEqual(2, keys);
        Assert.AreSame(selected[0], indexed[2]);
        Assert.AreSame(first.Vector[0], indexed[1]);
        Assert.IsEmpty(first.ToSingleCollection(include: SearchIndexMode.Exact));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => first.ToSingleCollection(include: SearchIndexMode.Range));
        Assert.ThrowsExactly<ArgumentException>(() => first.ToDictionary(_ => "constant"));
        Assert.AreEqual(calls, model.Calls);
        IMultiIndexPage<IProduct> second = await products.QueryPageAsync(filter: Eligible, branches: searches,
            pageSize: 2, continuation: first.NextToken);
        CollectionAssert.AreEqual(new[] { 3, 4 }, Ids(second.Items));
        Assert.AreSame(second.Combined[0], second.Vector.Single());
        Assert.AreSame(second.Combined[1], second.Exact.Single());
        Assert.HasCount(2, second.FullText);
        Assert.IsFalse(second.HasMore);
        Assert.AreEqual(0L, second.Diagnostics.DistanceEvaluations);
        Assert.AreEqual(0L, second.Diagnostics.ModelCalls);
        var retry = await products.QueryPageAsync(filter: Eligible, branches: searches, pageSize: 1,
            continuation: first.NextToken);
        Assert.AreEqual(3, retry.Items.Single().Id);
        Assert.AreEqual(calls, model.Calls);
        Assert.IsTrue(retry.HasMore);
        IMultiIndexPage<IProduct> empty = await products.QueryPageAsync(branches: [p => p.Id == 999]);
        Assert.IsEmpty(empty.Combined);
        Assert.IsNull(empty.NextToken);
    }

    [TestMethod]
    public async Task OrderedTupleSeeksUseExclusiveBoundariesAndDoNotConsumeLookahead()
    {
        await using var provider = Open(new Model());
        var products = await Seed(provider, 100);
        await products.SaveManyAsync([Item(101, 3, null), Item(102, 3, null), Item(103, 4, "Test")]);
        var sort = QueryOrder<IProduct>.By(x => x.Category, descending: true, nullsLast: true)
            .ThenBy(x => x.Price, descending: true).ThenBy(x => x.Id, descending: true);
        var expected = new[] { 103 }.Concat(Enumerable.Range(1, 100).Reverse()).Concat([102, 101]).ToArray();
        foreach (int size in new[] { 1, 25 })
        {
            var actual = new List<int>();
            string? token = null;
            do
            {
                var page = await products.QueryPageAsync(x => x.Price > 0, pageSize: size, continuation: token, order: sort);
                Assert.IsTrue(page.Diagnostics.KeysExamined <= size + 1);
                if (token is not null) Assert.AreEqual(0, page.Diagnostics.OrderedIndexBuildRows);
                actual.AddRange(Ids(page.Items));
                token = page.NextToken;
            } while (token is not null);
            CollectionAssert.AreEqual(expected, actual.ToArray());
        }
        var page1 = await products.QueryPageAsync(x => x.Id <= 100, pageSize: 25, order: sort);
        Assert.HasCount(25, page1.Items);
        Assert.AreEqual(100, page1.Items[0].Id);
        Assert.AreEqual(27, page1.Diagnostics.KeysExamined);
    }
}
