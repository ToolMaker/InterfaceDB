<!--
Copyright (c) 2027 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Local analytics

Use **InterfaceDB.Analytics** to answer questions such as “How much did we sell each month in each country?” It is an optional .NET 10 package. Each report uses one repository. The application chooses which reports to keep up to date.

| What you need | What to call |
| --- | --- |
| Total records in the store | `CountAsync()` |
| A dashboard you open repeatedly | Register with `Maintain`, then call `ReadAsync(name)` |
| A one-time question | `QueryAsync(query)` |
| A single grouping described by an existing `GroupQuery` | `QueryGroupAsync(query)` with declared analytics fields |
| A summary of a stream the application already has | [Use IGroup](cache-and-groups.md#define-a-group) |

## Run a monthly sales report

Reference `InterfaceDB.Analytics` and `Microsoft.Extensions.DependencyInjection` from a .NET 10 console app. Use matching InterfaceDB packages from the same build. In a source checkout you can reference [the analytics project](../src/InterfaceDB.Analytics/InterfaceDB.Analytics.csproj) directly.

Use the same repository key for the data and analytics registrations. This example saves an order, checks the report, updates the order and checks the total again.

```csharp
using InterfaceDB.Analytics;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddMemoryRepository<IOrder>("orders");
services.AddAnalytics<IOrder>("orders", reports => reports.Maintain("sales",
    new AnalyticsQuery<IOrder>()
        .Where(x => x.Category, "Electronics")
        .GroupBy(x => x.Country)
        .GroupBy(x => x.Placed, AnalyticsPeriod.Month)
        .Measure(x => x.Amount)));

await using var provider = services.BuildServiceProvider();
var analytics = provider.GetRequiredKeyedService<IAnalyticsRepository<IOrder>>("orders");
var orders = provider.GetRequiredKeyedService<IRepository<IOrder>>("orders");
await orders.InitializeAsync();
var order = await orders.SaveAsync(new Order
{
    Country = "ZA", Category = "Electronics",
    Placed = new DateTime(2026, 5, 1), Amount = 100m
});
var sales = await analytics.ReadAsync("sales");
Console.WriteLine(sales.Total.Sum);
order.Amount = 150m;
await orders.SaveAsync(order);
var updated = await analytics.ReadAsync("sales");
Console.WriteLine(updated.Total.Sum);

[StorageScope(VersionTag = "1.0.0")]
public interface IOrder : IStoredContract<IOrder>
{
    [SearchIndex, Dimension] string Country { get; set; }
    [SearchIndex, Dimension] string Category { get; set; }
    [SearchIndex, TimeDimension] DateTime Placed { get; set; }
    [SearchIndex, Measure] decimal? Amount { get; set; }
}
public class Order : IOrder
{
    public string Country { get; set; } = "";
    public string Category { get; set; } = "";
    public DateTime Placed { get; set; }
    public decimal? Amount { get; set; }
    public IObjectEnvelope<IOrder>? Envelope { get; private set; }
}
```

The first total is 100. The next is 150. Each result is a snapshot, so the first result still shows 100. For this query, `sales.Groups[0].Dimensions[0]` is the country and `Dimensions[1]` is the first day of the month. Each group's `Totals` has the same fields as the overall `Total`. Sort the groups for display if you need a particular order.

## Choose fields and filters

A **dimension** is a way to split records into groups. A **measure** is the number to summarize. Mark at least one indexed property on the contract. The same record supplies the labels and amount.

| Declaration | Use |
| --- | --- |
| `[SearchIndex, Dimension]` | Group by an exact indexed value, such as country. |
| `[SearchIndex, TimeDimension]` | Use a range-indexed `DateTime` or `DateTimeOffset`. Group by the original value, day, month or year. |
| `[SearchIndex, Measure]` | Summarize an indexed integer or decimal, including nullable amounts. |

For calendar groups, `DateTime` uses the supplied calendar date and `DateTimeOffset` uses UTC. Day and month labels are `DateOnly` values. A year is an integer. Store a separate indexed business date if your reporting day follows a particular time zone.

For a one-time question, insert this before the interface declaration in the example.

```csharp
var largeOrders = await analytics.QueryAsync(new AnalyticsQuery<IOrder>()
    .Where(x => x.Category, "Electronics")
    .Where(x => x.Amount, AnalyticsComparison.GreaterThanOrEqual, 120m)
    .GroupBy(x => x.Country)
    .Measure(x => x.Amount));
Console.WriteLine(largeOrders.Total.Count); // 1
```

Each selector names a direct property. Use a value of the property's type. All filters must match. String comparisons are ordinal and case-sensitive. Ordered comparisons require a range index and skip missing values. Use equality or inequality to test for a missing value. A query is immutable and supports up to 64 filters, 16 grouping fields and one measure.

Every result includes a record count. With amounts of 100, 0 and `null`, `Count` is 3, `ValueCount` is 2, `Sum` is 100, `Average` is 50, `Minimum` is 0 and `Maximum` is 100. Without any supplied amounts, the four numeric summaries are null. A missing country forms its own group, separate from an empty string. See [missing values and deletions](cache-and-groups.md#when-a-value-is-missing).

## When do totals change?

The first read builds a maintained report. Call `await analytics.InitializeAsync()` at startup to warm all registered reports. After that, commits flag changes and the next read applies them before returning. No scheduled job is needed. Unsaved edits and rollbacks leave totals unchanged. Moving an order moves its contribution between groups. Deleting it removes the contribution once.

Local report state lives in memory. A restart or a large burst of changes can require a fresh calculation. A missing cache entry cannot prove a deletion. If the source cannot verify a complete result, the read fails. The caller can retry an `AnalyticsConcurrencyException` after competing writes settle.

- `VerifiedAt` records when the result was calculated and verified. Reusing the same result keeps that time.
- `Version` is local to a reader. It cannot resume a query or compare two stores.
- `RowsExamined` counts candidates or changes inspected on this read. An unchanged maintained report can return zero even if it includes thousands of orders.
- `Rebuilt` identifies a calculation from a snapshot.

## Control cost and access

An exact equality filter can reduce the initial candidates. Other filters can still require checking every candidate. Only the requested indexed values are used. A maintained report keeps information for matching records, groups and distinct amounts so that edits and deletions can be reflected. Choose it for recurring questions. An occasional query releases its working state after the calculation.

The default limits per report are 100,000 candidate rows and 1,000 distinct groups. The row limit also bounds the number of matching records kept for updates. A plain store count can read the count directly. Set `reports.Limits = new AnalyticsLimits(MaximumRows: 200_000, MaximumGroups: 2_000);` inside the registration callback to change the limits. A limit or arithmetic error fails the read without publishing partial totals.

The built-in source needs a complete, authorized local view. It checks access on each read, including cached results, and requires permission to use and read the selected fields. It has been tested with Memory, SegmentCore, Atlas, block storage and ordered trees, including the resident variants of the latter two. File, composite and TCP repositories require another source. Contracts with storage access scopes, claim fields or whole-record encryption require a suitable authorized source. Protected index fields cannot be declared for local analytics. Never treat denied access as zero records.

## Use report counts for index planning

When two equality filters regularly match many of the same records, the [query planner](query-planning.md#estimating-how-many-records-match-both-filters) can use a measured fraction. This option is useful only when typical searches have a similar overlap. The default planner works without analytics.

Add `using InterfaceDB.Engine.Indexes;` to the example. Before building the service provider, register a separate statistics instance for this store.

```csharp
var statistics = new AnalyticsIndexStatistics<IOrder>();
services.AddKeyedSingleton<IIndexStatistics>("orders", statistics);
```

Suppose existing reports on the same population show 800 orders in the selected country, 500 in the category and 450 in both. Supply the verified counts outside the query path.

```csharp
statistics.SetEqualityOverlap(nameof(IOrder.Country), nameof(IOrder.Category),
    firstCount: 800, secondCount: 500, bothCount: 450);
```

The provider records `450 / 500 = 90%` for the pair. If a later query has a smaller input of 400 orders, it estimates 360 shared orders. Both fields must be exact indexed dimensions. Either field order works. Other contracts, unconfigured pairs and range or text operations use the default estimate.

**The fraction applies to every pair of values for these two fields.** If one country typically overlaps a category by 90% and another by 5%, leave the pair unconfigured. An inaccurate estimate can cause extra record reads. Every returned record must still pass both filters.

Use counts already available from trusted reports. The provider does no counting or background polling. Call `SetEqualityOverlap` again to replace a measurement, or supply three zero counts to withdraw it. Configuration is in memory. Retained space is `O(P)` for `P` configured pairs. Expected lookup time is `O(1)` for bounded field names. No filter values or orders are retained.

## Choose an executor per report

The default executor runs locally. Applications can register another `IAnalyticsExecutor<T>` under a key containing the store and executor names. For example, with an application-supplied `IAnalyticsExecutor<IOrder> alternate`, use the following registrations in place of the analytics registration above.

```csharp
services.AddKeyedSingleton<IAnalyticsExecutor<IOrder>>(
    new AnalyticsExecutorKey("orders", "reporting"), alternate);
services.AddAnalytics<IOrder>("orders", reports =>
{
    reports.Maintain("by-country", new AnalyticsQuery<IOrder>().GroupBy(x => x.Country));
    reports.Maintain("sales", new AnalyticsQuery<IOrder>()
        .Where(x => x.Category, "Electronics")
        .GroupBy(x => x.Country)
        .GroupBy(x => x.Placed, AnalyticsPeriod.Month)
        .Measure(x => x.Amount), executor: "reporting");
});
```

Here `by-country`, store counts and one-time questions use the local default. Only `sales` uses the alternate executor. A missing named executor fails resolution. To replace the default for a store, register `IAnalyticsExecutor<IOrder>` under the store key itself.

An executor opens an `IAnalyticsReport` and owns the execution rules. The repository disposes the opened report. Each read must check the caller's access, respect cancellation and return a complete authorized result. To keep local calculations and change only the input, register [`IAnalyticsIndexSource<T>`](../src/InterfaceDB.Analytics/IndexSource.cs) under the store key. Supply a complete committed view first, retain changes until acknowledged, and provide a new complete view if changes are lost. Keep different data scopes isolated.

A [separate remote service](roadmaps.md#live-analytics-proposal) is future work. This package opens no TCP port and has no remote synchronization or wait-for-current setting.
