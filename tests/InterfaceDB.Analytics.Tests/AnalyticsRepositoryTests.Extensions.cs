// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Analytics;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Reporting;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Analytics;

public sealed partial class AnalyticsRepositoryTests
{
    public interface IInvalidDimension : IStoredContract<IInvalidDimension>
    {
        [Dimension] string Unindexed { get; set; }
    }

    public interface IInvalidMeasure : IStoredContract<IInvalidMeasure>
    {
        [SearchIndex, Measure] string Price { get; set; }
    }

    public interface IInvalidCalendar : IStoredContract<IInvalidCalendar>
    {
        [TimeDimension, SearchIndex(SearchIndexMode.Exact)] DateTime Date { get; set; }
    }

    [TestMethod]
    public void RegistrationRejectsMissingIndexesInvalidRolesAndMalformedQueries()
    {
        var services = new ServiceCollection();
        StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() =>
            services.AddAnalytics<IInvalidDimension>()).Message, nameof(IInvalidDimension.Unindexed));
        Assert.ThrowsExactly<InvalidOperationException>(() => services.AddAnalytics<IInvalidMeasure>());
        Assert.ThrowsExactly<InvalidOperationException>(() => services.AddAnalytics<IInvalidCalendar>());
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => services.AddAnalytics<IOrder>(o => o.Limits = new(0, 1)));
        Assert.ThrowsExactly<ArgumentException>(() => services.AddAnalytics<IOrder>(
            o => o.Maintain("a", Sales).Maintain("a", Sales)));
        Assert.ThrowsExactly<InvalidOperationException>(() => services.AddAnalytics<IOrder>(
            o => o.Maintain("a", new AnalyticsQuery<IOrder>().GroupBy(x => x.Id))));
        Assert.ThrowsExactly<InvalidOperationException>(() => services.AddAnalytics<IOrder>(
            o => o.Maintain("a", new AnalyticsQuery<IOrder>().Measure(x => x.Country))));
        Assert.ThrowsExactly<InvalidOperationException>(() => services.AddAnalytics<IOrder>(
            o => o.Maintain("a", new AnalyticsQuery<IOrder>().GroupBy(x => x.Country, AnalyticsPeriod.Year))));
        Assert.ThrowsExactly<InvalidOperationException>(() => services.AddAnalytics<IOrder>(
            o => o.Maintain("a", Sales.Where(x => x.Country, AnalyticsComparison.GreaterThan, "UK"))));
        Assert.ThrowsExactly<ArgumentException>(() => Sales.GroupBy(x => x.Country!.Length));
        Assert.ThrowsExactly<ArgumentException>(() => Sales.GroupBy(x => x.Country));
        Assert.ThrowsExactly<ArgumentException>(() => Sales.Where(x => x.Amount, AnalyticsComparison.LessThan, null));
        Assert.ThrowsExactly<InvalidOperationException>(() => Sales.Measure(x => x.Amount));
    }

    [TestMethod]
    public async Task IndexedSingleGroupMatchesStreamingGroupForAllOperations()
    {
        await using var provider = Open();
        var store = await Orders(provider);
        var data = new[]
        {
            new Order { Id = 1, Country = "ZA", Amount = 100m },
            new Order { Id = 2, Country = "ZA", Amount = 0m },
            new Order { Id = 3, Country = null, Amount = null },
            new Order { Id = 4, Country = "", Amount = 25m }
        };
        await store.SaveManyAsync(data);
        var reports = Analytics(provider);
        IGroup streaming = new StreamingGroup();
        foreach (var operation in Enum.GetValues<GroupOperation>())
        {
            var expected = await streaming.CalculateAsync(operation, Inputs(), 5, 5);
            var actual = await reports.QueryGroupAsync(new(nameof(IOrder.Country), operation, nameof(IOrder.Amount)));
            Assert.AreEqual(expected.Records, actual.Records);
            Assert.AreEqual(expected.Total, actual.Total);
            CollectionAssert.AreEqual(expected.Rows, actual.Rows);
        }
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            reports.QueryGroupAsync(new(nameof(IOrder.Id), GroupOperation.Count)).AsTask());

        async IAsyncEnumerable<GroupInput> Inputs()
        {
            await Task.CompletedTask;
            foreach (var order in data) yield return new(order.Country, order.Amount);
        }
    }

    private sealed class Alternate : IAnalyticsExecutor<IOrder>
    {
        internal int Opened, Closed;
        public IAnalyticsReport Open(AnalyticsQuery<IOrder> query, AnalyticsLimits limits, bool maintain)
        {
            Assert.IsTrue(maintain);
            Assert.AreEqual(nameof(IOrder.Amount), query.MeasureField);
            Assert.AreEqual(2, query.Dimensions.Length);
            Assert.AreEqual(Product.Shoes, query.Filters.Single().Value);
            Opened++;
            return new TestReport(this);
        }

        private sealed class TestReport(Alternate owner) : IAnalyticsReport
        {
            public ValueTask<AnalyticsResult> ReadAsync(CancellationToken cancellationToken)
                => ValueTask.FromResult(new AnalyticsResult(new(1, 1, 75m, 75m, 75m, 75m), [], 5, DateTimeOffset.UtcNow, 0, false));

            public ValueTask DisposeAsync()
            {
                owner.Closed++;
                return ValueTask.CompletedTask;
            }
        }
    }

    [TestMethod]
    public async Task RegistrationRoutesOneReportToAnotherExecutorAndKeepsLocalQuestionsLocal()
    {
        var alternate = new Alternate();
        var services = new ServiceCollection().AddMemoryRepository<IOrder>("shop")
            .AddKeyedSingleton<IAnalyticsExecutor<IOrder>>(new AnalyticsExecutorKey("shop", "separate"), alternate)
            .AddAnalytics<IOrder>("shop", options => options.Maintain("offloaded", Sales, "separate").Maintain("local", Sales));
        await using (var provider = services.BuildServiceProvider())
        {
            var reports = Analytics(provider);
            Assert.AreEqual(0, alternate.Opened);
            await reports.InitializeAsync();
            Assert.AreEqual(75m, (await reports.ReadAsync("offloaded")).Total.Sum);
            Assert.AreEqual(0L, (await reports.ReadAsync("local")).Total.Count);
            Assert.AreEqual(0L, (await reports.QueryAsync(Sales)).Total.Count);
            Assert.AreEqual(1, alternate.Opened);
        }
        Assert.AreEqual(1, alternate.Closed);
    }

    private sealed class FakeSource : IAnalyticsIndexSource<IOrder>
    {
        internal int Opened, Disposed, Captures;
        internal bool Moving, Short, Unavailable;
        public ValueTask<IAnalyticsReader> OpenAsync(IReadOnlyList<string> fields,
            IReadOnlyList<AnalyticsFilter> filters, bool trackChanges, CancellationToken cancellationToken)
        {
            Assert.HasCount(1, fields);
            Assert.AreEqual(nameof(IOrder.Amount), fields[0]);
            Opened++;
            return ValueTask.FromResult<IAnalyticsReader>(new Reader(this));
        }

        private sealed class Reader(FakeSource source) : IAnalyticsReader
        {
            public void Authorize()
            {
                if (source.Unavailable) throw new IOException("Unavailable");
            }

            public bool IsCurrent(long version) => version == source.Captures;
            public void Dispose() => source.Disposed++;
            public ValueTask<IAnalyticsView> CaptureAsync(CancellationToken cancellationToken)
                => ValueTask.FromResult<IAnalyticsView>(new View(source, ++source.Captures));
        }

        private sealed class View(FakeSource source, int version) : IAnalyticsView
        {
            public long Version => version;
            public bool IsSnapshot => true;
            public int RecordCount => 1;
            public void Visit(Action<string, object?[]?> receive, CancellationToken cancellationToken)
            {
                if (!source.Short) receive("order", [(decimal)version]);
            }
            public bool TryAccept() => version != 1 && !source.Moving;
            public void Dispose() { }
        }
    }

    [TestMethod]
    public async Task CustomSourceCannotPublishAnUnverifiedPartialOrUnavailableReport()
    {
        var source = new FakeSource();
        await using var provider = new ServiceCollection()
            .AddSingleton<IAnalyticsIndexSource<IOrder>>(source)
            .AddAnalytics<IOrder>(o => o.Maintain("amount", new AnalyticsQuery<IOrder>().Measure(x => x.Amount)))
            .BuildServiceProvider();
        var reports = provider.GetRequiredService<IAnalyticsRepository<IOrder>>();
        Assert.AreEqual(2m, (await reports.ReadAsync("amount")).Total.Sum);
        Assert.AreEqual(2, source.Opened);
        source.Unavailable = true;
        await Assert.ThrowsExactlyAsync<IOException>(() => reports.ReadAsync("amount").AsTask());
        source.Unavailable = false;
        Assert.AreEqual(0, (await reports.ReadAsync("amount")).RowsExamined);
        source.Captures++;
        source.Short = true;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => reports.ReadAsync("amount").AsTask());
        source.Short = false;
        source.Moving = true;
        int previous = source.Captures;
        await Assert.ThrowsExactlyAsync<AnalyticsConcurrencyException>(() => reports.ReadAsync("amount").AsTask());
        Assert.AreEqual(previous + 3, source.Captures);
        Assert.AreEqual(source.Opened, source.Disposed);
    }
}
