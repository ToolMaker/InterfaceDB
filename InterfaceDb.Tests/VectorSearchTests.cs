// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class VectorSearchTests
{
    [TestMethod]
    [DataRow(VectorMetric.CosineSimilarity, 1)]
    [DataRow(VectorMetric.EuclideanDistance, 3)]
    [DataRow(VectorMetric.CosineSimilarity, 131)]
    [DataRow(VectorMetric.EuclideanDistance, 384)]
    public void NearestMatchesScalarReferenceAndPagination(VectorMetric metric, int dimensions)
    {
        var random = new Random(1701);
        var provider = new Model(dimensions, metric);
        using var index = Store(provider);
        for (int i = 0; i < 128; i++)
        {
            var coordinates = Enumerable.Range(0, dimensions)
                .Select(_ => (float)(random.NextDouble() * 2 - 1)).ToArray();
            string key = i.ToString("D3");
            provider.Data.Add(key, coordinates);
            if (i != 0) index.Upsert(key, new Row(key, i % 3 == 0 ? null : Access.Enabled, i));
        }
        // Compute from raw coordinates with scalar double math independent of the index implementation.
        double Score(float[] a, float[] b)
        {
            double x = 0, y = 0, product = 0, squaredDistance = 0;
            for (int i = 0; i < a.Length; i++)
            {
                double l = a[i], r = b[i];
                product += l * r; x += l * l; y += r * r;
                squaredDistance += (l - r) * (l - r);
            }
            return metric == VectorMetric.CosineSimilarity ? product / Math.Sqrt(x * y) : Math.Sqrt(squaredDistance);
        }

        var expected = provider.Data.Where(p => int.Parse(p.Key) % 3 != 0)
            .Select(p => (Key: p.Key, Score: Score(p.Value, provider.Data["000"])))
            .OrderBy(p => metric == VectorMetric.CosineSimilarity ? -p.Score : p.Score)
            .ThenBy(p => p.Key, StringComparer.Ordinal).Take(11).ToArray();
        var request = new MultiIndexQuery<IRow>().Where(x => x.Access == Access.Enabled)
            .Vector(x => x.Text, "000", 11);
        var actual = index.Select(request, null, default);
        Assert.HasCount(11, actual);
        for (int i = 0; i < 11; i++)
        {
            Assert.AreEqual(expected[i].Key, actual[i].Key);
            Assert.AreEqual(expected[i].Score, actual[i].Matches.Single().NativeScore!.Value, 1e-6);
            Assert.AreEqual(i + 1, actual[i].Matches.Single().NativeRank);
            Assert.IsNull(actual[i].Rank);
        }
        var page = index.Select(request with { Offset = 7, Limit = 4 }, null, default);
        CollectionAssert.AreEqual(expected.Skip(7).Select(p => p.Key).ToArray(), page.Select(h => h.Key).ToArray());
        Assert.AreEqual(8, page[0].Matches.Single().NativeRank);
    }

    [TestMethod]
    public void TiesRespectPhysicalKeysAndOnlyVisibleCandidatesReachRanking()
    {
        var provider = new Model(2, VectorMetric.CosineSimilarity);
        provider.Data["forest"] = [1, 0];
        using var index = Store(provider);
        foreach (var key in new[] { "a:2", "a:1", "a:0", "hidden" })
            index.Upsert(key, new Row("forest", Access.Enabled, 1));
        var request = new MultiIndexQuery<IRow> { Limit = 2, MaximumCandidates = 2 }
            .Vector(x => x.Text, "forest", 2).Exact(x => x.Text, "forest")
            .FullText(x => x.Text, "forest").FullText(x => x.Text, "for*");
        var allowed = new HashSet<string>(["a:2", "a:1"], StringComparer.Ordinal);
        var hits = index.Select(request, null, default, allowed);
        CollectionAssert.AreEqual(new[] { "a:1", "a:2" }, hits.Select(x => x.Key).ToArray());
        Assert.IsTrue(hits.All(h => h.Matches.Count == 4));
        Assert.ThrowsExactly<InvalidDataException>(() => index.Select(request, new BadRanker([double.NaN, 0]), default, allowed));
        Assert.ThrowsExactly<InvalidDataException>(() => index.Select(request, new BadRanker([2]), default, allowed));
        Assert.ThrowsExactly<InvalidOperationException>(() => index.Select(request, null, default));
        var badView = new MultiIndexQuery<IRow>().Vector(x => x.Text, "forest", 1);
        Assert.ThrowsExactly<InvalidOperationException>(() => index.Select(badView, null, default, allowed, () => false));
    }

    [TestMethod]
    public void ExactMatchesKeepOnlyVisibleKeysAndReuseTheSameSelectionForRanking()
    {
        var provider = new Model(2, VectorMetric.CosineSimilarity);
        provider.Data["forest"] = [1, 0];
        using var index = Store(provider);
        foreach (var key in new[] { "b", "hidden", "a" })
            index.Upsert(key, new Row("forest", Access.Enabled, 1));
        var request = new MultiIndexQuery<IRow> { Limit = 2, MaximumCandidates = 2 }.Exact(x => x.Text, "forest");
        var visible = new HashSet<string>(["b", "a"], StringComparer.Ordinal);
        Assert.ThrowsExactly<InvalidOperationException>(() => index.Select(request, null, default));
        var direct = index.Select(request, null, default, visible);
        CollectionAssert.AreEqual(new[] { "a", "b" }, direct.Select(x => x.Key).ToArray());
        var ranked = index.Select(request, new BadRanker([1, 2]), default, visible);
        CollectionAssert.AreEqual(new[] { "b", "a" }, ranked.Select(x => x.Key).ToArray());
        Assert.AreEqual(1, ranked[0].Rank);
        Assert.IsTrue(ranked.All(hit => hit.Matches.Single().Mode == SearchIndexMode.Exact));
        var union = request.Exact(x => x.Text, "missing").Exact(x => x.Id, 1);
        var snapshot = index.Select(union, null, default, visible, () => { index.Remove("a"); return true; });
        CollectionAssert.AreEqual(new[] { "a", "b" }, snapshot.Select(x => x.Key).ToArray());
        foreach (var hit in snapshot)
            CollectionAssert.AreEqual(new[] { 0, 2 }, hit.Matches.Select(x => x.Clause).ToArray());
        Assert.AreEqual("b", index.Select(request, null, default, visible).Single().Key);
    }

    [TestMethod]
    public void ApplicationCallbacksRunOutsideTheIndexLock()
    {
        var provider = new Model(2, VectorMetric.CosineSimilarity);
        provider.Data["fruit"] = [1, 0];
        using var index = Store(provider);
        index.Upsert("a", new Row("fruit", Access.Enabled, 3));
        var bound = new Bound(index);
        var request = new MultiIndexQuery<IRow>().Where(x => x.Id == bound.Id).Vector(x => x.Text, "fruit", 1);
        provider.BeforeEncode = () => Assert.AreEqual(1, index.IndexedObjectCount);
        Assert.AreEqual("a", index.Select(request, null, default).Single().Key);
        Assert.AreEqual(1, bound.Reads);
        int limit = 4;
        request = new MultiIndexQuery<IRow>().Where(x => x.Id < limit).Vector(x => x.Text, "fruit", 1);
        Assert.HasCount(1, index.Select(request, null, default));
        limit = 2;
        Assert.IsEmpty(index.Select(request, null, default));
    }

    [TestMethod]
    public void ProviderReceivesReadOnlyClausesAndTheRequiredFilterTogether()
    {
        var request = new MultiIndexQuery<IRow>()
            .Where(r => r.Id > 1)
            .Exact(r => r.Id, 7)
            .FullText(r => r.Text, "private words", WordMatch.Any)
            .Vector(r => r.Text, "private meaning", 3);
        var clauses = request.GetClauses(out var requiredFilter);
        Assert.IsNotNull(requiredFilter);
        var eligible = requiredFilter.Compile();
        Assert.IsFalse(eligible(new Row("private words", null, 1)));
        Assert.IsTrue(eligible(new Row("private words", null, 7)));
        Assert.AreEqual(3, clauses.Count);
        Assert.AreEqual(7, clauses[0].Value);
        Assert.AreEqual(WordMatch.Any, clauses[1].Match);
        Assert.AreEqual("private words", clauses[1].Value);
        Assert.AreEqual(3, clauses[2].Nearest);
        Assert.AreEqual(2, clauses[2].Ordinal);
        Assert.AreEqual(nameof(IRow.Text), clauses[2].Property);
        Assert.AreEqual(SearchIndexMode.Vector, clauses[2].Mode);
        Assert.IsFalse(request.ToString().Contains("private", StringComparison.Ordinal));
        Assert.IsFalse(clauses.Any(c => c.ToString().Contains("private", StringComparison.Ordinal)));
        Assert.ThrowsExactly<NotSupportedException>(() => ((IList<IndexClause>)clauses)[0] = clauses[2]);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => (request with { Limit = 0 }).GetClauses(out _));
        Assert.ThrowsExactly<ArgumentException>(() => new MultiIndexQuery<IRow>().GetClauses(out _));
    }

    [TestMethod]
    public void WrongModeUnconfiguredProvidersAndInvalidVectorsAreRejected()
    {
        using var plain = new SearchIndexStore<IRow>();
        var q = new MultiIndexQuery<IRow>();
        plain.Upsert("a", new Row("forest", null, 4));
        Assert.AreEqual("a", plain.Select(q.FullText(x => x.Text, "forest"), null, default).Single().Key);
        Assert.ThrowsExactly<NotSupportedException>(() => plain.Select(q.Vector(x => x.Text, "leaf"), null, default));
#pragma warning disable IDB009 // Runtime validation must work independently of the analyzer.
        Assert.ThrowsExactly<ArgumentException>(() => q.Vector(x => x.Other, "leaf"));
        Assert.ThrowsExactly<ArgumentException>(() => q.FullText(x => x.Text.ToUpperInvariant(), "leaf"));
#pragma warning restore IDB009
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => q.Vector(x => x.Text, "leaf", 0));

        var provider = new Model(2, VectorMetric.CosineSimilarity);
        Assert.ThrowsExactly<InvalidOperationException>(() => new VectorSpace(provider, protectedText: true));
        var space = new VectorSpace(provider, protectedText: false);
        foreach (float[] bad in new float[][] { [0, 0], [1], [float.PositiveInfinity, 0], [float.NaN, 3] })
        {
            provider.Data["leaf"] = bad;
            Assert.ThrowsExactly<InvalidDataException>(() => space.Encode("leaf", default));
        }
        Assert.ThrowsExactly<InvalidDataException>(() => space.Validate([1, 1]));
        provider.Data["leaf"] = [3, 4];
        var copy = space.Encode("leaf", default);
        provider.Data["leaf"][0] = 0;
        Assert.AreEqual(0.6f, copy[0], 1e-6f);
        using var source = new CancellationTokenSource();
        provider.BeforeEncode = source.Cancel;
        Assert.ThrowsExactly<OperationCanceledException>(() => space.Encode("leaf", source.Token));
    }

    private static SearchIndexStore<IRow> Store(Model provider) =>
        new(services: SearchIndexServices.Default with { Embeddings = provider });

    private sealed class Model(int dimensions, VectorMetric metric) : ITextEmbeddingProvider
    {
        public Dictionary<string, float[]> Data { get; } = new(StringComparer.Ordinal);
        public Action? BeforeEncode;
        public EmbeddingModel ModelInfo { get; } = new("fixture", "1", dimensions, metric);
        EmbeddingModel ITextEmbeddingProvider.Model => ModelInfo;
        public ReadOnlyMemory<float> Embed(string text, CancellationToken token)
        {
            BeforeEncode?.Invoke();
            return Data[text];
        }
    }

    private sealed class Bound(SearchIndexStore<IRow> index)
    {
        internal int Reads;
        public int Id { get { Reads++; Assert.AreEqual(1, index.IndexedObjectCount); return 3; } }
    }

    private sealed class BadRanker(double[] scores) : IMultiIndexRanker
    {
        public IReadOnlyList<double> Score(IReadOnlyList<IReadOnlyList<IndexMatch>> candidates, CancellationToken token)
            => scores;
    }

    public enum Access : byte { Enabled, Disabled }
    public interface IRow
    {
        [SearchIndex(SearchIndexMode.Exact | SearchIndexMode.FullText | SearchIndexMode.Vector)] string Text { get; }
        [SearchIndex] Access? Access { get; }
        [SearchIndex] int Id { get; }
        string Other { get; }
    }

    private sealed record Row(string Text, Access? Access, int Id) : IRow
    {
        public string Other => "";
    }
}
