// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Analytics;

namespace InterfaceDB.Development.Tests.Analytics;

[TestClass]
public sealed class AnalyticsAggregateTests
{
    private static AnalyticsResult Read(LocalAggregate aggregate, CancellationToken token = default)
        => aggregate.Result(3, DateTimeOffset.UnixEpoch, 5, false, token);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MissingAmountsAndLabelsStayDistinctFromZeroAndEmptyStrings(bool tracked)
    {
        var state = new LocalAggregate(tracked, true, 2);
        Assert.AreEqual(new AnalyticsTotals(0, 0, null, null, null, null), Read(state).Total);
        state.Apply("a", [null, "A"], 100m);
        state.Apply("b", [null, "A"], 0m);
        state.Apply("c", ["", "A"], null);
        var report = Read(state);
        Assert.AreEqual(new AnalyticsTotals(3, 2, 100m, 50m, 0m, 100m), report.Total);
        Assert.HasCount(2, report.Groups);
        Assert.AreEqual(new AnalyticsTotals(2, 2, 100m, 50m, 0m, 100m),
            report.Groups.Single(g => g.Dimensions[0] is null).Totals);
        Assert.AreEqual(new AnalyticsTotals(1, 0, null, null, null, null),
            report.Groups.Single(g => g.Dimensions[0] is "").Totals);
    }

    [TestMethod]
    public void ReplayedUpdatesMovesAndDeletesPreserveOlderResults()
    {
        var state = new LocalAggregate(true, true, 2);
        state.Apply("a", ["ZA", 1], 20m);
        state.Apply("b", ["ZA", 2], 75m);
        var before = Read(state);
        state.Apply("a", ["ZA", 1], 20m);
        var replay = Read(state);
        Assert.AreSame(before.Groups[0], replay.Groups[0]);
        Assert.AreSame(before.Groups[1], replay.Groups[1]);
        state.Apply("a", ["AU", 3], 40m);
        Assert.AreEqual(new AnalyticsTotals(2, 2, 115m, 57.5m, 40m, 75m), Read(state).Total);
        state.Apply("a", ["ZA", 2], 40m);
        Assert.AreEqual(2L, Read(state).Groups.Single().Totals.Count);
        state.Apply("b", null, null);
        state.Apply("b", null, null);
        Assert.AreEqual(new AnalyticsTotals(1, 1, 40m, 40m, 40m, 40m), Read(state).Total);
        Assert.AreEqual(new AnalyticsTotals(2, 2, 95m, 47.5m, 20m, 75m), before.Total);
        Assert.AreEqual(20m, before.Groups.Single(g => g.Dimensions[1] is 1).Totals.Sum);
        Assert.ThrowsExactly<NotSupportedException>(() => ((IList<object?>)before.Groups[0].Dimensions)[0] = "change");
        Assert.ThrowsExactly<NotSupportedException>(() => ((IList<AnalyticsGroup>)before.Groups).Clear());
    }

    [TestMethod]
    public void TiesSurviveUntilLastCopyAndEmptyGroupsDisappear()
    {
        var state = new LocalAggregate(true, true, 1);
        state.Apply("a", [1], -5);
        state.Apply("b", [1], -5);
        state.Apply("c", [1], 4);
        state.Apply("d", [1], 9);
        state.Apply("e", [1], 9);
        state.Apply("a", null, null);
        state.Apply("e", [1], null);
        Assert.AreEqual(new AnalyticsTotals(4, 3, 8m, 8m / 3m, -5m, 9m), Read(state).Total);
        state.Apply("b", [1], 4);
        state.Apply("d", [1], 4);
        Assert.AreEqual(new AnalyticsTotals(4, 3, 12m, 4m, 4m, 4m), Read(state).Groups.Single().Totals);
        foreach (var id in new[] { "b", "c", "d", "e" }) state.Apply(id, null, null);
        Assert.IsEmpty(Read(state).Groups);
        Assert.AreEqual(new AnalyticsTotals(0, 0, null, null, null, null), Read(state).Total);
    }

    [TestMethod]
    public void CountWithoutDimensionsRequiresNoGroupOrMeasure()
    {
        var state = new LocalAggregate(true, false, 1);
        state.Apply("a", [], 60);
        state.Apply("a", [], 70);
        state.Apply("b", [], null);
        state.Apply("c", null, null);
        var report = Read(state);
        Assert.IsEmpty(report.Groups);
        Assert.AreEqual(new AnalyticsTotals(2, 0, null, null, null, null), report.Total);
        Assert.AreEqual(3L, report.Version);
        Assert.AreEqual(DateTimeOffset.UnixEpoch, report.VerifiedAt);
        Assert.AreEqual(5, report.RowsExamined);
        Assert.IsFalse(report.Rebuilt);
        state.Apply("a", null, null);
        Assert.AreEqual(1L, Read(state).Total.Count);
    }

    [TestMethod]
    public void CancellationGroupLimitsAndOverflowCannotPublishPartialReports()
    {
        var state = new LocalAggregate(true, true, 1);
        state.Apply("a", [1], 42m);
        Assert.ThrowsExactly<OperationCanceledException>(() => Read(state, new CancellationToken(true)));
        Assert.ThrowsExactly<AnalyticsLimitException>(() => state.Apply("b", [2], 1m));
        var large = new LocalAggregate(false, true, 1);
        large.Apply("a", [], decimal.MaxValue);
        Assert.ThrowsExactly<OverflowException>(() => large.Apply("b", [], 1m));
    }

    [TestMethod]
    public void RoundingAwayAnAmountCannotCreatePhantomTotalsOnDeletion()
    {
        var state = new LocalAggregate(true, true, 1);
        state.Apply("large", [], decimal.MaxValue - 1);
        Assert.ThrowsExactly<OverflowException>(() => state.Apply("small", [], 0.01m));

        var reverse = new LocalAggregate(true, true, 1);
        reverse.Apply("small", [], 0.01m);
        Assert.ThrowsExactly<OverflowException>(() => reverse.Apply("large", [], decimal.MaxValue - 1));

        var exact = new LocalAggregate(true, true, 1);
        exact.Apply("large", [], decimal.MaxValue - 1);
        exact.Apply("one", [], 1.00m);
        exact.Apply("large", null, null);
        Assert.AreEqual(1m, Read(exact).Total.Sum);
    }

    [TestMethod]
    public void IncrementalTotalsAgreeWithAnIndependentRecalculationAfterEachChange()
    {
        var random = new Random(2027);
        var state = new LocalAggregate(true, true, 8);
        var records = new Dictionary<string, (int Group, decimal? Amount)>();
        for (int i = 0; i < 500; i++)
        {
            var key = random.Next(32).ToString();
            if (random.Next(4) == 0)
            {
                records.Remove(key);
                state.Apply(key, null, null);
            }
            else
            {
                int group = random.Next(8);
                decimal? value = random.Next(5) == 0 ? null : random.Next(-10, 11) / 4m;
                records[key] = (group, value);
                state.Apply(key, [group], value);
            }
            var report = Read(state);
            Assert.AreEqual(Expected(records.Values.Select(r => r.Amount)), report.Total);
            var groups = records.Values.GroupBy(r => r.Group).ToDictionary(g => g.Key, g => Expected(g.Select(r => r.Amount)));
            Assert.HasCount(groups.Count, report.Groups);
            foreach (var row in report.Groups)
                Assert.AreEqual(groups[(int)row.Dimensions.Single()!], row.Totals);
        }

        static AnalyticsTotals Expected(IEnumerable<decimal?> input)
        {
            var rows = input.ToArray();
            var values = rows.OfType<decimal>().ToArray();
            return new(rows.Length, values.Length, values.Length == 0 ? null : values.Sum(),
                rows.Average(), rows.Min(), rows.Max());
        }
    }
}
