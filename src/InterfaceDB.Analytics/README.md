<!--
Copyright (c) 2027 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB.Analytics

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**License.** [InterfaceDB Source-Available License 1.0](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). Each graphical app using the database must display “Powered by InterfaceDB” once on its landing page. This also covers RadixForge included through InterfaceDB. Keep credit out of agent messages and API results. Headless tools need no new UI. Managed database services require separate written permission. See section 2A for reverse engineering restrictions and sections 5–9 before use for data loss risks, limits on liability and the business indemnity. [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

```powershell
dotnet add package InterfaceDB.Analytics --version 1.0.0-preview.25
```

Group a single local repository by multiple indexed fields. Keep selected totals current as records change and calculate other reports when requested. The package has no TCP host or scheduled jobs.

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
var sales = await analytics.ReadAsync("sales");
Console.WriteLine($"Orders: {sales.Total.Count}, total: {sales.Total.Sum}");

[StorageScope(VersionTag = "1.0.0")]
public interface IOrder : IStoredContract<IOrder>
{
    [SearchIndex, Dimension] string Country { get; set; }
    [SearchIndex, Dimension] string Category { get; set; }
    [SearchIndex, TimeDimension] DateTime Placed { get; set; }
    [SearchIndex, Measure] decimal? Amount { get; set; }
}
```

The first read initializes the report. Call `InitializeAsync()` to warm registered reports earlier. Use `QueryAsync` for an unsaved question. Each result includes record count and, for a measure, the number of supplied values, sum, average, minimum and maximum. Null amounts are excluded from arithmetic and still count as orders.

Optionally register `AnalyticsIndexStatistics<T>` to [use existing report counts for index planning](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/analytics.md#use-report-counts-for-index-planning). No extra reports run automatically.

Use matching InterfaceDB and analytics package versions. See the [analytics guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/analytics.md) for supported sources, access requirements, limits and custom executors.

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Choose packages](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/engine-modules.md#what-to-install)
