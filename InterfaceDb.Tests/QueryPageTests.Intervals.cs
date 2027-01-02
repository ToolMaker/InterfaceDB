// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class QueryPageTests
{
    [TestMethod]
    public async Task RankAndSeekAgreeWithSortedReferenceAcrossUpdatesDeletesAndInserts()
    {
        await using var provider = Open(new Model());
        var db = await Seed(provider, 0);
        var random = new Random(398211);
        var expected = new Dictionary<int, (int Price, string? Group)>();
        string?[] groups = [null, "A", "B", "B", "Z", "a", "Ä"];
        Product Next(int id)
        {
            var item = Item(id, random.Next(-15, 16), groups[random.Next(groups.Length)]);
            expected.Add(id, (item.Price, item.Category));
            return item;
        }
        await db.SaveManyAsync(Enumerable.Range(1, 157).Select(Next).ToArray());
        const int size = 7;
        var price = QueryOrder<IProduct>.By(p => p.Price, descending: true).ThenBy(p => p.Id);
        var category = QueryOrder<IProduct>.By(p => p.Category, descending: true, nullsLast: true)
            .ThenBy(p => p.Id, descending: true);
        for (int step = 0; step < 15; step++)
        {
            int lower = random.Next(-15, 2), upper = random.Next(2, 16);
            var sorted = expected.Where(p => p.Value.Price >= lower && p.Value.Price < upper)
                .OrderByDescending(p => p.Value.Price).ThenBy(p => p.Key).Select(p => p.Key).ToArray();
            Expression<Func<IProduct, bool>> interval = p => lower <= p.Price && p.Price < upper;
            var all = new List<int>();
            string? next = null;
            do
            {
                var seek = await db.QueryPageAsync(interval, size, next, order: price, pagination: p =>
                {
                    p.Index(x => x.Price, SearchIndexMode.Range).Use<OrderedSeekStrategy>();
                    p.CombinedResults().Use<OrderedSeekStrategy>();
                });
                Assert.IsTrue(seek.Diagnostics.KeysExamined <= size + 1);
                all.AddRange(Ids(seek.Items));
                next = seek.NextToken;
            } while (next is not null);
            CollectionAssert.AreEqual(sorted, all.ToArray());
            int index = random.Next(0, sorted.Length / size + 2);
            var result = await db.QueryPageAsync(interval, size, pageNumber: index + 1, order: price,
                pagination: p => p.CombinedResults().Use<PositionalStrategy>());
            Assert.AreEqual((long)result.Items.Count, result.Diagnostics.KeysExamined);
            CollectionAssert.AreEqual(sorted.Skip(index * size).Take(size).ToArray(), Ids(result.Items));

            var nullable = expected.OrderBy(p => p.Value.Group is null)
                .ThenByDescending(p => p.Value.Group, StringComparer.Ordinal).ThenByDescending(p => p.Key)
                .Select(p => p.Key).ToArray();
            index = step == 0 ? nullable.Length / size : random.Next(0, nullable.Length / size + 1);
            var number = await db.QueryPageAsync(pageSize: size, order: category, pageNumber: index + 1);
            CollectionAssert.AreEqual(nullable.Skip(index * size).Take(size).ToArray(), Ids(number.Items));
            if (step > 0) Assert.AreEqual(0L, number.Diagnostics.OrderedIndexBuildRows);
            foreach (var id in expected.Keys.OrderBy(_ => random.Next()).Take(4).ToArray())
            {
                var edit = await db.QuerySingleAsync(x => x.Id == id);
                edit.Price = random.Next(-15, 16);
                edit.Category = groups[random.Next(groups.Length)];
                await db.SaveAsync(edit);
                expected[id] = (edit.Price, edit.Category);
            }
            int removed = expected.Keys.ElementAt(random.Next(expected.Count));
            Assert.IsTrue(await db.DeleteAsync(await db.QuerySingleAsync(x => x.Id == removed)));
            expected.Remove(removed);
            await db.SaveAsync(Next(158 + step));
        }
    }

    [TestMethod]
    public async Task PrefixBoundsSeekThroughDescendingTiesAndStopAtBothEdges()
    {
        await using var provider = Open(new Model());
        var db = await Seed(provider, 0);
        string[] categories = ["", "A", "Ab", "Ab", "Abc", "Abc", "Abz", "Ac", "ab", "Z"];
        await db.SaveManyAsync(categories.Select((name, i) => Item(i + 1, category: name)));
        var order = QueryOrder<IProduct>.By(x => x.Category, descending: true).ThenBy(x => x.Id);
        ValueTask<IPage<IProduct>> Read(string? token = null, int? number = null) => db.QueryPageAsync(
            p => p.Category!.StartsWith("Ab", StringComparison.Ordinal), 2, token, order: order, pageNumber: number);
        var first = await Read();
        var middle = await Read(first.NextToken);
        var last = await Read(middle.NextToken);
        CollectionAssert.AreEqual(new[] { 7, 5, 6, 3, 4 }, Ids(first.Items.Concat(middle.Items).Concat(last.Items)));
        Assert.IsFalse(last.HasMore);
        var back = await Read(last.PreviousToken);
        CollectionAssert.AreEqual(Ids(middle.Items), Ids(back.Items));
        Assert.IsNull((await Read(back.PreviousToken)).PreviousToken);
        var jump = await Read(number: 2);
        Assert.AreEqual(PageTraversal.Positional, jump.Diagnostics.Traversal);
        CollectionAssert.AreEqual(Ids(middle.Items), Ids(jump.Items));
        var empty = await db.QueryPageAsync(p => p.Id < 3 && p.Id > 7, order: ByNumber, pageNumber: 1);
        Assert.IsEmpty(empty.Items);
        Assert.IsNull(empty.NextToken);
    }

    [TestMethod]
    public async Task RequiredCombinedStrategyBypassesOtherPlansAndPreferredCapYieldsToFullNumberedPage()
    {
        var small = new SmallCombined();
        await using var provider = Open(new Model(), s => s.AddSingleton<IPageStrategy>(small));
        var db = await Seed(provider, 10);
        var forced = await db.QueryPageAsync(pageSize: 5, order: ByNumber,
            pagination: p => p.CombinedResults().Use<OrderedSeekStrategy>());
        Assert.HasCount(5, forced.Items);
        Assert.AreEqual(0, small.Calls);
        var page = await db.QueryPageAsync(pageSize: 5, pageNumber: 2, order: ByNumber,
            pagination: p => p.CombinedResults().Prefer<SmallCombined>());
        Assert.IsTrue(page.Diagnostics.CombinedFallback);
        Assert.AreEqual(1, small.Calls);
        var head = await db.QueryPageAsync(pageSize: 5, order: ByNumber, continuation: page.PreviousToken,
            pagination: p => p.CombinedResults().Prefer<SmallCombined>());
        Assert.IsTrue(head.Diagnostics.CombinedFallback);
        Assert.AreEqual(1, small.Calls);
        CollectionAssert.AreEqual(Enumerable.Range(1, 5).ToArray(), Ids(head.Items));
        CollectionAssert.AreEqual(Enumerable.Range(6, 5).ToArray(), Ids(page.Items));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () => await db.QueryPageAsync(
            pageSize: 5, pageNumber: 2, order: ByNumber, pagination: p => p.CombinedResults().Use<SmallCombined>()));
    }
}
