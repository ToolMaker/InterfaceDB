// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class QueryPageTests
{
    private sealed class Pairs : IIndexPageStrategy
    {
        public string Name => "pairs";
        public string Version { get; set; } = "1";
        public IndexPageDelivery? Plan(IndexPageRequest request) =>
            request.Available.HasFlag(IndexPageAccess.Native)
                ? new(IndexPageAccess.Native, Math.Min(request.PageSize, 2)) : null;
    }

    [TestMethod]
    public async Task BoundedVectorCursorUsesOneEligibleSelectionAndDisposesOnEveryExit()
    {
        var vectors = new AlternativeVectors { Paged = true };
        var pairs = new Pairs();
        await using var provider = Open(new Model(), s =>
        {
            s.AddKeyedSingleton<IVectorIndexFactory>("products", vectors);
            s.AddKeyedSingleton<IIndexPageStrategy>("products", pairs);
            s.ConfigurePagination<IProduct>("products", p =>
                p.Index(x => x.Description, SearchIndexMode.Vector).Use<Pairs>());
        });
        var db = await Seed(provider, 14);
        ValueTask<IPage<IProduct>> Read(string? next = null, CancellationToken token = default) =>
            db.QueryPageAsync(filter: x => x.Id > 5, match: x => x.Description.SimilarTo("origin", 7),
                pageSize: 4, continuation: next, cancellationToken: token);
        var first = await Read();
        CollectionAssert.AreEqual(new[] { 6, 7, 8, 9 }, Ids(first.Items));
        Assert.AreEqual(9, vectors.Eligible);
        Assert.AreEqual(7, vectors.Requested);
        Assert.AreEqual(9L, first.Diagnostics.DistanceEvaluations);
        Assert.AreEqual(4, first.Diagnostics.IndexStrategies.Single().Batches);
        CollectionAssert.AreEqual(new[] { 2, 2, 2, 1 }, vectors.BatchSizes);
        var last = await Read(first.NextToken);
        CollectionAssert.AreEqual(new[] { 10, 11, 12 }, Ids(last.Items));
        Assert.AreEqual(0L, last.Diagnostics.DistanceEvaluations);
        Assert.AreEqual(0, last.Diagnostics.IndexStrategies.Single().Batches);
        Assert.AreEqual(1, vectors.Cursors);
        Assert.AreEqual(1, vectors.Closed);
        pairs.Version = "2";
        await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () => await Read(first.NextToken));
        _ = await db.QueryFirstAsync(x => x.Description.SimilarTo("origin", 7));
        Assert.AreEqual(1, vectors.Direct);
        Assert.AreEqual(1, vectors.Cursors);

        vectors.Adjust = result => result with { Neighbours = result.Neighbours.Take(3).ToArray() };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await Read());
        vectors.Adjust = result => result with { Neighbours = result.Neighbours.Reverse().ToArray() };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await Read());
        vectors.Adjust = null;
        using var cancel = new CancellationTokenSource();
        vectors.OnRead = cancel.Cancel;
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await Read(token: cancel.Token));
        Assert.AreEqual(4, vectors.Cursors);
        Assert.AreEqual(vectors.Cursors, vectors.Closed);
    }

    // A test adapter over the public scalar index. Production providers can stream their own postings.
    private sealed class PagedProperties : IPropertyIndexFactory, IIndexCursorCapabilities
    {
        internal int Cursors, Closed;
        internal Func<string[], string[]>? Adjust;
        public bool SupportsCursor(Type contract, string property, SearchIndexMode mode) =>
            contract == typeof(IProduct) && property == nameof(IProduct.Id) &&
            mode is SearchIndexMode.Range or SearchIndexMode.Exact;
        public IPropertyIndex Create(Type type, IndexFeatures features) =>
            new Column(this, ManagedPropertyIndexFactory.Instance.Create(type, features));

        private sealed class Column(PagedProperties owner, IPropertyIndex index) : IPropertyIndex, IPagedPropertyIndex
        {
            public bool CanPage(SearchComparisonOperator comparison) => true;
            public IIndexPageCursor<string> OpenCursor(SearchComparisonOperator comparison, object normalizedValue,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var keys = (index.Search(comparison, normalizedValue) ?? throw new InvalidDataException()).ToArray();
                Interlocked.Increment(ref owner.Cursors);
                return new Cursor(owner, owner.Adjust?.Invoke(keys) ?? keys);
            }

            private sealed class Cursor(PagedProperties owner, string[] keys) : IIndexPageCursor<string>
            {
                private int _offset;
                public IReadOnlyList<string> Read(int maximumItems, CancellationToken cancellationToken)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var count = Math.Min(keys.Length - _offset, maximumItems);
                    var batch = new ArraySegment<string>(keys, _offset, count);
                    _offset += count;
                    return batch;
                }
                public void Dispose() => Interlocked.Increment(ref owner.Closed);
            }

            public void Add(object value, string key) => index.Add(value, key);
            public void Remove(object value, string key) => index.Remove(value, key);
            public void BeginBulkLoad() => index.BeginBulkLoad();
            public void CompleteBulkLoad() => index.CompleteBulkLoad();
            public void Clear() => index.Clear();
            public void Dispose() => index.Dispose();
            public bool TryNormalizeValue(object value, out object normalized) => index.TryNormalizeValue(value, out normalized);
            public HashSet<string>? BorrowExact(object value) => index.BorrowExact(value);
            public HashSet<string>? Search(SearchComparisonOperator op, object value) => index.Search(op, value);
            public HashSet<string>? SearchRange(ObjectRangeQuery range) => index.SearchRange(range);
            public int? EstimateCount(SearchComparisonOperator op, object value) => index.EstimateCount(op, value);
            public int? EstimateRange(ObjectRangeQuery range) => index.EstimateRange(range);
            public bool TryIntersect(HashSet<string> target, int total, SearchComparisonOperator op, object value) =>
                index.TryIntersect(target, total, op, value);
            public bool TryIntersect(HashSet<string> target, int total, ObjectRangeQuery range) =>
                index.TryIntersect(target, total, range);
        }
    }

    [TestMethod]
    public async Task ScalarCursorDrainsBeforeMergingAndRejectsDuplicateOrUnknownKeys()
    {
        var columns = new PagedProperties();
        await using var services = Open(new Model(), s =>
        {
            s.AddKeyedSingleton<IPropertyIndexFactory>("products", columns);
            s.ConfigurePagination<IProduct>("products", p =>
            {
                p.Index(x => x.Id, SearchIndexMode.Range).Use<NativeIndexStrategy>();
                p.Index(x => x.Id, SearchIndexMode.Exact).Use<NativeIndexStrategy>();
            });
        });
        var db = await Seed(services, 20);
        ValueTask<IMultiIndexPage<IProduct>> Read(string? next = null) =>
            db.QueryPageAsync(filter: x => x.Id > 4, branches: [x => x.Id == 9, x => x.Description.SimilarTo("18", 5)],
                order: ByNumber, pageSize: 3, continuation: next);
        var first = await Read();
        CollectionAssert.AreEqual(new[] { 9, 16, 17 }, Ids(first.Items));
        Assert.AreEqual(6, first.Diagnostics.IndexStrategies.Single(s => s.Mode == SearchIndexMode.Range).Batches);
        Assert.AreEqual(1, first.Diagnostics.IndexStrategies.Single(s => s.Mode == SearchIndexMode.Exact).Batches);
        var last = await Read(first.NextToken);
        CollectionAssert.AreEqual(new[] { 18, 19, 20 }, Ids(last.Items));
        Assert.AreEqual(2, columns.Cursors);
        Assert.AreEqual(2, columns.Closed);
        Assert.AreEqual(9, (await db.QuerySingleAsync(x => x.Id == 9)).Id);
        Assert.AreEqual(2, columns.Cursors);
        columns.Adjust = keys => [keys[0], keys[0]];
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await Read());
        columns.Adjust = _ => ["missing"];
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await Read());
        columns.Adjust = keys => keys.Length == 1 ? [] : keys;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await db.QueryPageAsync(x => x.Id == 7, pageSize: 1));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await Read());
        Assert.AreEqual(columns.Cursors, columns.Closed);
    }
}
