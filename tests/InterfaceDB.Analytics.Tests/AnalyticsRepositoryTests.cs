// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Analytics;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Analytics;

[TestClass]
public sealed partial class AnalyticsRepositoryTests
{
    public enum Product { Food, Shoes }

    public interface ILocation
    {
        [Dimension, SearchIndex] string? Country { get; set; }
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface IOrder : IStoredContract<IOrder>, ILocation
    {
        [SearchIndex] int Id { get; set; }
        [Dimension, SearchIndex] Product Category { get; set; }
        [TimeDimension, SearchIndex(SearchIndexMode.Range)] DateTimeOffset Placed { get; set; }
        [Measure, SearchIndex] decimal? Amount { get; set; }
    }

    public sealed class Order : IOrder
    {
        public IObjectEnvelope<IOrder>? Envelope { get; private set; }
        public int Id { get; set; }
        public string? Country { get; set; } = "ZA";
        public Product Category { get; set; }
        public DateTimeOffset Placed { get; set; } = new(2026, 2, 1, 1, 0, 0, TimeSpan.FromHours(2));
        public decimal? Amount { get; set; }
    }

    private static AnalyticsQuery<IOrder> Sales => new AnalyticsQuery<IOrder>()
        .Where(x => x.Category, Product.Shoes)
        .GroupBy(x => x.Country)
        .GroupBy(x => x.Placed, AnalyticsPeriod.Month)
        .Measure(x => x.Amount);

    private static ServiceProvider Open(Action<IServiceCollection>? register = null, AnalyticsLimits? limits = null)
    {
        var services = new ServiceCollection();
        register?.Invoke(services);
        services.AddMemoryRepository<IOrder>("shop");
        services.AddAnalytics<IOrder>("shop", reports =>
        {
            if (limits is not null) reports.Limits = limits;
            reports.Maintain("sales", Sales);
        });
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private static IAnalyticsRepository<IOrder> Analytics(IServiceProvider provider)
        => provider.GetRequiredKeyedService<IAnalyticsRepository<IOrder>>("shop");

    private static async Task<IRepository<IOrder>> Orders(IServiceProvider provider)
    {
        var store = provider.GetRequiredKeyedService<IRepository<IOrder>>("shop");
        await store.InitializeAsync();
        return store;
    }

    [TestMethod]
    public async Task OverlapChangesPlanningOnlyForTheMeasuredPairAndKeepsTheFullFilter()
    {
        var statistics = new AnalyticsIndexStatistics<IOrder>();
        await using var provider = Open(s => s.AddKeyedSingleton<IIndexStatistics>("shop", statistics));
        var store = await Orders(provider);
        await store.SaveManyAsync(Enumerable.Range(0, 1024).Select(i => (IOrder)new Order
        {
            Id = i, Country = i < 512 ? "ZA" : "UK", Category = i < 256 ? Product.Shoes : Product.Food
        }));
        var reports = Analytics(provider);
        var country = new AnalyticsQuery<IOrder>().Where(x => x.Country, "ZA");
        var category = new AnalyticsQuery<IOrder>().Where(x => x.Category, Product.Shoes);
        var indexes = provider.GetRequiredKeyedService<IIndexManager<IOrder>>("shop");
        System.Linq.Expressions.Expression<Func<IOrder, bool>> filter =
            x => x.Country == "ZA" && x.Category == Product.Shoes;
        Assert.AreEqual(128, indexes.ExplainSearch(filter).EstimatedCandidateCount);

        var inCountry = await reports.QueryAsync(country);
        var shoes = await reports.QueryAsync(category);
        var both = await reports.QueryAsync(country.Where(x => x.Category, Product.Shoes));
        statistics.SetEqualityOverlap(nameof(IOrder.Country), nameof(IOrder.Category),
            inCountry.Total.Count, shoes.Total.Count, both.Total.Count);
        var updated = indexes.ExplainSearch(filter);
        Assert.AreEqual(256, updated.EstimatedCandidateCount);
        Assert.AreEqual(1, updated.ResidualPredicateCount);
        Assert.HasCount(256, await store.QueryManyAsync(filter).ToListAsync());
        // Same fields but different constants. The hint is only a cost estimate.
        Assert.IsEmpty(await store.QueryManyAsync(x => x.Country == "UK" && x.Category == Product.Shoes).ToListAsync());

        var input = new IndexIntersection(typeof(IOrder), nameof(IOrder.Category), nameof(IOrder.Country),
            1024, 260, 500, IndexPredicateKind.Equality, IndexPredicateKind.Equality);
        Assert.AreEqual(260, statistics.EstimateIntersection(input));
        Assert.IsNull(statistics.EstimateIntersection(input with { Contract = typeof(Order) }));
        Assert.IsNull(statistics.EstimateIntersection(input with { LeftKind = IndexPredicateKind.Range }));
        Assert.IsNull(statistics.EstimateIntersection(input with { RightPath = nameof(IOrder.Id) }));
        statistics.SetEqualityOverlap(nameof(IOrder.Category), nameof(IOrder.Country), 4, 8, 3);
        Assert.AreEqual(195, statistics.EstimateIntersection(input));
        statistics.SetEqualityOverlap(nameof(IOrder.Category), nameof(IOrder.Country), 0, 8, 0);
        Assert.AreEqual(128, indexes.ExplainSearch(filter).EstimatedCandidateCount);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            statistics.SetEqualityOverlap(nameof(IOrder.Category), nameof(IOrder.Amount), 2, 3, 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            statistics.SetEqualityOverlap(nameof(IOrder.Category), nameof(IOrder.Country), 2, 3, 3));
    }

    [TestMethod]
    public async Task Local_RebuildsAfterALargeChangeBurstThenResumesIncrementalReads()
    {
        await using var provider = Open();
        var store = await Orders(provider);
        var reports = Analytics(provider);
        await reports.InitializeAsync();
        var orders = await store.SaveManyAsync(Enumerable.Range(1, 4097)
            .Select(i => (IOrder)new Order { Id = i, Category = Product.Shoes, Amount = 1 }));
        var refreshed = await reports.ReadAsync("sales");
        Assert.IsTrue(refreshed.Rebuilt);
        Assert.AreEqual(4097L, refreshed.Total.Count);
        Assert.AreEqual(4097m, refreshed.Total.Sum);
        orders[0].Amount = 4;
        await store.SaveAsync(orders[0]);
        var next = await reports.ReadAsync("sales");
        Assert.IsFalse(next.Rebuilt);
        Assert.AreEqual(1, next.RowsExamined);
        Assert.AreEqual(4100m, next.Total.Sum);
    }

    [TestMethod]
    public async Task Local_ReadsCurrentChangesAndUsesTheSmallestExactPosting()
    {
        await using var provider = Open();
        var store = await Orders(provider);
        var rows = await store.SaveManyAsync([
            new Order { Id = 1, Category = Product.Shoes, Amount = 100 },
            new Order { Id = 2, Category = Product.Shoes, Amount = 0 },
            new Order { Id = 3, Category = Product.Shoes, Amount = null },
            new Order { Id = 4, Category = Product.Food, Amount = 75 }
        ]);
        var reports = Analytics(provider);
        Assert.AreEqual(4L, await reports.CountAsync());
        var first = await reports.ReadAsync("sales");
        Assert.AreEqual(3, first.RowsExamined);
        Assert.IsTrue(first.Rebuilt);
        Assert.AreEqual(new AnalyticsTotals(3, 2, 100, 50, 0, 100), first.Total);
        var group = first.Groups.Single();
        Assert.AreEqual("ZA", group.Dimensions[0]);
        Assert.AreEqual(new DateOnly(2026, 1, 1), group.Dimensions[1]);

        rows[0].Amount = 150;
        Assert.AreEqual(0, (await reports.ReadAsync("sales")).RowsExamined);
        var changed = await store.SaveAsync(rows[0]);
        changed.Country = "UK";
        changed = await store.SaveAsync(changed);
        var moved = await reports.ReadAsync("sales");
        Assert.IsFalse(moved.Rebuilt);
        Assert.AreEqual(1, moved.RowsExamined);
        Assert.AreEqual(150m, moved.Total.Sum);
        Assert.AreEqual(2, moved.Groups.Count);
        Assert.AreEqual(150m, moved.Groups.Single(x => Equals("UK", x.Dimensions[0])).Totals.Sum);
        Assert.AreEqual(100m, first.Total.Sum);
        Assert.AreEqual(3L, group.Totals.Count);

        rows[3].Category = Product.Shoes;
        await store.SaveAsync(rows[3]);
        changed.Category = Product.Food;
        await store.SaveAsync(changed);
        Assert.IsTrue(await store.DeleteAsync(rows[1]));
        var after = await reports.ReadAsync("sales");
        Assert.AreEqual(3, after.RowsExamined);
        Assert.AreEqual(new AnalyticsTotals(2, 1, 75, 75, 75, 75), after.Total);
        Assert.HasCount(1, after.Groups);
        Assert.AreEqual(3L, await reports.CountAsync());
        Assert.AreEqual(after.Total, (await reports.QueryAsync(Sales)).Total);
        Assert.AreEqual(0, (await reports.ReadAsync("sales")).RowsExamined);
    }

    [TestMethod]
    public async Task Local_NullValuesOrdinalFiltersAndCalendarBoundaries()
    {
        await using var provider = Open();
        var reports = Analytics(provider);
        await reports.InitializeAsync();
        Assert.AreEqual(0L, await reports.CountAsync());
        var store = await Orders(provider);
        await store.SaveManyAsync([
            new Order { Country = null, Id = 1, Amount = null },
            new Order { Country = "", Id = 2, Amount = 0 },
            new Order { Country = "za", Id = 3, Amount = 2 },
            new Order { Country = "ZA", Id = 4, Amount = 4 }
        ]);
        var grouped = await reports.QueryAsync(new AnalyticsQuery<IOrder>().GroupBy(x => x.Country).Measure(x => x.Amount));
        Assert.HasCount(4, grouped.Groups);
        Assert.IsNull(grouped.Groups.Single(g => g.Dimensions[0] is null).Totals.Sum);
        Assert.AreEqual(0m, grouped.Groups.Single(g => Equals(g.Dimensions[0], "")).Totals.Sum);
        var subset = await reports.QueryAsync(new AnalyticsQuery<IOrder>()
            .Where(x => x.Amount, AnalyticsComparison.GreaterThanOrEqual, 2m)
            .Where(x => x.Country, AnalyticsComparison.NotEqual, "za")
            .GroupBy(x => x.Placed, AnalyticsPeriod.Year)
            .GroupBy(x => x.Placed, AnalyticsPeriod.Day)
            .Measure(x => x.Amount));
        Assert.AreEqual(1L, subset.Total.Count);
        Assert.AreEqual(4m, subset.Total.Sum);
        Assert.AreEqual(2026, subset.Groups.Single().Dimensions[0]);
        Assert.AreEqual(new DateOnly(2026, 1, 31), subset.Groups.Single().Dimensions[1]);
        var missing = await reports.QueryAsync(new AnalyticsQuery<IOrder>().Where(x => x.Amount, null));
        Assert.AreEqual(1L, missing.Total.Count);
        Assert.IsEmpty(missing.Groups);
        Assert.AreEqual(1L, (await reports.QueryAsync(new AnalyticsQuery<IOrder>()
            .Where(x => x.Category, Product.Food).Where(x => x.Country, "ZA"))).RowsExamined);
    }

    [TestMethod]
    public async Task Local_LimitsApplyAfterPruningAndFailureDoesNotPoisonSubsequentReads()
    {
        await using var provider = Open(limits: new(2, 1));
        var store = await Orders(provider);
        await store.SaveManyAsync([new Order { Id = 1 }, new Order { Id = 2 },
            new Order { Id = 3, Category = Product.Shoes, Amount = 50 }]);
        var reports = Analytics(provider);
        Assert.AreEqual(3L, await reports.CountAsync());
        Assert.AreEqual(50m, (await reports.ReadAsync("sales")).Total.Sum);
        await Assert.ThrowsExactlyAsync<AnalyticsLimitException>(() =>
            reports.QueryAsync(new AnalyticsQuery<IOrder>().GroupBy(x => x.Country)).AsTask());

        var uk = await store.SaveAsync(new Order { Id = 4, Country = "UK", Category = Product.Shoes });
        await Assert.ThrowsExactlyAsync<AnalyticsLimitException>(() => reports.ReadAsync("sales").AsTask());
        await store.DeleteAsync(uk);
        Assert.AreEqual(50m, (await reports.ReadAsync("sales")).Total.Sum);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => reports.ReadAsync("sales", cancellation.Token).AsTask());
        Assert.AreEqual(0, (await reports.ReadAsync("sales")).RowsExamined);
    }

    private sealed class Access : IPropertyAccessPolicy
    {
        internal string? Denied;
        public bool IsAllowed(in QueryAccessRequest request)
            => request.Operation != QueryAccessOperation.Read || request.PropertyPath != Denied;
        public bool IsAllowedWhenHidden(in QueryAccessRequest request) => false;
    }

    [TestMethod]
    public async Task Local_RechecksAccessOnCacheHitsAndIsolatesNamedRegistrations()
    {
        var access = new Access();
        await using var provider = Open(services =>
        {
            services.AddKeyedSingleton<IQueryAccessPolicy>("shop", access);
            services.AddMemoryRepository<IOrder>("second");
            services.AddAnalytics<IOrder>("second", o => o.Maintain("sales", Sales));
        });
        await (await Orders(provider)).SaveAsync(new Order { Category = Product.Shoes, Amount = 100 });
        var reports = Analytics(provider);
        Assert.AreEqual(100m, (await reports.ReadAsync("sales")).Total.Sum);
        Assert.AreEqual(0L, (await provider.GetRequiredKeyedService<IAnalyticsRepository<IOrder>>("second")
            .ReadAsync("sales")).Total.Count);
        access.Denied = nameof(IOrder.Amount);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => reports.ReadAsync("sales").AsTask());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => reports.CountAsync().AsTask());
        access.Denied = null;
        var resumed = await reports.ReadAsync("sales");
        Assert.AreEqual(100m, resumed.Total.Sum);
        Assert.AreEqual(0, resumed.RowsExamined);
        access.Denied = nameof(IOrder.Category);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => reports.QueryAsync(Sales).AsTask());
    }
}
