// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class QueryPageTests
{
    private static readonly QueryOrder<IProduct> ByNumber = QueryOrder<IProduct>.By(x => x.Id);

    [TestMethod]
    public async Task DirectJumpUsesOneWindowAndOneRankedOrderWithReverseNavigation()
    {
        using var windows = new MemoryPageWindowStore();
        await using var services = Open(new Model(), s => s.AddSingleton<IPageWindowStore>(windows));
        var db = await Seed(services, 1037);
        var first = await db.QueryPageAsync(pageSize: 20, pageNumber: 1, order: ByNumber);
        Assert.AreEqual(PageTraversal.Positional, first.Diagnostics.Traversal);
        Assert.AreEqual(1037L, first.Diagnostics.OrderedIndexBuildRows);
        Assert.IsNull(first.PreviousToken);
        var fifty = await db.QueryPageAsync(pageSize: 20, pageNumber: 50, order: ByNumber, continuation: first.NextToken);
        CollectionAssert.AreEqual(Enumerable.Range(981, 20).ToArray(), Ids(fifty.Items));
        Assert.AreEqual(20L, fifty.Diagnostics.KeysExamined);
        Assert.AreEqual(0L, fifty.Diagnostics.OrderedIndexBuildRows);
        Assert.AreEqual(1, windows.Statistics.Windows);
        var back = await db.QueryPageAsync(pageSize: 20, order: ByNumber, continuation: fifty.PreviousToken);
        CollectionAssert.AreEqual(Enumerable.Range(961, 20).ToArray(), Ids(back.Items));
        var again = await db.QueryPageAsync(pageSize: 20, order: ByNumber, continuation: back.NextToken);
        CollectionAssert.AreEqual(Ids(fifty.Items), Ids(again.Items));
        var more = await db.QueryPageAsync(pageSize: 37, order: ByNumber, continuation: fifty.NextToken);
        CollectionAssert.AreEqual(Enumerable.Range(1001, 37).ToArray(), Ids(more.Items));
        Assert.IsFalse(more.HasMore);
        var beyond = await db.QueryPageAsync(pageSize: 20, pageNumber: 55, order: ByNumber);
        Assert.IsEmpty(beyond.Items);
        Assert.IsNull(beyond.NextToken);
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () => await db.QueryPageAsync(pageNumber: 0));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () => await db.QueryPageAsync(pageNumber: int.MaxValue));
    }

    [TestMethod]
    public async Task LiveSeekWalksBackwardsAcrossTiesAndStillUsesPrivateBoundaries()
    {
        await using var services = Open(new Model());
        var db = await Seed(services, 0);
        await db.SaveManyAsync(Enumerable.Range(1, 13).Select(i => Item(i, i % 3)));
        var order = QueryOrder<IProduct>.By(p => p.Price).ThenBy(p => p.Id, descending: true);
        ValueTask<IPage<IProduct>> Read(string? token = null) =>
            db.QueryPageAsync(pageSize: 5, continuation: token, order: order);
        var first = await Read();
        var middle = await Read(first.NextToken);
        var last = await Read(middle.NextToken);
        Assert.IsFalse(last.HasMore);
        Assert.AreEqual(3, last.Items.Count);
        var previous = await Read(last.PreviousToken);
        CollectionAssert.AreEqual(Ids(middle.Items), Ids(previous.Items));
        CollectionAssert.AreEqual(Ids(last.Items), Ids((await Read(previous.NextToken)).Items));
        var start = await Read(previous.PreviousToken);
        CollectionAssert.AreEqual(Ids(first.Items), Ids(start.Items));
        Assert.IsNull(start.PreviousToken);
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await db.QueryPageAsync(pageSize: 5, pageNumber: 2, continuation: first.NextToken, order: order));
    }

    [TestMethod]
    public async Task SparseCheckpointsTrackMatchingKeysAndRejectWritesBetweenPages()
    {
        using var windows = new MemoryPageWindowStore();
        var policy = new SparseCheckpointStrategy(8);
        await using var services = Open(new Model(), services =>
        {
            services.AddSingleton<IPageWindowStore>(windows);
            services.AddKeyedSingleton<IPageStrategy>("products", policy);
            services.ConfigurePagination<IProduct>("products", p => p.CombinedResults().Use<SparseCheckpointStrategy>());
        });
        var db = await Seed(services, 101);
        ValueTask<IPage<IProduct>> Read(string? token = null, int? number = null) =>
            db.QueryPageAsync(x => x.Id > 20 && x.Id < 100, pageSize: 5, pageNumber: number,
                continuation: token, order: ByNumber);
        var first = await Read();
        Assert.AreEqual(PageTraversal.SparseCheckpoints, first.Diagnostics.Traversal);
        Assert.AreEqual(9, first.Diagnostics.CheckpointCount);
        Assert.AreEqual(101L, first.Diagnostics.KeysExamined);
        Assert.AreEqual(9, windows.Statistics.Hits);
        var jump = await Read(first.NextToken, 14);
        CollectionAssert.AreEqual(Enumerable.Range(86, 5).ToArray(), Ids(jump.Items));
        Assert.AreEqual(1L, jump.Diagnostics.SkippedMatches);
        Assert.AreEqual(6L, jump.Diagnostics.KeysExamined);
        var previous = await Read(jump.PreviousToken);
        CollectionAssert.AreEqual(Enumerable.Range(81, 5).ToArray(), Ids(previous.Items));
        var tail = await Read(jump.NextToken, 16);
        Assert.IsFalse(tail.HasMore);
        Assert.HasCount(4, tail.Items);
        Assert.AreEqual(1, windows.Statistics.Windows);
        await db.SaveAsync(Item(102));
        var ex = await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () => await Read(jump.NextToken));
        Assert.AreEqual(ContinuationFailure.Stale, ex.Failure);
    }

    [TestMethod]
    public async Task OffsetIsExplicitAndCannotConsumeAnUnboundedPrefix()
    {
        await using var services = Open(new Model());
        var db = await Seed(services, 101);
        ValueTask<IPage<IProduct>> Read(int? number = null, string? next = null, int maximum = 101) =>
            db.QueryPageAsync(x => x.Id > 10, pageSize: 10, pageNumber: number, continuation: next, order: ByNumber,
                maximumCandidates: maximum, pagination: p => p.CombinedResults().Use<OffsetStrategy>());
        var page = await Read(5);
        Assert.AreEqual(40L, page.Diagnostics.SkippedMatches);
        Assert.AreEqual(PageTraversal.Offset, page.Diagnostics.Traversal);
        CollectionAssert.AreEqual(Enumerable.Range(51, 10).ToArray(), Ids(page.Items));
        CollectionAssert.AreEqual(Enumerable.Range(41, 10).ToArray(), Ids((await Read(next: page.PreviousToken)).Items));
        CollectionAssert.AreEqual(Enumerable.Range(61, 10).ToArray(), Ids((await Read(next: page.NextToken)).Items));
        await Assert.ThrowsExactlyAsync<QueryBudgetExceededException>(async () => await Read(5, maximum: 24));
        var secondWord = await db.QueryPageAsync(x => x.Description.FullText("gaming"), order: ByNumber,
            pageNumber: 2, pageSize: 1, pagination: p => p.CombinedResults().Use<OffsetStrategy>());
        Assert.AreEqual(3, secondWord.Items.Single().Id);
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await db.QueryPageAsync(x => x.Description.SimilarTo("origin"), pagination: p => p.CombinedResults().Use<OffsetStrategy>()));
    }

    [TestMethod]
    public async Task RetainedJumpKeepsOneCombinedTopKAndCanReturnToFirstPage()
    {
        var model = new Model();
        await using var services = Open(model);
        var db = await Seed(services, 125);
        ValueTask<IMultiIndexPage<IProduct>> Read(int? number = null, string? next = null) =>
            db.QueryPageAsync(branches: [x => x.Description.SimilarTo("origin", 100), x => x.Description.FullText("gaming")],
                pageSize: 10, continuation: next, pageNumber: number);
        int prior = model.Calls;
        var first = await Read(1);
        var last = await Read(10, first.NextToken);
        CollectionAssert.AreEqual(Enumerable.Range(91, 10).ToArray(), Ids(last.Items));
        Assert.AreEqual(91, last.Evidence[0].Matches[0].NativeRank);
        Assert.IsFalse(last.HasMore);
        Assert.IsEmpty(last.FullText);
        var second = await Read(next: first.NextToken);
        var again = await Read(next: second.PreviousToken);
        CollectionAssert.AreEqual(Ids(first.Items), Ids(again.Items));
        Assert.IsNull(again.PreviousToken);
        Assert.AreEqual(0L, again.Diagnostics.DistanceEvaluations);
        Assert.AreEqual(1, model.Calls - prior);
        var fresh = await Read(9);
        Assert.AreEqual(81, fresh.Items.First().Id);
        Assert.IsNotNull(fresh.NextToken);
        CollectionAssert.AreEqual(Ids(last.Items), Ids((await Read(next: fresh.NextToken)).Items));
    }
}
