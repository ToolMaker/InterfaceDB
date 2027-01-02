// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Serialization.Protobuf;

public sealed partial class StringFieldTests
{
    private const SearchIndexMode TextModes = SearchIndexMode.Exact | SearchIndexMode.FullText;

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task MultiIndexCollectionsApplyMasksAfterRankingAndPaging(bool protobuf, bool rank)
    {
        using var fixture = new Articles(ContractRepositoryType.SegmentCore, protobuf, VectorMetric.CosineSimilarity, rank);
        await using var services = fixture.Open();
        var db = services.GetRequiredKeyedService<IRepository<IArticle>>("articles");
        await db.InitializeAsync();
        await Seed(db);
        var response = db.SearchIndexesAsync(Hybrid);
        var page = await response.ToGroupsAsync();
        int calls = fixture.Provider.Count;
        var rows = page.Combined;
        var all = page.ToSingleCollection();
        var keys = page.ToDictionary();
        for (int i = 0; i < rows.Count; i++)
        {
            Assert.AreSame(rows[i].Entity, all[i]);
            Assert.AreSame(all[i], keys[all[i].Envelope!.EnvelopeCacheKey]);
        }
        // Exclusion removes one source of evidence. A still matched two other ways.
        var words = page.ToSingleCollection(exclude: SearchIndexMode.Vector);
        CollectionAssert.AreEqual(new[] { "A", "B" }, words.Select(x => x.Title).ToArray());
        Assert.AreSame(page.Exact.Single().Entity, words[0]);
        var byTitle = page.ToDictionary(x => x.Title, StringComparer.OrdinalIgnoreCase, include: TextModes);
        Assert.AreSame(words[0], byTitle["a"]);
        Assert.AreSame(words[1], byTitle["b"]);
        Assert.AreEqual(3, rows[0].Matches.Count);
        Assert.AreEqual(calls, fixture.Provider.Count);
        Assert.AreEqual(rank ? 1 : 0, fixture.Ranker.Count);

        var selected = await response.ToSingleCollectionAsync(include: TextModes);
        CollectionAssert.AreEqual(new[] { "A", "B" }, selected.Select(x => x.Title).ToArray());
        var physical = await response.ToDictionaryAsync(exclude: SearchIndexMode.Vector);
        CollectionAssert.AreEquivalent(words.Select(x => x.Envelope!.EnvelopeCacheKey).ToArray(), physical.Keys.ToArray());
        int keysRead = 0;
        var custom = await response.ToDictionaryAsync(x => { keysRead++; return x.Title; },
            StringComparer.OrdinalIgnoreCase, exclude: SearchIndexMode.FullText);
        Assert.AreEqual(2, keysRead);
        Assert.AreEqual("A", custom["a"].Title);
        Assert.AreEqual("C", custom["c"].Title);
        var second = await db.SearchIndexesAsync(Hybrid with { Offset = 1, Limit = 1 })
            .ToSingleCollectionAsync(include: SearchIndexMode.Exact);
        Assert.IsEmpty(second, "Filtering a page must never fetch a replacement row.");
        Assert.AreEqual(calls + 4, fixture.Provider.Count);
        Assert.AreEqual(rank ? 5 : 0, fixture.Ranker.Count);
        Assert.AreEqual(0, fixture.Codec.Expansions, "A result adapter opened a protected body.");
    }

    [TestMethod]
    public async Task MultiIndexCollectionsConsumeOnceDisposeAndPreserveDistinctRows()
    {
        var sameTitle = new Article { Title = "same private title" };
        var other = new Article { Title = "same private title" };
        int starts = 0, releases = 0, seen = 0;
        async IAsyncEnumerable<IMultiIndexResult<IArticle>> Read()
        {
            starts++;
            try
            {
                await Task.Yield();
                seen++;
                yield return new Hit(sameTitle, [new(0, "Text", SearchIndexMode.Exact), new(1, "Text", SearchIndexMode.FullText)]);
                seen++;
                yield return new Hit(other, [new(1, "Text", SearchIndexMode.FullText)]);
            }
            finally { releases++; }
        }
        var response = Hybrid.AsStream("provider", Read());
        List<IArticle> all = await response.ToSingleCollectionAsync();
        Assert.AreEqual(1, starts);
        Assert.AreEqual(2, seen);
        Assert.AreEqual(1, releases);
        Assert.AreSame(sameTitle, all[0]);
        Assert.AreSame(other, all[1]);
        Dictionary<string, IArticle> exact = await response.ToDictionaryAsync(x => x.Title, include: TextModes,
            exclude: SearchIndexMode.FullText);
        Assert.AreSame(sameTitle, exact.Single().Value);
        Assert.AreEqual(2, starts);
        var collision = await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await response.ToDictionaryAsync(x => x.Title));
        Assert.IsFalse(collision.Message.Contains(sameTitle.Title, StringComparison.Ordinal));
        Assert.AreEqual(3, releases);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await response.ToDictionaryAsync());
        Assert.AreEqual(4, releases);
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () =>
            await response.ToSingleCollectionAsync(exclude: SearchIndexMode.Prefix));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () =>
            await response.ToDictionaryAsync(include: (SearchIndexMode)1024));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await response.ToSingleCollectionAsync(stop.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await response.ToDictionaryAsync(stop.Token));
        Assert.AreEqual(4, starts, "Invalid masks and pre-cancellation must fail before enumeration.");

        using var mid = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await response.ToDictionaryAsync(x => { mid.Cancel(); return x.Title; }, mid.Token));
        Assert.AreEqual(5, releases);
        Assert.IsEmpty(await response.ToSingleCollectionAsync(include: TextModes, exclude: TextModes));
        Assert.AreEqual(starts, releases);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MultiIndexCollectionsSortOnlyOneVectorClauseAndPreserveCombinedOrder(bool secondVector)
    {
        IArticle one = new Article { Title = "first" };
        IArticle two = new Article { Title = "second" };
        var query = secondVector ? Hybrid.Vector(x => x.Text, "second query", 2) : Hybrid;
        async IAsyncEnumerable<IMultiIndexResult<IArticle>> Read()
        {
            await Task.CompletedTask;
            yield return new Hit(one, [new(0, "Text", SearchIndexMode.Exact), new(2, "Text", SearchIndexMode.Vector, .4, 2)]);
            yield return new Hit(two, [new(secondVector ? 3 : 2, "Text", SearchIndexMode.Vector, .8, 1)]);
        }
        var page = await query.AsStream("provider", Read()).ToGroupsAsync();
        Assert.AreSame(one, page.Combined[0].Entity);
        Assert.AreSame(secondVector ? one : two, page.Vector[0].Entity);
        Assert.AreSame(one, page.ToSingleCollection(include: SearchIndexMode.Vector)[0]);
        Assert.AreSame(two, page.ToDictionary(x => x.Title, include: SearchIndexMode.Vector)["second"]);
        Assert.AreSame(one, page.ToSingleCollection(exclude: SearchIndexMode.Vector).Single());
    }

    [TestMethod]
    public async Task MultiIndexCollectionsReuseMembershipAndAcceptProviderGroups()
    {
        IArticle[] articles = Enumerable.Range(0, 7)
            .Select(i => (IArticle)new Article { Title = i.ToString(System.Globalization.CultureInfo.InvariantCulture) })
            .ToArray();
        SearchIndexMode[] modes = [SearchIndexMode.Exact, SearchIndexMode.FullText, SearchIndexMode.Vector];
        // Every nonempty combination, including records that match exactly one branch.
        var source = new List<CountedHit>();
        for (int i = 1; i <= 7; i++)
        {
            var matches = new List<IndexMatch>();
            for (int branch = 0; branch < modes.Length; branch++)
                if ((i & (1 << branch)) != 0) matches.Add(new(branch, "Text", modes[branch]));
            source.Add(new CountedHit(articles[i - 1], matches));
        }
        async IAsyncEnumerable<IMultiIndexResult<IArticle>> Read()
        {
            await Task.CompletedTask;
            foreach (var hit in source) yield return hit;
        }

        var page = await Hybrid.AsStream("provider", Read()).ToGroupsAsync();
        const SearchIndexMode all = TextModes | SearchIndexMode.Vector;
        for (int mask = 0; mask <= 7; mask++)
        {
            var keep = modes.Where((_, bit) => (mask & (1 << bit)) != 0)
                .Aggregate(SearchIndexMode.Default, static (a, b) => a | b);
            var expected = articles.Where((_, i) => ((i + 1) & mask) != 0).ToArray();
            var selected = page.ToSingleCollection(include: keep);
            var keyed = page.ToDictionary(x => x.Title, exclude: all & ~keep);
            Assert.AreEqual(expected.Length, selected.Count);
            Assert.AreEqual(expected.Length, keyed.Count);
            for (int i = 0; i < selected.Count; i++)
            {
                Assert.AreSame(expected[i], selected[i]);
                Assert.AreSame(expected[i], keyed[expected[i].Title]);
            }
        }
        Assert.IsTrue(source.All(r => r.Reads == 1), "Changing the selection must reuse the work done while grouping.");

        // Provider-supplied groups can have ordinary lists. Preserve their own combined order.
        var external = page with { Combined = page.Combined.Reverse().ToArray() };
        var text = external.ToSingleCollection(exclude: SearchIndexMode.Vector);
        var byTitle = external.ToDictionary(x => x.Title, include: TextModes);
        CollectionAssert.AreEqual(new[] { "6", "5", "4", "2", "1", "0" }, text.Select(x => x.Title).ToArray());
        Assert.AreEqual(6, byTitle.Count);
        Assert.AreSame(articles[5], byTitle["5"]);
    }

    private sealed class CountedHit(IArticle article, IReadOnlyList<IndexMatch> matches) : IMultiIndexResult<IArticle>
    {
        internal int Reads { get; private set; }
        public IArticle Entity => article;
        public IReadOnlyList<IndexMatch> Matches
        {
            get
            {
                Reads++;
                return matches;
            }
        }
        public int? Rank => null;
        public double? Score => null;
    }

    private sealed record Hit(IArticle Entity, IReadOnlyList<IndexMatch> Matches) : IMultiIndexResult<IArticle>
    {
        public int? Rank => null;
        public double? Score => null;
    }
}
