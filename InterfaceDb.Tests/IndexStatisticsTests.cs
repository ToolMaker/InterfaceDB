// Copyright (c) 2027 Ernie Gunning. All rights reserved.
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

[TestClass]
public sealed class IndexStatisticsTests
{
    [StorageScope(VersionTag = "1.0.0")]
    public interface IRow : IStoredContract<IRow>
    {
        [SearchIndex] int Id { get; set; }
        [SearchIndex] int Shifted { get; set; }
    }

    public sealed class Row : IRow
    {
        public int Id { get; set; }
        public int Shifted { get; set; }
        public IObjectEnvelope<IRow>? Envelope { get; private set; }
    }

    private sealed class Advice(int? estimate) : IIndexStatistics
    {
        internal int? Estimate = estimate;
        internal readonly List<IndexIntersection> Requests = [];

        public int? EstimateIntersection(in IndexIntersection intersection)
        {
            Requests.Add(intersection);
            return Estimate;
        }
    }

    private sealed class Permission : IQueryAccessPolicy
    {
        internal bool Deny;
        public bool IsAllowed(in QueryAccessRequest request) => !Deny || request.PropertyPath != nameof(IRow.Shifted);
    }

    // Two ranges of 256 and 288 rows. The possible overlap is 32..256,
    // the independence estimate is 144 and the actual overlap is 160.
    private static readonly Expression<Func<IRow, bool>> Pair = x => x.Id < 256 && x.Shifted < 288;
    private static IEnumerable<Row> Rows() => Enumerable.Range(0, 512)
        .Select(i => new Row { Id = i, Shifted = (i + 128) % 512 });

    [TestMethod]
    public async Task KeyedAdviceOverridesGlobalAndLeavesTheFullPredicateInForce()
    {
        var keyed = new Advice(256);
        var global = new Advice(160);
        var permission = new Permission();
        var services = new ServiceCollection();
        services.AddSingleton<IIndexStatistics>(global);
        services.AddKeyedSingleton<IIndexStatistics>("local", keyed);
        services.AddKeyedSingleton<IQueryAccessPolicy>("local", permission);
        services.AddMemoryRepository<IRow>("local");
        services.AddMemoryRepository<IRow>("other");
        await using var provider = services.BuildServiceProvider();
        var local = provider.GetRequiredKeyedService<IRepository<IRow>>("local");
        var indexes = provider.GetRequiredKeyedService<IIndexManager<IRow>>("local");
        await local.InitializeAsync();
        await local.SaveManyAsync(Rows());

        permission.Deny = true;
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => indexes.ExplainSearch(Pair));
        Assert.IsEmpty(keyed.Requests);
        permission.Deny = false;
        var plan = indexes.ExplainSearch(Pair);
        Assert.AreEqual(1, plan.ResidualPredicateCount);
        Assert.AreEqual(new IndexIntersection(typeof(IRow), nameof(IRow.Id), nameof(IRow.Shifted),
            512, 256, 288, IndexPredicateKind.Range, IndexPredicateKind.Range), keyed.Requests.Single());
        var matches = await local.QueryManyAsync(Pair).ToListAsync();
        CollectionAssert.AreEquivalent(Enumerable.Range(0, 160).ToArray(), matches.Select(x => x.Id).ToArray());
        Assert.IsEmpty(global.Requests);

        var other = provider.GetRequiredKeyedService<IRepository<IRow>>("other");
        await other.InitializeAsync();
        await other.SaveManyAsync(Rows());
        var otherPlan = provider.GetRequiredKeyedService<IIndexManager<IRow>>("other").ExplainSearch(Pair);
        Assert.AreEqual(160, otherPlan.EstimatedCandidateCount);
        Assert.AreEqual(0, otherPlan.ResidualPredicateCount);
        Assert.HasCount(1, global.Requests);
    }

    [TestMethod]
    public async Task ZeroEstimateCannotTruncateResultsOrContinuationPages()
    {
        var advice = new Advice(0);
        var services = new ServiceCollection();
        services.AddSingleton<IIndexStatistics>(advice);
        services.AddMemoryRepository<IRow>("rows");
        await using var provider = services.BuildServiceProvider();
        var rows = provider.GetRequiredKeyedService<IRepository<IRow>>("rows");
        await rows.InitializeAsync();
        await rows.SaveManyAsync(Rows());
        Expression<Func<IRow, bool>> filter = x => x.Id < 256 && x.Shifted < 256;
        var plan = provider.GetRequiredKeyedService<IIndexManager<IRow>>("rows").ExplainSearch(filter);
        Assert.AreEqual(0, plan.EstimatedCandidateCount);
        Assert.HasCount(128, await rows.QueryManyAsync(filter).ToListAsync());
        var order = QueryOrder<IRow>.By(x => x.Id);
        var actual = new List<int>();
        string? token = null;
        do
        {
            var page = await rows.QueryPageAsync(filter, pageSize: 50, continuation: token, order: order);
            Assert.IsTrue(page.Items.Count > 0);
            actual.AddRange(page.Items.Select(x => x.Id));
            Assert.IsTrue(actual.Count <= 128);
            token = page.NextToken;
        } while (token is not null);
        CollectionAssert.AreEqual(Enumerable.Range(0, 128).ToArray(), actual.ToArray());
    }

    [TestMethod]
    public void ImpossibleOrDeclinedOverlapFallsBackWithoutLosingCandidates()
    {
        var advice = new Advice(null);
        using var store = Open(advice);
        foreach (int? hint in new int?[] { null, -1, 0, 31, 257, int.MaxValue })
        {
            advice.Estimate = hint;
            Assert.AreEqual(144, store.ExplainPlan(Pair).EstimatedCandidateCount);
            Assert.HasCount(160, store.TryEvaluate(Pair)!);
        }
        advice.Estimate = 32;
        Assert.AreEqual(32, store.ExplainPlan(Pair).EstimatedCandidateCount);
        Assert.HasCount(160, store.TryEvaluate(Pair)!);
    }

    [TestMethod]
    public void SingleSmallFullAndProtectedInputsDoNotAskForStatistics()
    {
        var advice = new Advice(160);
        using var store = Open(advice);
        store.ExplainPlan(x => x.Id < 256);
        store.ExplainPlan(x => x.Id < 255 && x.Shifted < 288);
        store.ExplainPlan(x => x.Id < 256 && x.Shifted < 512);
        store.ExplainPlan(x => x.Id < 256 || x.Shifted < 288);
        foreach (var path in new[] { nameof(IRow.Id), nameof(IRow.Shifted) })
        {
            using var guarded = Open(advice, path);
            Assert.AreEqual(144, guarded.ExplainPlan(Pair).EstimatedCandidateCount);
        }
        Assert.IsEmpty(advice.Requests);
        Assert.AreEqual(160, store.ExplainPlan(Pair).EstimatedCandidateCount);
        Assert.HasCount(1, advice.Requests);
    }

    private static SearchIndexStore<IRow> Open(IIndexStatistics statistics, string? protectedPath = null)
    {
        var definitions = SearchIndexDiscovery.Discover(typeof(IRow))
            .Select(d => d.Path == protectedPath ? d with { Protected = true } : d).ToArray();
        var store = new SearchIndexStore<IRow>(null, definitions, SearchIndexServices.Default with { Statistics = statistics });
        foreach (var row in Rows()) store.Upsert(row.Id.ToString(), row);
        return store;
    }
}
