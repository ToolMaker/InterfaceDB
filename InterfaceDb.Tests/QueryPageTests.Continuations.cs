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
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Time = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Time;
    }

    private sealed class Scope : IQueryAccessScope
    {
        internal QueryAccessScope Current = new("reader", "catalogue", "allow-v1");
        public ValueTask<QueryAccessScope> GetCurrentAsync(CancellationToken cancellationToken) => new(Current);
    }

    [TestMethod]
    public async Task TokensBindQueryScopeAndProviderWithoutAdvancingSharedPosition()
    {
        var scope = new Scope();
        var clock = new Clock();
        using var windows = new MemoryPageWindowStore(new() { Lifetime = TimeSpan.FromMinutes(1) }, clock);
        var model = new Model();
        await using var services = Open(model, s =>
        {
            s.AddSingleton<IQueryAccessScope>(scope);
            s.AddSingleton<IPageWindowStore>(windows);
        });
        var products = await Seed(services);
        int maximum = 9;
        int nearest = 3;
        string term = "origin";
        ValueTask<IPage<IProduct>> Read(string? token, CancellationToken cancel = default) =>
            products.QueryPageAsync(filter: x => x.Price < maximum, match: x => x.Description.SimilarTo(term, nearest),
                pageSize: 1, continuation: token, cancellationToken: cancel);
        string token = (await Read(null)).NextToken!;
        Assert.DoesNotContain(term, token);
        Assert.AreEqual(1, windows.Statistics.Windows);
        async Task Reject(string candidate, ContinuationFailure reason = ContinuationFailure.Incompatible)
        {
            var error = await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () => await Read(candidate));
            Assert.AreEqual(reason, error.Failure);
        }
        await Reject(token[..^1] + (token[^1] == 'a' ? "b" : "a"), ContinuationFailure.Invalid);
        await Reject("malformed", ContinuationFailure.Invalid);
        maximum = 8; await Reject(token); maximum = 9;
        term = "new value"; await Reject(token); term = "origin";
        nearest = 2; await Reject(token); nearest = 3;
        var original = scope.Current;
        scope.Current = original with { Principal = "other" }; await Reject(token);
        scope.Current = original with { Store = "other" }; await Reject(token);
        scope.Current = original with { PolicyVersion = "allow-v2" }; await Reject(token);
        scope.Current = original;
        model.ModelInfo = model.ModelInfo with { Version = "2" };
        await Reject(token);
        model.ModelInfo = model.ModelInfo with { Version = "1" };
        await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () =>
            await products.QueryPageAsync(x => x.Id > 0, continuation: token));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await Read(token, new(true)));
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Read(token).AsTask()));
        Assert.IsTrue(results.All(p => p.Items.Single().Id == 2 && p.NextToken == results[0].NextToken));
        Assert.AreEqual(1, windows.Statistics.Windows);
        clock.Time += TimeSpan.FromMinutes(2);
        await Reject(token, ContinuationFailure.ExpiredOrEvicted);
        Assert.AreEqual(0L, windows.Statistics.Bytes);
        Assert.AreEqual(1L, windows.Statistics.Expirations);
    }

    [TestMethod]
    public async Task AStoredExpressionAndAnInlinePredicateShareTheSameScalarBookmark()
    {
        await using var services = Open(new Model());
        var products = await Seed(services);
        var byId = QueryOrder<IProduct>.By(x => x.Id);
        System.Linq.Expressions.Expression<Func<IProduct, bool>> stored = item => item.Price > 0;
        var first = await products.QueryPageAsync(stored, 1, order: byId);
        Assert.IsNotNull(first.NextToken);
        var second = await products.QueryPageAsync(x => x.Price > 0, 1, first.NextToken, order: byId);
        var replay = await products.QueryPageAsync(filter: stored, pageSize: 1, continuation: first.NextToken, order: byId);
        Assert.AreEqual(2, second.Items.Single().Id);
        Assert.AreEqual(second.Items.Single().Id, replay.Items.Single().Id);
        Assert.IsTrue(replay.Diagnostics.PlanCacheHit);
    }

    [TestMethod]
    public async Task AWriterCanMoveAcrossALiveBoundaryAndMakesStableInventoryStale()
    {
        await using var services = Open(new Model());
        var products = await Seed(services);
        var sort = QueryOrder<IProduct>.By(x => x.Price).ThenBy(x => x.Id);
        var live = await products.QueryPageAsync(x => true, 2, order: sort);
        var stable = await products.QueryPageAsync(x => true, 2, order: sort, consistency: PageConsistency.Stable);
        Assert.AreEqual(PageConsistency.Live, live.Diagnostics.Consistency);
        Assert.AreEqual(PageConsistency.Stable, stable.Diagnostics.Consistency);
        CollectionAssert.AreEqual(new[] { 1, 2 }, Ids(live.Items));
        var writer = Task.Run(async () =>
        {
            var update = live.Items[0];
            update.Price = 7;
            await products.SaveAsync(update);
            await products.DeleteAsync(await products.QuerySingleAsync(x => x.Id == 4));
            await products.SaveManyAsync([Item(5, 0), Item(6, 5)]);
        });
        await writer.WaitAsync(TimeSpan.FromSeconds(10));
        var after = await products.QueryPageAsync(x => true, 10, live.NextToken, order: sort);
        CollectionAssert.AreEqual(new[] { 3, 6, 1 }, Ids(after.Items));
        Assert.IsNull(after.NextToken);
        var error = await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () =>
            await products.QueryPageAsync(x => true, 10, stable.NextToken, order: sort, consistency: PageConsistency.Stable));
        Assert.AreEqual(ContinuationFailure.Stale, error.Failure);
        await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () =>
            await products.QueryPageAsync(x => true, 2, live.NextToken, order: QueryOrder<IProduct>.By(x => x.Id)));
    }

    [TestMethod]
    public async Task RejectsInvalidShapesLimitsAndEvictedState()
    {
        var quotas = new PageWindowLimits { Principal = new(100, 1 << 20, 1) };
        using var windows = new MemoryPageWindowStore(quotas);
        await using var services = Open(new Model(), s => s.AddSingleton<IPageWindowStore>(windows));
        var products = await Seed(services);
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () => await products.QueryPageAsync(pageSize: 0));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () => await products.QueryPageAsync(pageSize: 10001));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () =>
            await products.QueryPageAsync(x => x.Description.SimilarTo("origin", 4097)));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await products.QueryPageAsync(branches: []));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await products.QueryPageAsync(branches: [x => x.Id == 1 || x.Id == 2]));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await products.QueryPageAsync(x => x.Description.SimilarTo("origin"), consistency: PageConsistency.Live));
        await Assert.ThrowsExactlyAsync<QueryBudgetExceededException>(async () =>
            await products.QueryPageAsync(x => x.Description.SimilarTo("origin", 1), maximumCandidates: 2));
        var first = await products.QueryPageAsync(x => x.Description.SimilarTo("origin", 4), pageSize: 1);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await products.QueryPageAsync(x => x.Id != 0, 1, first.NextToken, offset: 2));
        var groups = await products.QueryPageAsync(branches: [x => x.Id == 1, x => x.Id == 2], pageSize: 1);
        Assert.AreEqual(1L, windows.Statistics.Evictions);
        var expired = await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () =>
            await products.QueryPageAsync(x => x.Description.SimilarTo("origin", 4), 1, first.NextToken));
        Assert.AreEqual(ContinuationFailure.ExpiredOrEvicted, expired.Failure);
        await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () =>
            await products.QueryPageAsync(branches: [x => x.Id == 2, x => x.Id == 1], pageSize: 1, continuation: groups.NextToken));
        using var tiny = new MemoryPageWindowStore(new() { Result = new(1, 256, 1) });
        await using var isolated = Open(new Model(), s => s.AddSingleton<IPageWindowStore>(tiny));
        var other = await Seed(isolated);
        await Assert.ThrowsExactlyAsync<QueryBudgetExceededException>(async () =>
            await other.QueryPageAsync(x => x.Description.SimilarTo("origin", 4), 1));
        Assert.AreEqual(0, tiny.Statistics.Windows);
#pragma warning disable IDB006, IDB009
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await products.QueryPageAsync(x => x.Notes == "hidden"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await products.QueryPageAsync(x => x.Category.FullText("x")));
#pragma warning restore IDB006, IDB009
    }

    [TestMethod]
    public async Task ExpiredBookmarksDoNotEvictValidReadersAfterReplay()
    {
        var clock = new Clock();
        using var windows = new MemoryPageWindowStore(new()
        {
            Lifetime = TimeSpan.FromMinutes(1), Global = new(100, 1 << 20, 2)
        }, clock);
        await using var services = Open(new Model(), s => s.AddSingleton<IPageWindowStore>(windows));
        var products = await Seed(services);
        ValueTask<IPage<IProduct>> Read(string? token = null) =>
            products.QueryPageAsync(x => x.Description.SimilarTo("origin", 3), 1, token);
        var early = await Read();
        clock.Time += TimeSpan.FromSeconds(40);
        var late = await Read();
        Assert.AreEqual(2, (await Read(early.NextToken)).Items.Single().Id);
        clock.Time += TimeSpan.FromSeconds(30);
        _ = await Read();
        Assert.AreEqual(2, (await Read(late.NextToken)).Items.Single().Id);
        Assert.AreEqual(1L, windows.Statistics.Expirations);
        Assert.AreEqual(0L, windows.Statistics.Evictions);
        Assert.AreEqual(2, windows.Statistics.Windows);
    }

    [TestMethod]
    public async Task UnsupportedMarkerShapesFailEvenWhenTheStoreIsEmpty()
    {
        await using var services = Open(new Model());
        var products = services.GetRequiredKeyedService<IRepository<IProduct>>("products");
        await products.InitializeAsync();
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await products.QueryPageAsync(x => x.Description.FullText("gaming") == true));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await products.QueryFirstAsync(x => x.Description.SimilarTo("origin") == false));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await products.QueryPageAsync(filter: x => x.Description.FullText("gaming") == true));
    }

    [TestMethod]
    public async Task StructuralCacheSharesPlansAndNeverSharesValues()
    {
        var cache = new QueryPlanCache(capacity: 2);
        await using var services = Open(new Model(), s => s.AddKeyedSingleton<IQueryPlanCache>("products", cache));
        var products = await Seed(services, 20);
        async Task<int> Find(int value)
        {
            var page = await products.QueryPageAsync(x => x.Id == value);
            return page.Items.Single().Id;
        }
        var values = await Task.WhenAll(Enumerable.Range(1, 20).Select(i => Task.Run(() => Find(i))));
        CollectionAssert.AreEqual(Enumerable.Range(1, 20).ToArray(), values);
        Assert.AreEqual(1L, cache.Statistics.Compilations);
        Assert.AreEqual(19L, cache.Statistics.Hits);
        var changed = await products.QueryPageAsync(x => x.Id != 10);
        Assert.IsFalse(changed.Diagnostics.PlanCacheHit);
        var grouped = await products.QueryPageAsync(branches: [x => x.Id == 10]);
        Assert.IsFalse(grouped.Diagnostics.PlanCacheHit);
        Assert.AreEqual(1L, cache.Statistics.Evictions);
        Assert.AreEqual(2, cache.Statistics.Count);
        Assert.AreEqual(20, await Find(20));
        Assert.AreEqual(4L, cache.Statistics.Compilations);
    }
}
