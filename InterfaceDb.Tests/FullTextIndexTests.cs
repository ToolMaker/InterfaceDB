// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using System.Linq.Expressions;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class FullTextIndexTests
{
    [TestMethod]
    public void OnlyDistinctWordsArePostedAndPrefixesAreExplicit()
    {
        using var index = new FullTextIndex(ManagedPropertyIndexFactory.Instance);
        var corpus = new Dictionary<string, string>
        {
            ["a"] = "rabbit 🐇 rabbit, in the FOREST",
            ["b"] = "Rabbit",
            ["c"] = "forest and école",
            ["d"] = "rabbitry forest"
        };
        foreach (var item in corpus) index.Add(item.Key, WordAnalyzer.Words(item.Value, default));
        void Check(string text, WordMatch match, params string[] keys) =>
            CollectionAssert.AreEquivalent(keys, index.Match(WordAnalyzer.Parse(text, default), match, 20, default).ToArray());
        Check("rabbit forest", WordMatch.All, "a");
        Check("rab* forest", WordMatch.All, "a", "d");
        Check("rabbit forest", WordMatch.Any, "a", "b", "c", "d");
        Check("ÉCOLE", WordMatch.All, "c");
        Check("abbi", WordMatch.Any);
        index.Remove("a", WordAnalyzer.Words(corpus["a"], default));
        index.Remove("b", WordAnalyzer.Words(corpus["b"], default));
        index.Add("b", WordAnalyzer.Words("forest rabbit", default));
        Check("rabbit forest", WordMatch.All, "b");
        Check("rab* forest", WordMatch.All, "b", "d");
        Assert.ThrowsExactly<ArgumentException>(() => WordAnalyzer.Parse("r*b", default));
        Assert.ThrowsExactly<ArgumentException>(() => WordAnalyzer.Parse("*", default));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            index.Match(WordAnalyzer.Parse("forest", default), WordMatch.All, 1, default));
        index.Clear();
        Check("rabbit forest", WordMatch.Any);
    }

    [TestMethod]
    public void SinglePrefixReturnsIndependentScopedResultsAndEnforcesTheUnionLimit()
    {
        using var index = new FullTextIndex(ManagedPropertyIndexFactory.Instance);
        index.Add("a", WordAnalyzer.Words("rabbit rabbits", default));
        index.Add("b", WordAnalyzer.Words("rabbit", default));
        index.Add("hidden", WordAnalyzer.Words("rabbits", default));
        var terms = WordAnalyzer.Parse("rab*", default);
        var visible = new HashSet<string>(["a", "b"], StringComparer.Ordinal);
        foreach (var match in new[] { WordMatch.Any, WordMatch.All })
        {
            var hits = index.Match(terms, match, 2, default, visible);
            Assert.IsTrue(hits.SetEquals(visible));
            hits.Clear();
            Assert.IsTrue(index.Match(terms, match, 2, default, visible).SetEquals(visible));
            Assert.ThrowsExactly<InvalidOperationException>(() => index.Match(terms, match, 2, default));
        }
        Assert.HasCount(2, index.Match(WordAnalyzer.Parse("rabbit", default), WordMatch.All, 2, default));
    }

    [TestMethod]
    public void DocumentAndQueryReadersAgreeOnUnicodeBoundariesPrefixesAndLimits()
    {
        const string text = "𐐀 École, e\u0301cole 森林🐇123 चि 𐐀";
        string[] expected = ["𐐀", "ÉCOLE", "森林", "123", "चि"];
        CollectionAssert.AreEquivalent(expected, WordAnalyzer.Words(text, default));
        CollectionAssert.AreEquivalent(expected, WordAnalyzer.Parse(text, default).Select(t => t.Word).ToArray());
        CollectionAssert.AreEquivalent(
            new[] { new WordTerm("𐐀", true), new WordTerm("𐐀", false) },
            WordAnalyzer.Parse("𐐀* 𐐀 𐐀*", default));
        Assert.ThrowsExactly<ArgumentException>(() => WordAnalyzer.Parse("ab*𐐀", default));
        var words = string.Join(" ", Enumerable.Range(0, 64));
        Assert.AreEqual(64, WordAnalyzer.Parse(words + " 0", default).Length);
        Assert.ThrowsExactly<ArgumentException>(() => WordAnalyzer.Parse(words + " 64", default));
        Assert.ThrowsExactly<OperationCanceledException>(() => WordAnalyzer.Words(text, new CancellationToken(true)));
    }

    [TestMethod]
    public void OriginalAllAndDefaultsDoNotOptIntoDerivedIndexes()
    {
        Assert.AreEqual(31, (int)SearchIndexMode.All);
        var all = SearchIndexDiscovery.Discover(typeof(IAll));
        Assert.AreEqual(SearchIndexMode.All, all.Single(d => d.Path == "All").Mode);
        Assert.AreEqual(SearchIndexMode.Exact | SearchIndexMode.Prefix, all.Single(d => d.Path == "Normal").Mode);
        Expression<Func<IAll, bool>> equality = x => x.Words == "words";
        Assert.ThrowsExactly<ArgumentException>(() => SearchIndexMetadata.ValidateFilter<IAll, IAll>(equality));
        Assert.ThrowsExactly<InvalidOperationException>(() => SearchIndexDiscovery.Discover(typeof(IWrongType)));
    }

    public interface IAll
    {
        [SearchIndex(SearchIndexMode.All)] string All { get; }
        [SearchIndex] string Normal { get; }
        [SearchIndex(SearchIndexMode.FullText)] string Words { get; }
    }

    public interface IWrongType { [SearchIndex(SearchIndexMode.Vector)] int Number { get; } }
}
