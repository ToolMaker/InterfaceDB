// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class QueryPageTests
{
    private sealed class EvidenceSections(ICombinedPagePartitioner partitioner) : IPageStrategy
    {
        public string Name => "evidence-sections";
        public PageDelivery? Plan(PageRequest request) => new(PageTraversal.RetainedResults, request.PageSize)
            { Partitioner = partitioner };
    }

    private sealed class ByMatchCount : ICombinedPagePartitioner
    {
        internal int Calls;
        internal int[] Counts = [];
        internal int[]? Broken;
        internal Action? OnRead;
        public string Version { get; set; } = "1";
        public IEnumerable<int> GetPageSizes(IReadOnlyList<PageEvidence> results, int maximumItems,
            CancellationToken cancellationToken)
        {
            Calls++;
            OnRead?.Invoke();
            Counts = results.Select(r => r.Matches.Count).ToArray();
            if (Broken is not null)
            {
                foreach (int value in Broken) yield return value;
                yield break;
            }
            for (int i = 0; i < results.Count;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int first = i++;
                while (i < results.Count && i - first < maximumItems && Counts[i] == Counts[first]) i++;
                yield return i - first;
            }
        }
    }

    [TestMethod]
    public async Task CustomFinalPartitionsOperateOnceOnDeduplicatedResultsAndSupportBackAndJump()
    {
        using var windows = new MemoryPageWindowStore();
        var sections = new ByMatchCount();
        var model = new Model();
        await using var provider = Open(model, s =>
        {
            s.AddSingleton<IPageWindowStore>(windows);
            s.AddSingleton<ICombinedPagePartitioner>(sections);
            s.AddKeyedSingleton<IPageStrategy, EvidenceSections>("products");
            s.ConfigurePagination<IProduct>("products", p => p.CombinedResults().Use<EvidenceSections>());
        });
        var db = await Seed(provider, 8);
        ValueTask<IMultiIndexPage<IProduct>> Read(string? next = null, int? number = null, int size = 3) =>
            db.QueryPageAsync(branches: [x => x.Id == 2, x => x.Description.FullText("gaming"),
                x => x.Description.SimilarTo("origin", 8)], order: ByNumber, pageSize: size,
                continuation: next, pageNumber: number);
        int calls = model.Calls;
        var first = await Read();
        CollectionAssert.AreEqual(new[] { 1, 3, 2, 2, 1, 1, 1, 1 }, sections.Counts);
        Assert.AreEqual(1, first.Items.Single().Id);
        var second = await Read(first.NextToken);
        Assert.AreEqual(2, second.Items.Single().Id);
        Assert.AreSame(second.Exact.Single(), second.Vector.Single());
        var fourth = await Read(first.NextToken, 4);
        CollectionAssert.AreEqual(new[] { 5, 6, 7 }, Ids(fourth.Items));
        var third = await Read(fourth.PreviousToken);
        CollectionAssert.AreEqual(new[] { 3, 4 }, Ids(third.Items));
        CollectionAssert.AreEqual(Ids(second.Items), Ids((await Read(third.PreviousToken)).Items));
        var last = await Read(fourth.NextToken);
        Assert.AreEqual(8, last.Items.Single().Id);
        Assert.IsFalse(last.HasMore);
        Assert.AreEqual(1, sections.Calls);
        Assert.AreEqual(1, windows.Statistics.Windows);
        Assert.AreEqual(1, model.Calls - calls);
        Assert.IsEmpty((await Read(first.NextToken, 6)).Items);
        await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () => await Read(first.NextToken, size: 4));
        sections.Version = "2";
        await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () => await Read(first.NextToken));
        CollectionAssert.AreEqual(Ids(fourth.Items), Ids((await Read(number: 4)).Items));
    }

    [TestMethod]
    public async Task InvalidOrCancelledFinalPartitionsCannotPublishIncompleteResults()
    {
        using var windows = new MemoryPageWindowStore();
        var sections = new ByMatchCount();
        await using var provider = Open(new Model(), s =>
        {
            s.AddSingleton<IPageWindowStore>(windows);
            s.AddSingleton<IPageStrategy>(new EvidenceSections(sections));
            s.ConfigurePagination(p => p.CombinedResults().Use<EvidenceSections>());
        });
        var db = await Seed(provider, 5);
        foreach (int[] invalid in new int[][] { [], [1, 2], [0, 2, 3], [3, 3], [-1], [4, 1], [int.MaxValue] })
        {
            sections.Broken = invalid;
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await db.QueryPageAsync(pageSize: 3, order: ByNumber));
        }
        using var cancel = new CancellationTokenSource();
        sections.Broken = null;
        sections.OnRead = cancel.Cancel;
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await db.QueryPageAsync(pageSize: 3, cancellationToken: cancel.Token));
        Assert.AreEqual(0, windows.Statistics.Windows);
        sections.OnRead = null;
        Assert.IsEmpty((await db.QueryPageAsync(x => x.Id < 0, pageSize: 3)).Items);
        Assert.AreEqual(0, windows.Statistics.Windows);
    }
}
