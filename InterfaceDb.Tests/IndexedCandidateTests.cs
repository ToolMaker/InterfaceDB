using Idb.Core.Abstractions.Indexes;
using Idb.Core.Indexes;
using System.Linq.Expressions;
using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Indexes;

namespace InterfaceDb.Tests;

[TestClass]
public sealed class IndexedCandidateTests
{
    [SearchIndex]
    private sealed record Row(
        [property: SearchIndex(SearchIndexMode.Exact)] string Role,
        [property: SearchIndex(SearchIndexMode.Range)] int? Age,
        [property: SearchIndex(SearchIndexMode.Prefix | SearchIndexMode.Suffix)] string? Text = null);

    [TestMethod]
    public void ScalarRows_PreserveOrderAndStayStableAcrossReplacementAndRemoval()
    {
        using var index = new SearchIndexStore<Row>();
        index.Upsert("a", new("alpha", 1));
        index.Upsert("b", new("beta", 2));
        var slot = Array.IndexOf(index.GetValues("a")!, "alpha");
        Assert.IsTrue(slot >= 0);
        var rows = new SearchIndexStore<Row>.ScalarRow[3];
        index.ReadScalarRows(["b", "a", "b"], rows);
        index.Upsert("a", new("updated", 3));
        index.Remove("b");
        Assert.AreEqual("beta", rows[0].Get(slot));
        Assert.AreEqual("alpha", rows[1].Get(slot));
        Assert.AreEqual("beta", rows[2].Get(slot));
        index.ReadScalarRows(["a"], rows);
        Assert.AreEqual("updated", rows[0].Get(slot));
        Assert.ThrowsExactly<InvalidDataException>(() => index.ReadScalarRows(["missing"], rows));
        Assert.ThrowsExactly<ArgumentException>(() => index.ReadScalarRows(["a", "a"], rows.AsSpan(0, 1)));
        index.Upsert("b", new("replacement", 5)); // failures must leave the index unlocked
    }

    [TestMethod]
    public void IntersectionKeepsSmallerSetOrderAndNeverMutatesTheIndex()
    {
        using var index = new SearchIndexStore<Row>();
        var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
        for (var n = 0; n < 2_048; n++)
        {
            var key = $"row-{n}";
            rows[key] = new Row(n % 2 == 0 ? "a" : "b", n % 64);
            index.Upsert(key, rows[key]);
        }

        Expression<Func<Row, bool>> broad = row => row.Role == "a" && row.Age >= 12;
        Expression<Func<Row, bool>> bounded = row => row.Age >= 7 && row.Age < 60 && row.Role == "a";
        Expression<Func<Row, bool>> narrow = row => row.Age > 55 && row.Role == "a";
        foreach (var query in new[] { broad, bounded, narrow })
            StringAssert.Contains(index.Explain(query), "Intersection");

        CheckAll();
        rows["row-2"] = new Row("a", null);
        rows["row-42"] = new Row("b", 21);
        rows["row-1"] = new Row("a", 63);
        foreach (var key in new[] { "row-2", "row-42", "row-1" }) index.Upsert(key, rows[key]);
        index.Remove("row-48");
        rows.Remove("row-48");
        CheckAll();

        void CheckAll()
        {
            Check(broad, row => row.Role == "a");
            Check(bounded, row => row.Role == "a");
            Check(narrow, row => row.Age > 55);
            Check(row => row.Age >= 12 && row.Role == "a", row => row.Role == "a");
            var union = index.TryEvaluate(row => (row.Role == "a" && row.Age >= 12) || row.Role == "b")!;
            Assert.IsTrue(union.SetEquals(rows.Where(e => e.Value.Role == "b" || e.Value.Age >= 12)
                .Select(e => e.Key)));
            var roles = index.TryEvaluate(row => row.Role == "a")!;
            Assert.IsTrue(roles.SetEquals(rows.Where(e => e.Value.Role == "a").Select(e => e.Key)));
        }

        void Check(Expression<Func<Row, bool>> query, Expression<Func<Row, bool>> first)
        {
            var predicate = query.Compile();
            var expected = index.TryEvaluate(first)!.Where(key => predicate(rows[key])).ToArray();
            var actual = index.TryEvaluate(query)!;
            CollectionAssert.AreEqual(expected, actual.ToArray());
            Assert.IsTrue(actual.SetEquals(rows.Where(e => predicate(e.Value)).Select(e => e.Key)));
            actual.Clear();
        }
    }

    [TestMethod]
    public void RangeIntersectionPreservesFallbackAcrossAdaptiveTransitionsAndIncompleteCoverage()
    {
        using var index = new AdaptiveRangeSearchIndex<int>();
        for (var i = 0; i < 100; i++) index.Add(i, i.ToString());
        var query = new ObjectRangeQuery(true, 15, false, true, 90, true);
        var target = new HashSet<string>(["0", "15", "90", "16", "91", "40"], StringComparer.Ordinal);
        Assert.IsTrue(index.TryIntersect(target, 100, query));
        CollectionAssert.AreEqual(new[] { "90", "16", "40" }, target.ToArray());
        target.Add("no-age");
        Assert.IsTrue(index.TryIntersect(target, 101, query));
        CollectionAssert.AreEqual(new[] { "90", "16", "40" }, target.ToArray());

        var smaller = new ObjectRangeQuery(true, 40, true, true, 40, true);
        Assert.IsFalse(index.TryIntersect(target, 100, smaller));
        CollectionAssert.AreEqual(new[] { "90", "16", "40" }, target.ToArray());

        var threshold = AdaptiveRangeSearchIndex<int>.RadixMinimumDistinctValues;
        for (var i = 100; i < threshold; i++) index.Add(i, i.ToString());
        Assert.IsTrue(index.UsesRadixStrategy);
        Assert.IsFalse(index.TryIntersect(target, threshold, query));
        CollectionAssert.AreEqual(new[] { "90", "16", "40" }, target.ToArray());
        Assert.AreEqual(75, index.Search(query).Count);
        for (var i = 100; i < threshold; i++) index.Remove(i, i.ToString());
        Assert.IsFalse(index.UsesRadixStrategy);
        Assert.IsTrue(index.TryIntersect(target, 100, query));
        CollectionAssert.AreEqual(new[] { "90", "16", "40" }, target.ToArray());
    }

    private sealed class SingleTextWorker : IReadExecutionPolicy
    {
        public int Calls;
        public int SelectDegree(in ReadWorkload workload)
        {
            Assert.AreEqual(ReadWorkKind.IndexedTextFilter, workload.Kind);
            Assert.IsTrue(workload.MaximumDegree is >= 2 and <= 4);
            Calls++;
            return 1;
        }
    }

    [TestMethod]
    public void LargeCultureSensitiveScansMatchSequentialOrderAndKeepNullCandidates()
    {
        using var index = new SearchIndexStore<Row>();
        var policy = new SingleTextWorker();
        string?[] texts = ["éclair", "e\u0301clair", "café", "cafe\u0301", "tea", "Éclair", null, "é"];
        var rows = Enumerable.Range(0, 16_609)
            .ToDictionary(i => $"key-{i}", i => new Row("a", i % 8, texts[i % texts.Length]));
        foreach (var pair in rows) index.Upsert(pair.Key, pair.Value);

        Expression<Func<Row, bool>> prefix = row => row.Text!.StartsWith("é");
        Expression<Func<Row, bool>> suffix = row => row.Text!.EndsWith("é");
        Check(prefix);
        Check(suffix);
        rows["key-5"] = new Row("a", 5, "é");
        index.Upsert("key-5", rows["key-5"]);
        index.Remove("key-0");
        rows.Remove("key-0");
        Check(prefix);
        Check(suffix);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() => index.TryFilterIndexedText(prefix, stop.Token, 8));
        Check(suffix);
        Assert.AreEqual(Environment.ProcessorCount > 1 ? 5 : 0, policy.Calls);

        void Check(Expression<Func<Row, bool>> query)
        {
            var predicate = query.Compile();
            var expected = rows.Where(e => e.Value.Text is null || predicate(e.Value)).Select(e => e.Key).ToArray();
            CollectionAssert.AreEqual(expected, index.TryFilterIndexedText(query, default, 1)!.ToArray());
            CollectionAssert.AreEqual(expected, index.TryFilterIndexedText(query, default, 8)!.ToArray());
            CollectionAssert.AreEqual(expected, index.TryFilterIndexedText(query, default, 8, policy)!.ToArray());
        }
    }
}
