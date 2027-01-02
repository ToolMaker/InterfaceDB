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
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class QueryPageTests
{
    private sealed class SmallCombined : IPageStrategy
    {
        public int Calls;
        public string Name => "small-final";
        public PageDelivery? Plan(PageRequest request)
        {
            Interlocked.Increment(ref Calls);
            return new(PageTraversal.RetainedResults, Math.Min(2, request.PageSize));
        }
    }

    private sealed class NeverAvailable : IIndexPageStrategy, IPageStrategy
    {
        public string Name => "never";
        public string Version => "1";
        public IndexPageDelivery? Plan(IndexPageRequest request) => null;
        public PageDelivery? Plan(PageRequest request) => null;
    }

    [TestMethod]
    public async Task FiveIndexRulesAndCustomFinalStrategyAreIndependentOfDirectReads()
    {
        var model = new Model();
        var final = new SmallCombined();
        await using var services = Open(model, s =>
        {
            s.AddKeyedSingleton<IPageStrategy>("products", final);
            s.ConfigurePagination<IProduct>("products", p =>
            {
                p.Index(x => x.Id, SearchIndexMode.Exact).Use<OrderedSeekStrategy>();
                p.Index(x => x.Price, SearchIndexMode.Range).Use<PositionalStrategy>();
                p.Index(x => x.Category, SearchIndexMode.Prefix).Use<OrderedSeekStrategy>();
                p.Index(x => x.Description, SearchIndexMode.FullText).Use<RetainedResultStrategy>();
                p.Index(x => x.Description, SearchIndexMode.Vector).Prefer<NativeIndexStrategy>();
                p.CombinedResults().Use<SmallCombined>();
            });
        });
        var db = await Seed(services, 12);
        Assert.AreEqual(3, (await db.QuerySingleAsync(x => x.Id == 3)).Id);
        Assert.AreEqual(2, (await db.QueryFirstAsync(x => x.Description.SimilarTo("2", 2)))!.Id);
        Assert.AreEqual(0, final.Calls);
        int calls = model.Calls;
        ValueTask<IMultiIndexPage<IProduct>> Read(string? next = null) => db.QueryPageAsync(
            filter: x => x.Price >= 2 && x.Category!.StartsWith("Elec", StringComparison.Ordinal),
            branches: [x => x.Id == 5, x => x.Description.FullText("gaming"), x => x.Description.SimilarTo("origin", 4)],
            pageSize: 20, continuation: next, order: ByNumber);
        var first = await Read();
        var last = await Read(first.NextToken);
        Assert.AreEqual("small-final", first.Diagnostics.Strategy);
        Assert.AreEqual(2, final.Calls);
        Assert.AreEqual(5, first.Diagnostics.IndexStrategies.Count);
        foreach (var route in first.Diagnostics.IndexStrategies)
            Assert.AreEqual(route.FellBack ? 0 : 1, route.Batches);
        var routes = first.Diagnostics.IndexStrategies.ToDictionary(r => r.Mode);
        Assert.AreEqual(IndexPageAccess.Positional, routes[SearchIndexMode.Range].Access);
        Assert.AreEqual(IndexPageAccess.OrderedSeek, routes[SearchIndexMode.Exact].Access);
        Assert.AreEqual(IndexPageAccess.OrderedSeek, routes[SearchIndexMode.Prefix].Access);
        Assert.IsTrue(routes[SearchIndexMode.Vector].FellBack);
        Assert.IsFalse(routes[SearchIndexMode.FullText].FellBack);
        CollectionAssert.AreEqual(new[] { 2, 3 }, Ids(first.Combined));
        CollectionAssert.AreEqual(new[] { 4, 5 }, Ids(last.Combined));
        Assert.AreSame(last.Exact.Single(), last.Vector.Last());
        Assert.IsFalse(last.HasMore);
        Assert.IsTrue(last.Diagnostics.IndexStrategies.All(r => r.Batches == 0));
        Assert.AreEqual(1, model.Calls - calls);
    }

    [TestMethod]
    public async Task RetainedScalarResultsUseTheOrderedDriverOnceAcrossPages()
    {
        await using var provider = Open(new Model());
        var db = await Seed(provider, 8);
        ValueTask<IPage<IProduct>> Read(string? next = null) =>
            db.QueryPageAsync(p => p.Price > 3, 3, next, order: ByNumber, pagination: p =>
            {
                p.Index(x => x.Id, SearchIndexMode.Range).Use<OrderedSeekStrategy>();
                p.CombinedResults().Use<RetainedResultStrategy>();
            });
        var first = await Read();
        var last = await Read(first.NextToken);
        Assert.AreEqual(PageTraversal.RetainedResults, first.Diagnostics.Traversal);
        Assert.AreEqual(IndexPageAccess.OrderedSeek, first.Diagnostics.IndexStrategies.Single().Access);
        CollectionAssert.AreEqual(new[] { 4, 5, 6 }, Ids(first.Items));
        CollectionAssert.AreEqual(new[] { 7, 8 }, Ids(last.Items));
        Assert.IsFalse(last.HasMore);
        Assert.IsTrue(last.Diagnostics.IndexStrategies.All(route => route.Batches == 0));
    }

    [TestMethod]
    public async Task KeyedDefaultsAndQueryOverridesAreIsolatedIncludingDuringConcurrentCalls()
    {
        var services = new ServiceCollection();
        services.ConfigurePagination(p =>
        {
            p.Index(SearchIndexMode.Range).Use<RetainedResultStrategy>();
            p.CombinedResults().Use<RetainedResultStrategy>();
        });
        services.AddMemoryRepository<IProduct>("products");
        services.AddMemoryRepository<IProduct>("elsewhere");
        services.ConfigurePagination<IProduct>("products", p =>
        {
            p.Index(x => x.Id, SearchIndexMode.Range).Use<PositionalStrategy>();
            p.CombinedResults().Use<PositionalStrategy>();
        });
        await using var provider = services.BuildServiceProvider();
        var db = await Seed(provider, 48);
        var other = provider.GetRequiredKeyedService<IRepository<IProduct>>("elsewhere");
        await other.InitializeAsync();
        await other.SaveManyAsync(Enumerable.Range(1, 48).Select(i => Item(i)));
        var retained = await other.QueryPageAsync(x => x.Id > 5, 5, order: ByNumber);
        Assert.AreEqual(PageTraversal.RetainedResults, retained.Diagnostics.Traversal);
        Assert.AreEqual(IndexPageAccess.RetainedResults, retained.Diagnostics.IndexStrategies.Single().Access);
        ValueTask<IPage<IProduct>> Read(Action<PaginationOptions<IProduct>>? configure = null, string? next = null) =>
            db.QueryPageAsync(x => x.Id > 5, 5, next, order: ByNumber, pagination: configure);
        var initial = await Read();
        Assert.AreEqual(PageTraversal.Positional, initial.Diagnostics.Traversal);
        static void Override(PaginationOptions<IProduct> options)
        {
            options.Index(x => x.Id, SearchIndexMode.Range).Use<OrderedSeekStrategy>();
            options.CombinedResults().Use<OrderedSeekStrategy>();
        }
        await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(async () =>
        {
            bool manual = i % 2 == 0;
            var result = manual ? await Read(Override) : await Read();
            Assert.AreEqual(manual ? PageTraversal.OrderedSeek : PageTraversal.Positional, result.Diagnostics.Traversal);
            CollectionAssert.AreEqual(Enumerable.Range(6, 5).ToArray(), Ids(result.Items));
        })));
        await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () => await Read(Override, initial.NextToken));
        var second = await Read(next: initial.NextToken);
        CollectionAssert.AreEqual(Enumerable.Range(11, 5).ToArray(), Ids(second.Items));
        var reset = await Read(p =>
        {
            p.Index(x => x.Id, SearchIndexMode.Range).Auto();
            p.CombinedResults().Auto();
        });
        Assert.AreEqual(PageTraversal.OrderedSeek, reset.Diagnostics.Traversal);
        Assert.AreEqual(PageTraversal.Positional, (await Read()).Diagnostics.Traversal);
    }

    [TestMethod]
    public async Task GroupedFilterKeepsItsBooleanMeaningWhenAnIndexRuleCannotBeSeparated()
    {
        await using var provider = Open(new Model(), s => s.ConfigurePagination<IProduct>("products", p =>
            p.Index(x => x.Id, SearchIndexMode.Exact).Use<OrderedSeekStrategy>()));
        var db = await Seed(provider);
        Expression<Func<IProduct, bool>> condition = p => (p.Id == 1 || p.Id == 4) && p.Price < 5;
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () => await db.QueryPageAsync(condition));
        var page = await db.QueryPageAsync(condition, order: ByNumber, pagination: p =>
        {
            p.Index(x => x.Id, SearchIndexMode.Exact).Prefer<OrderedSeekStrategy>();
            p.Index(x => x.Price, SearchIndexMode.Range).Use<PositionalStrategy>();
        });
        CollectionAssert.AreEqual(new[] { 1, 4 }, Ids(page.Items));
        Assert.AreEqual(2, page.Diagnostics.IndexStrategies.Count(d => d.FellBack));
        var reset = await db.QueryPageAsync(condition, order: ByNumber, pagination: p => p.Indexes().Auto());
        CollectionAssert.AreEqual(Ids(page.Items), Ids(reset.Items));
    }

    [TestMethod]
    public async Task TypedRuleMapsTheActualContractPropertyAndPreservesReverseBookmarks()
    {
        await using var provider = Open(new Model());
        var db = await Seed(provider, 6);
        await db.SaveAsync(new Import { Id = 4, Batch = 10, Description = "4 other" });
        ValueTask<IPage<Product>> Read(string? token = null, int? number = null) => db.QueryPageAsync<Product>(
            x => x.Id >= 2, pageSize: 2, continuation: token, order: QueryOrder<Product>.By(x => x.Id),
            pageNumber: number, pagination: p =>
            {
                p.Index(x => x.Id, SearchIndexMode.Range).Use<OrderedSeekStrategy>();
                p.CombinedResults().Use<RetainedResultStrategy>();
            });
        var page = await Read(number: 2);
        CollectionAssert.AreEqual(new[] { 4, 5 }, Ids(page.Items));
        Assert.AreEqual(IndexPageAccess.OrderedSeek, page.Diagnostics.IndexStrategies.Single().Access);
        Assert.IsNotNull(page.PreviousToken);
        CollectionAssert.AreEqual(new[] { 2, 3 }, Ids((await Read(page.PreviousToken)).Items));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await db.QueryPageAsync<Import>(x => x.Batch == 10,
                pagination: p => p.Index(x => x.Batch, SearchIndexMode.Exact).Use<OrderedSeekStrategy>()));
    }

    [TestMethod]
    public async Task PreferredAndRequiredPoliciesEnforceCapabilitiesAndScope()
    {
        await using var provider = Open(new Model(), s =>
            s.AddSingleton<IPageStrategy, NeverAvailable>());
        var db = await Seed(provider);
        var optional = await db.QueryPageAsync(x => x.Description.SimilarTo("origin", 3), pageSize: 1,
            pagination: p =>
            {
                p.Index(x => x.Description, SearchIndexMode.Vector).Prefer<OrderedSeekStrategy>();
                p.CombinedResults().Prefer<PositionalStrategy>();
            });
        var automatic = await db.QueryPageAsync(x => x.Id > 0, pageSize: 1, pageNumber: 2, order: ByNumber,
            pagination: p => p.Index(x => x.Id, SearchIndexMode.Range).Prefer<NativeIndexStrategy>());
        Assert.AreEqual(PageTraversal.Positional, automatic.Diagnostics.Traversal);
        Assert.AreEqual(1L, automatic.Diagnostics.KeysExamined);
        Assert.AreEqual("automatic", automatic.Diagnostics.IndexStrategies.Single().Strategy);
        Assert.IsTrue(optional.Diagnostics.CombinedFallback);
        Assert.IsTrue(optional.Diagnostics.IndexStrategies.Single().FellBack);
        Assert.AreEqual(PageTraversal.RetainedResults, optional.Diagnostics.Traversal);
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await db.QueryPageAsync(x => x.Description.SimilarTo("origin", 3), pagination: p =>
                p.Index(x => x.Description, SearchIndexMode.Vector).Use<OrderedSeekStrategy>()));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await db.QueryPageAsync(x => x.Id > 0, pagination: p => p.CombinedResults().Use<NeverAvailable>()));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await db.QueryPageAsync(x => x.Description.FullText("gaming"), pagination: p =>
                p.Index(x => x.Description, SearchIndexMode.FullText).Use<NeverAvailable>()));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await db.QueryPageAsync(x => x.Id > 0, pagination: p =>
                p.Index(x => x.Id, SearchIndexMode.Vector).Use<RetainedResultStrategy>()));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await db.QueryPageAsync(x => x.Id > 0, pagination: p => p.Index(SearchIndexMode.All).Auto()));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await db.QueryPageAsync(x => x.Id > 0, pagination: p =>
                p.Index(x => x.Category, SearchIndexMode.Exact).Use<RetainedResultStrategy>()));
        await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () =>
            await db.QueryPageAsync(x => x.Description.SimilarTo("origin", 3), pageSize: 1,
                continuation: optional.NextToken, pagination: p => p.CombinedResults().Prefer<PositionalStrategy>()));
    }

    [TestMethod]
    public async Task AutomaticWordChoiceUsesFreshCardinalityAndHonoursStableSelection()
    {
        await using var provider = Open(new Model());
        var db = await Seed(provider, 0);
        await db.SaveManyAsync(Enumerable.Range(1, 800).Select(i =>
        {
            var product = Item(i);
            product.Description = i + (i % 10 == 0 ? " unusual" : " common");
            return product;
        }));
        ValueTask<IPage<IProduct>> Read(string word, PageConsistency consistency = PageConsistency.Automatic,
            string? next = null) => db.QueryPageAsync(x => x.Description.FullText(word), pageSize: 10,
                order: ByNumber, continuation: next, consistency: consistency);
        var cold = await Read("unusual");
        Assert.AreEqual(PageTraversal.RetainedResults, cold.Diagnostics.Traversal);
        Assert.AreEqual(0L, cold.Diagnostics.OrderedIndexBuildRows);
        var common = await Read("common");
        Assert.AreEqual(PageTraversal.OrderedSeek, common.Diagnostics.Traversal);
        Assert.AreEqual(800L, common.Diagnostics.OrderedIndexBuildRows);
        Assert.AreEqual(12L, common.Diagnostics.KeysExamined);
        var warm = await Read("unusual");
        Assert.AreEqual(PageTraversal.OrderedSeek, warm.Diagnostics.Traversal);
        Assert.AreEqual(0L, warm.Diagnostics.OrderedIndexBuildRows);
        CollectionAssert.AreEqual(Ids(cold.Items), Ids(warm.Items));
        var resumed = await Read("unusual", next: cold.NextToken);
        Assert.AreEqual(PageTraversal.RetainedResults, resumed.Diagnostics.Traversal);
        CollectionAssert.AreEqual(Enumerable.Range(11, 10).Select(i => i * 10).ToArray(), Ids(resumed.Items));
        var jump = await db.QueryPageAsync(x => x.Description.FullText("common"), 10, order: ByNumber, pageNumber: 50);
        Assert.AreEqual(PageTraversal.SparseCheckpoints, jump.Diagnostics.Traversal);
        Assert.AreEqual(5, jump.Diagnostics.CheckpointCount);
        CollectionAssert.AreEqual(Enumerable.Range(1, 800).Where(i => i % 10 != 0).Skip(490).Take(10).ToArray(),
            Ids(jump.Items));
        var stable = await Read("common", PageConsistency.Stable);
        Assert.AreEqual(PageTraversal.RetainedResults, stable.Diagnostics.Traversal);
        CollectionAssert.AreEqual(Ids(common.Items), Ids(stable.Items));
    }

    [TestMethod]
    public async Task TextAndExactProbeOrderedRowsWithoutLosingEvidence()
    {
        var model = new Model();
        await using var provider = Open(model);
        var db = await Seed(provider, 40);
        var prior = model.Calls;
        ValueTask<IMultiIndexPage<IProduct>> Read(string? next = null) => db.QueryPageAsync(
            branches: [p => p.Id == 3, p => p.Description.FullText("gam*"), p => p.Description.FullText("computer")],
            order: ByNumber, pageSize: 4, continuation: next, pagination: p =>
            {
                p.Index(SearchIndexMode.FullText).Use<OrderedSeekStrategy>();
                p.CombinedResults().Use<OrderedSeekStrategy>();
            });
        var first = await Read();
        CollectionAssert.AreEqual(new[]{1, 2, 3, 4}, Ids(first.Items));
        Assert.HasCount(4, first.FullText);
        Assert.AreSame(first.Exact.Single(), first.FullText[2]);
        Assert.AreEqual(5L, first.Diagnostics.KeysExamined);
        var second = await Read(first.NextToken);
        CollectionAssert.AreEqual(new[]{5, 6, 7, 8}, Ids(second.Items));
        Assert.AreEqual(5L, second.Diagnostics.KeysExamined);
        Assert.IsEmpty(second.Exact);
        var both = await db.QueryPageAsync(p => p.Description.FullText("gaming") && p.Id == 2,
            order: ByNumber, consistency: PageConsistency.Live);
        Assert.AreEqual(2, both.Items.Single().Id);
        Assert.HasCount(2, both.Evidence.Single().Matches);
        var word = await db.QueryPageAsync(p => p.Description.FullText("gaming"), consistency: PageConsistency.Live);
        CollectionAssert.AreEquivalent(new[] { 2, 3, 4 }, Ids(word.Items));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await db.QueryPageAsync(branches: [p => p.Id == 3, p => p.Description.FullText("gaming")],
                consistency: PageConsistency.Live));
        Assert.AreEqual(prior, model.Calls);
    }
}
