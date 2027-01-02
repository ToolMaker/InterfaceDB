// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class QueryPageTests
{
    [TestMethod]
    public async Task SelectivePostingsConstrainEveryBranchAndLiveStillSeeks()
    {
        await using var services = Open(new Model());
        var products = await Seed(services, 640);
        var order = QueryOrder<IProduct>.By(x => x.Price, descending: true);
        var small = await products.QueryPageAsync(x => x.Id < 11, pageSize: 4, order: order);
        Assert.AreEqual(PageTraversal.RetainedResults, small.Diagnostics.Traversal);
        Assert.AreEqual(10L, small.Diagnostics.KeysExamined);
        CollectionAssert.AreEqual(new[] { 10, 9, 8, 7 }, Ids(small.Items));
        var live = await products.QueryPageAsync(x => x.Id < 11, pageSize: 4, order: order, consistency: PageConsistency.Live);
        CollectionAssert.AreEqual(Ids(small.Items), Ids(live.Items));
        Assert.AreEqual(PageTraversal.OrderedSeek, live.Diagnostics.Traversal);
        Assert.AreEqual(640L, live.Diagnostics.OrderedIndexBuildRows);
        var broad = await products.QueryPageAsync(x => x.Id < 641, pageSize: 4, order: order);
        Assert.IsTrue(broad.Diagnostics.PlanCacheHit);
        Assert.AreEqual(PageTraversal.OrderedSeek, broad.Diagnostics.Traversal);
        Assert.AreEqual(5L, broad.Diagnostics.KeysExamined);
        Assert.AreEqual(0L, broad.Diagnostics.OrderedIndexBuildRows);
        var more = await products.QueryPageAsync(x => x.Id < 11, pageSize: 10, order: order, continuation: small.NextToken);
        CollectionAssert.AreEqual(new[] { 6, 5, 4, 3, 2, 1 }, Ids(more.Items));
        Assert.IsFalse(more.HasMore);

        var groups = await products.QueryPageAsync(filter: x => x.Id == 500, branches: [
            x => x.Category == "Electronics", x => x.Description.FullText("computer"),
            x => x.Description.SimilarTo("origin", 1)], maximumCandidates: 1);
        Assert.AreEqual(500, groups.Combined.Single().Id);
        Assert.AreEqual(3, groups.Evidence.Single().Matches.Count);
        await Assert.ThrowsExactlyAsync<QueryBudgetExceededException>(async () =>
            await products.QueryPageAsync(x => x.Description.FullText("computer"), maximumCandidates: 2));
    }

    [TestMethod]
    public async Task FaultyOrCancelledSelectionCannotPublishAPartialResult()
    {
        var vectors = new AlternativeVectors();
        using var windows = new MemoryPageWindowStore();
        await using var services = Open(new Model(), s =>
        {
            s.AddKeyedSingleton<IVectorIndexFactory>("products", vectors);
            s.AddSingleton<IPageWindowStore>(windows);
        });
        var products = await Seed(services);
        ValueTask<IPage<IProduct>> Read(CancellationToken ct = default) =>
            products.QueryPageAsync(x => x.Description.SimilarTo("origin", 3), 1, cancellationToken: ct);
        Func<VectorSelection, VectorSelection>[] errors = [
            r => r with { Neighbours = [new("outside", 0), .. r.Neighbours.Skip(1)] },
            r => r with { Neighbours = [r.Neighbours[0], r.Neighbours[0], r.Neighbours[2]] },
            r => r with { Neighbours = [r.Neighbours[0] with { Score = double.NaN }, .. r.Neighbours.Skip(1)] },
            r => r with { Neighbours = r.Neighbours.Take(2).ToArray() },
            r => r with { Neighbours = r.Neighbours.Reverse().ToArray() },
            r => r with { DistanceEvaluations = -1 }
        ];
        foreach (var error in errors)
        {
            vectors.Adjust = error;
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await Read());
        }
        using var cancel = new CancellationTokenSource();
        vectors.Adjust = r => { cancel.Cancel(); return r; };
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await Read(cancel.Token));
        Assert.AreEqual(0, windows.Statistics.Windows);
        vectors.Adjust = null;
        Assert.AreEqual(1, (await Read()).Items.Single().Id);
    }

    private sealed class TiedRanks : IMultiIndexRanker
    {
        internal int Calls;
        internal int Records;
        internal bool Invalid;
        public IReadOnlyList<double> Score(IReadOnlyList<IReadOnlyList<IndexMatch>> candidates, CancellationToken cancellationToken)
        {
            Calls++;
            Records = candidates.Count;
            return Enumerable.Repeat(Invalid ? double.PositiveInfinity : 0.5, Records).ToArray();
        }
    }

    [TestMethod]
    public async Task AggregateTiesPreservePrivateOrderAndNativeEvidenceWithoutAdmittingOtherRows()
    {
        var ranker = new TiedRanks();
        using var windows = new MemoryPageWindowStore();
        await using var services = Open(new Model(), s =>
        {
            s.AddSingleton<IPageWindowStore>(windows);
            s.AddKeyedSingleton<IMultiIndexRanker>("products", ranker);
        });
        var products = await Seed(services);
        await products.SaveAsync(Item(0, 0, "Excluded"));
        var visible = await products.QueryManyAsync(Eligible).ToArrayAsync();
        var expected = visible.OrderBy(x => x.Envelope!.EnvelopeCacheKey, StringComparer.Ordinal).ToArray();
        ValueTask<IMultiIndexPage<IProduct>> Read(string? next = null) => products.QueryPageAsync(
            branches: [p => p.Description.SimilarTo("origin", 4), p => p.Description.FullText("gaming")],
            filter: Eligible, pageSize: 2, continuation: next);
        ranker.Invalid = true;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await Read());
        Assert.AreEqual(0, windows.Statistics.Windows);
        ranker.Invalid = false;
        var first = await Read();
        var last = await Read(first.NextToken);
        CollectionAssert.AreEqual(Ids(expected), Ids(first.Items.Concat(last.Items)));
        Assert.AreEqual(4, ranker.Records);
        Assert.AreEqual(2, ranker.Calls);
        int rank = 1;
        foreach (var page in new[] { first, last })
        {
            CollectionAssert.AreEqual(Ids(page.Items.OrderBy(p => p.Id)), Ids(page.Vector));
            for (int i = 0; i < page.Items.Count; i++)
            {
                Assert.AreEqual(rank++, page.Evidence[i].Rank);
                Assert.AreEqual(0.5, page.Evidence[i].Score);
                Assert.AreEqual(page.Items[i].Id, page.Evidence[i].Matches[0].NativeRank);
            }
        }
    }

    private sealed class SwitchModels(ITextEmbeddingProvider initial) : ITextEmbeddingResolver
    {
        internal ITextEmbeddingProvider Model = initial;
        public ITextEmbeddingProvider Resolve(Type contract, string property) => Model;
    }

    [TestMethod]
    public async Task ResolverCannotSilentlyUseVectorsFromADifferentModel()
    {
        var model = new Model();
        var resolver = new SwitchModels(model);
        var ranker = new Ranker();
        await using var services = Open(model, s =>
        {
            s.AddSingleton<ITextEmbeddingResolver>(resolver);
            s.AddSingleton<IMultiIndexRanker>(ranker);
        });
        var products = await Seed(services);
        ValueTask<IPage<IProduct>> Read(string? token = null) =>
            products.QueryPageAsync(x => x.Description.SimilarTo("origin", 3), 1, token);
        var first = await Read();
        ranker.Version = "v2";
        await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () => await Read(first.NextToken));
        ranker.Version = "1";
        resolver.Model = new Model { ModelInfo = model.ModelInfo with { Name = "new-model" } };
        await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () => await Read(first.NextToken));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await Read());
        Assert.AreEqual(1, ranker.Invocations);
    }

    [TestMethod]
    public async Task SealedImplementationIndexesApplyBeforeTopKAndBindTheBookmark()
    {
        await using var services = Open(new Model());
        var products = await Seed(services);
        await products.SaveManyAsync([
            new Import { Id = 10, Batch = 1, Description = "0 other" },
            new Import { Id = 11, Batch = 2, Description = "5 eligible" },
            new Import { Id = 12, Batch = 2, Description = "6 eligible" }
        ]);
        var only = await products.QueryPageAsync<Import>(x => x.Batch == 2, order: QueryOrder<Import>.By(x => x.Id));
        CollectionAssert.AreEqual(new[] { 11, 12 }, Ids(only.Items));
        int batch = 2;
        ValueTask<IPage<Import>> Read(string? token = null) => products.QueryPageAsync<Import>(
            filter: x => x.Batch == batch, match: x => x.Description.SimilarTo("origin", 2), pageSize: 1, continuation: token);
        var first = await Read();
        Assert.AreEqual(11, first.Items.Single().Id);
        Assert.AreEqual(2L, first.Diagnostics.DistanceEvaluations);
        Assert.AreEqual(1L, first.Diagnostics.EntitiesHydrated);
        Assert.IsNotNull(first.NextToken);
        batch = 1;
        await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () => await Read(first.NextToken));
        batch = 2;
        var last = await Read(first.NextToken);
        Assert.AreEqual(12, last.Items.Single().Id);
        Assert.IsNull(last.NextToken);
    }

    private sealed class Ceiling(int maximum) : IQueryPlanner
    {
        public QueryPlanPolicy Plan(QueryShape shape) => new(MaximumCandidates: maximum);
    }

    [TestMethod]
    public async Task IndependentlyConfiguredPlannersDoNotShareTheirLimits()
    {
        var plans = new QueryPlanCache();
        ServiceProvider Configure(int maximum) => Open(new Model(), services =>
        {
            services.AddSingleton<IQueryPlanCache>(plans);
            services.AddKeyedSingleton<IQueryPlanner>("products", new Ceiling(maximum));
        });
        await using var loose = Configure(8);
        await using var strict = Configure(2);
        var left = await Seed(loose);
        var right = await Seed(strict);
        Assert.HasCount(4, (await left.QueryPageAsync(x => x.Id > 0, maximumCandidates: 8)).Items);
        await Assert.ThrowsExactlyAsync<QueryBudgetExceededException>(async () =>
            await right.QueryPageAsync(x => x.Id > 0, maximumCandidates: 8));
        Assert.AreEqual(2L, plans.Statistics.Compilations);
    }

    private sealed class PausedOrder : IOrderedPageIndexFactory, IDisposable
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Release = new();
        public IOrderedPageIndex Create(IComparer<OrderedIndexEntry> comparer) =>
            new PausedTree(new OrderedPageIndexFactory().Create(comparer), this);
        public void Dispose() => Release.Dispose();

        private sealed class PausedTree(IOrderedPageIndex inner, PausedOrder owner) : IOrderedPageIndex
        {
            public void Add(OrderedIndexEntry entry)
            {
                if (owner.Started.TrySetResult() && !owner.Release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("The cold order did not release.");
                inner.Add(entry);
            }
            public void Remove(OrderedIndexEntry entry) => inner.Remove(entry);
            public IEnumerable<OrderedIndexEntry> SeekAfter(OrderedIndexEntry? exclusive) => inner.SeekAfter(exclusive);
            public void Dispose() => inner.Dispose();
        }
    }

    [TestMethod]
    public async Task ColdOrderingAllowsAWriterAndRejectsPublicationAfterTheViewChanges()
    {
        using var order = new PausedOrder();
        await using var services = Open(new Model(), s => s.AddKeyedSingleton<IOrderedPageIndexFactory>("products", order));
        var products = await Seed(services);
        var sort = QueryOrder<IProduct>.By(x => x.Id);
        var reading = Task.Run(async () => await products.QueryPageAsync(pageSize: 1, order: sort));
        try
        {
            await order.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var writing = Task.Run(async () => await products.SaveAsync(Item(0)));
            await writing.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { order.Release.Set(); }
        var stale = await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () => await reading);
        Assert.AreEqual(ContinuationFailure.Stale, stale.Failure);
        Assert.AreEqual(0, (await products.QueryPageAsync(pageSize: 1, order: sort)).Items.Single().Id);
    }
}
