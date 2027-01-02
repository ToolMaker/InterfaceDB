// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class QueryPageTests
{
    // These providers use only public capabilities. No private index state is required.
    private sealed class AlternativeVectors(VectorPrecision precision = VectorPrecision.Exact) : IVectorIndexFactory, IIndexCursorCapabilities
    {
        internal int Created, Disposed, Upserts, Removes, Selections, Direct, Eligible, Requested;
        internal Func<VectorSelection, VectorSelection>? Adjust;
        internal bool Paged;
        internal int Cursors, Closed;
        internal readonly List<int> BatchSizes = [];
        internal Action? OnRead;
        public bool SupportsCursor(Type contract, string property, SearchIndexMode mode) =>
            Paged && contract == typeof(IProduct) && property == nameof(IProduct.Description) &&
            mode == SearchIndexMode.Vector;
        public string Version { get; set; } = "v1";
        public IVectorIndex Create(VectorIndexDefinition definition)
        {
            Interlocked.Increment(ref Created);
            Assert.AreEqual(1, definition.Model.Dimensions);
            Assert.AreEqual(VectorMetric.EuclideanDistance, definition.Model.Metric);
            return new Column(this, precision);
        }

        private sealed class Column(AlternativeVectors owner, VectorPrecision precision) : IVectorIndex, IDirectVectorSelection, IPagedVectorIndex
        {
            private readonly System.Collections.Concurrent.ConcurrentDictionary<string, float> _items = new(StringComparer.Ordinal);
            public VectorPrecision Precision => precision;
            public void Upsert(string key, ReadOnlyMemory<float> vector)
            {
                _items[key] = vector.Span[0];
                Interlocked.Increment(ref owner.Upserts);
            }
            public void Remove(string key)
            {
                _items.TryRemove(key, out _);
                Interlocked.Increment(ref owner.Removes);
            }
            public void Clear() => _items.Clear();
            public void Dispose() { Clear(); Interlocked.Increment(ref owner.Disposed); }

            public IVectorPageCursor OpenCursor(IVectorCandidates eligible, ReadOnlyMemory<float> query, int nearest,
                CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref owner.Cursors);
                owner.Requested = nearest;
                return new Cursor(owner, Select(eligible, query, nearest, cancellationToken));
            }

            private sealed class Cursor(AlternativeVectors owner, VectorSelection selection) : IVectorPageCursor
            {
                private int _start;
                public long DistanceEvaluations => selection.DistanceEvaluations;
                public IReadOnlyList<VectorNeighbour> Read(int maximumItems, CancellationToken cancellationToken)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    owner.OnRead?.Invoke();
                    owner.BatchSizes.Add(maximumItems);
                    var next = selection.Neighbours.Skip(_start).Take(maximumItems).ToArray();
                    _start += next.Length;
                    return next;
                }
                public void Dispose() => Interlocked.Increment(ref owner.Closed);
            }

            public VectorSelection SelectDirect(IVectorCandidates eligible, ReadOnlyMemory<float> query, int nearest,
                CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref owner.Direct);
                owner.Requested = nearest;
                return Select(eligible, query, nearest, cancellationToken);
            }
            public VectorSelection Select(IVectorCandidates eligible, ReadOnlyMemory<float> query, int nearest,
                CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref owner.Selections);
                var hits = new List<VectorNeighbour>();
                foreach (var (key, value) in _items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!eligible.TryGetVector(key, out var vector)) continue;
                    Assert.AreEqual(value, vector.Span[0]);
                    hits.Add(new(key, Math.Abs(value - query.Span[0])));
                }
                owner.Eligible = hits.Count;
                var result = new VectorSelection(hits.OrderBy(h => h.Score).ThenBy(h => h.Key, StringComparer.Ordinal)
                    .Take(nearest).ToArray(), hits.Count);
                return owner.Adjust?.Invoke(result) ?? result;
            }
        }
    }

    private sealed class ShortPages : IPageStrategy
    {
        public string Name => "short";
        public string Version { get; set; } = "1";
        public PageDelivery? Plan(PageRequest request) => request.Shape.Modes.HasFlag(SearchIndexMode.Vector)
            ? new(PageTraversal.RetainedResults, 1) : null;
    }

    private sealed class ChooseShort : IPaginationStrategyResolver
    {
        internal int Calls;
        public string Select(PageRequest request, IReadOnlyList<PageChoice> strategies)
        {
            Calls++;
            return strategies.FirstOrDefault(s => s.Name == "short")?.Name ?? strategies[0].Name;
        }
    }

    private sealed class CompositeFactory : IPropertyIndexFactory, IVectorIndexFactory, IOrderedPageIndexFactory
    {
        internal int Orders, Vectors;
        public IPropertyIndex Create(Type type, IndexFeatures features) =>
            ManagedPropertyIndexFactory.Instance.Create(type, features);
        public IOrderedPageIndex Create(IComparer<OrderedIndexEntry> comparer)
        {
            Orders++;
            return new OrderedPageIndexFactory().Create(comparer);
        }
        public IVectorIndex Create(VectorIndexDefinition definition)
        {
            Vectors++;
            return new AlternativeVectors().Create(definition);
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ScalarKeyDoesNotMaskOptionalGlobalProviders(bool keyed, bool explicitProviders)
    {
        var global = new CompositeFactory();
        var separate = new CompositeFactory();
        await using var services = Open(new Model(), s =>
        {
            s.AddSingleton<IPropertyIndexFactory>(global);
            if (keyed) s.AddKeyedSingleton<IPropertyIndexFactory>("products", ManagedPropertyIndexFactory.Instance);
            if (explicitProviders)
            {
                s.AddSingleton<IVectorIndexFactory>(separate);
                s.AddSingleton<IOrderedPageIndexFactory>(separate);
            }
        });
        var products = await Seed(services, 5);
        var ordered = await products.QueryPageAsync(x => x.Id > 0, 2, order: ByNumber,
            pagination: p => p.CombinedResults().Use<OrderedSeekStrategy>());
        Assert.HasCount(2, ordered.Items);
        var nearest = await products.QueryPageAsync(branches: [x => x.Description.SimilarTo("origin", 3)], pageSize: 2);
        Assert.HasCount(2, nearest.Items);
        var used = explicitProviders ? separate : global;
        var unused = explicitProviders ? global : separate;
        Assert.IsTrue(used.Orders > 0 && used.Vectors > 0);
        Assert.AreEqual(0, unused.Orders + unused.Vectors);
    }

    [TestMethod]
    [DataRow(9)]
    [DataRow(16)]
    public async Task RepeatedBranchesShareOneOrderedLayout(int count)
    {
        await using var services = Open(new Model());
        var products = await Seed(services, 20);
        static Expression<Func<IProduct, bool>> Match(int id) => x => x.Id == id;
        var branches = Enumerable.Range(1, count).Select(Match).ToArray();
        var ids = new List<int>();
        string? token = null;
        do
        {
            var result = await products.QueryPageAsync(branches: branches, pageSize: 3, continuation: token,
                pagination: p => p.Index(x => x.Id, SearchIndexMode.Exact).Use<OrderedSeekStrategy>());
            ids.AddRange(Ids(result.Items));
            Assert.IsTrue(ids.Count <= count);
            token = result.NextToken;
        } while (token is not null);
        CollectionAssert.AreEquivalent(Enumerable.Range(1, count).ToArray(), ids);
    }

    [TestMethod]
    public async Task AColdBranchKeepsTheWarmOrderNeededOnTheSamePage()
    {
        await using var provider = Open(new Model());
        var db = await Seed(provider, 20);
        await db.QueryPageAsync(pageSize: 3, order: ByNumber);
        for (int i = 0; i < 7; i++)
        {
            var order = QueryOrder<IProduct>.By(x => x.Price, descending: (i & 1) != 0, nullsLast: (i & 2) != 0)
                .ThenBy(x => x.Id, descending: (i & 4) != 0);
            await db.QueryPageAsync(pageSize: 3, order: order);
        }
        var page = await db.QueryPageAsync(branches: [x => x.Id == 3, x => x.Price == 4], pageSize: 3,
            pagination: p => p.Index(SearchIndexMode.Exact).Use<OrderedSeekStrategy>());
        CollectionAssert.AreEquivalent(new[] { 3, 4 }, Ids(page.Items));
    }

    private sealed class Ranker : IMultiIndexRanker
    {
        internal int Invocations, Count;
        public string Version { get; set; } = "1";
        public IReadOnlyList<double> Score(IReadOnlyList<IReadOnlyList<IndexMatch>> candidates, CancellationToken token)
        {
            Invocations++;
            Count = candidates.Count;
            return candidates.Select(c => (double)c[0].NativeRank!.Value).ToArray();
        }
    }

    [TestMethod]
    public async Task OneHundredNearestAreSelectedOnceAndRankingNeverChangesBranchOrder()
    {
        var ranker = new Ranker();
        var model = new Model();
        await using var services = Open(model, s => s.AddKeyedSingleton<IMultiIndexRanker>("products", ranker));
        var products = await Seed(services, 110);
        int prior = model.Calls;
        var combined = new List<int>();
        string? token = null;
        for (int part = 0; part < 4; part++)
        {
            var page = await products.QueryPageAsync(filter: x => x.Id <= 105,
                branches: [x => x.Description.SimilarTo("origin", 100)], pageSize: 25, continuation: token);
            Assert.AreEqual(part == 0 ? 105L : 0L, page.Diagnostics.DistanceEvaluations);
            Assert.AreEqual(part == 0 ? 1L : 0L, page.Diagnostics.RankerCalls);
            Assert.AreEqual(25L, page.Diagnostics.EntitiesHydrated);
            Assert.HasCount(25, page.Items);
            CollectionAssert.AreEqual(Ids(page.Items).Reverse().ToArray(), Ids(page.Vector));
            for (int i = 0; i < 25; i++)
            {
                var evidence = page.Evidence[i];
                Assert.AreEqual(1 + part * 25 + i, evidence.Rank);
                Assert.AreEqual(page.Items[i].Id, evidence.Matches.Single().NativeRank);
                Assert.AreEqual((double)page.Items[i].Id, evidence.Matches.Single().NativeScore);
                Assert.AreEqual((double)page.Items[i].Id, evidence.Score);
                Assert.AreSame(page.Items[i], page.Branch(0)[24 - i]);
            }
            combined.AddRange(Ids(page.Items));
            token = page.NextToken;
            Assert.AreEqual(part < 3, page.HasMore);
        }
        Assert.AreEqual(1, ranker.Invocations);
        Assert.AreEqual(100, ranker.Count);
        Assert.AreEqual(prior + 1, model.Calls);
        CollectionAssert.AreEqual(Enumerable.Range(1, 100).Reverse().ToArray(), combined.ToArray());
    }

    [TestMethod]
    public async Task AlternativeIndexSelectionAndCardinalityUsePublicRegistrationOnly()
    {
        var factory = new AlternativeVectors();
        var global = new AlternativeVectors();
        var resolver = new ChooseShort();
        var strategy = new ShortPages();
        await using (var provider = Open(new Model(), s =>
        {
            s.AddSingleton<IVectorIndexFactory>(global);
            s.AddKeyedSingleton<IVectorIndexFactory>("products", factory);
            s.AddKeyedSingleton<IPaginationStrategyResolver>("products", resolver);
            s.AddKeyedSingleton<IPageStrategy>("products", strategy);
            s.AddKeyedSingleton<ITextEmbeddingProvider>("second", new Model());
            s.AddMemoryRepository<IProduct>("second");
        }))
        {
            var products = await Seed(provider);
            var second = provider.GetRequiredKeyedService<IRepository<IProduct>>("second");
            await second.InitializeAsync();
            await second.SaveAsync(Item(42));
            var other = await second.QueryPageAsync(p => p.Description.SimilarTo("origin"));
            Assert.AreEqual(42, other.Items.Single().Id);
            Assert.AreEqual(1, global.Selections);
            Assert.AreEqual(0, resolver.Calls);
            var page = await products.QueryPageAsync(filter: x => x.Id >= 2, match: x => x.Description.SimilarTo("origin", 3));
            Assert.AreEqual(2, page.Items.Single().Id);
            Assert.AreEqual(3, factory.Eligible);
            Assert.AreEqual("short", page.Diagnostics.Strategy);
            Assert.AreEqual(1, resolver.Calls);
            Assert.AreEqual(1, factory.Selections);
            Assert.AreEqual(0, factory.Direct);
            strategy.Version = "new";
            await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () => await products.QueryPageAsync(
                filter: x => x.Id >= 2, match: x => x.Description.SimilarTo("origin", 3), continuation: page.NextToken));
            strategy.Version = "1";
            var scalar = await products.QueryPageAsync(x => x.Id > 1, pageSize: 2);
            Assert.AreEqual(PageTraversal.OrderedSeek, scalar.Diagnostics.Traversal);
            int decisions = resolver.Calls;
            Assert.AreEqual(1, (await products.QueryFirstAsync(x => x.Description.SimilarTo("origin")))!.Id);
            Assert.AreEqual(1, factory.Requested);
            Assert.AreEqual(1, (await products.SearchFirstAsync(x => x.Description.SimilarTo("origin")))!.Id);
            Assert.AreEqual(1, (await products.QueryAsync(x => x.Description.SimilarTo("origin")))!.Id);
            Assert.AreEqual(1, (await products.QuerySingleAsync(x => x.Description.SimilarTo("origin", 1))).Id);
            await Assert.ThrowsExactlyAsync<RepositoryQueryCardinalityException>(async () =>
                await products.QuerySingleAsync(x => x.Description.SimilarTo("origin", 2)));
            await Assert.ThrowsExactlyAsync<RepositoryQueryCardinalityException>(async () =>
                await products.QuerySingleOrDefaultAsync(x => x.Description.SimilarTo("origin", 4)));
            Assert.AreEqual(2, factory.Requested);
            Assert.IsNull(await products.QuerySingleOrDefaultAsync(x => x.Description.FullText("missing")));
            var stream = await products.QueryManyAsync(x => x.Description.SimilarTo("origin", 2)).ToArrayAsync();
            var search = await products.SearchManyAsync(x => x.Description.SimilarTo("origin", 2)).ToArrayAsync();
            CollectionAssert.AreEqual(new[] { 1, 2 }, Ids(stream));
            CollectionAssert.AreEqual(Ids(stream), Ids(search));
            Assert.AreEqual(8, factory.Direct);
            var offset = new MultiIndexQuery<IProduct> { Offset = 1, Limit = 2 }.Vector(x => x.Description, "origin", 4);
            var slice = await products.SearchIndexesAsync(offset).ToGroupsAsync();
            Assert.AreEqual(3, factory.Requested);
            CollectionAssert.AreEqual(new[] { 2, 3 }, Ids(slice.Combined.Select(r => r.Entity)));
            CollectionAssert.AreEqual(new int?[] { 2, 3 }, slice.Vector.Select(r => r.Matches[0].NativeRank).ToArray());
            Assert.AreEqual(decisions, resolver.Calls);
            var stale = await products.QuerySingleAsync(x => x.Id == 1);
            stream[0].Description = "20 edited";
            await products.SaveAsync(stream[0]);
            int written = factory.Upserts;
            stale.Description = "0 stale";
            await Assert.ThrowsExactlyAsync<WriteConflictException<IProduct>>(async () => await products.SaveAsync(stale));
            Assert.AreEqual(written, factory.Upserts);
            Assert.AreEqual(2, (await products.QueryFirstAsync(x => x.Description.SimilarTo("origin")))!.Id);
            await products.DeleteAsync(stream[1]);
            Assert.AreEqual(1, factory.Removes);
            Assert.AreEqual(3, (await products.QueryFirstAsync(x => x.Description.SimilarTo("origin")))!.Id);
        }
        Assert.IsGreaterThan(0, factory.Created);
        Assert.AreEqual(factory.Created, factory.Disposed);
        Assert.AreEqual(global.Created, global.Disposed);
    }

    [TestMethod]
    public async Task ApproximateSelectionRequiresExplicitOptIn()
    {
        var provider = new AlternativeVectors(VectorPrecision.Approximate);
        await using var services = Open(new Model(), s => s.AddSingleton<IVectorIndexFactory>(provider));
        var products = await Seed(services);
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await products.QueryPageAsync(x => x.Description.SimilarTo("origin", 2)));
        Assert.AreEqual(0, provider.Selections);
        var first = await products.QueryPageAsync(x => x.Description.SimilarTo("origin", 2), 1, allowApproximate: true);
        Assert.AreEqual(VectorPrecision.Approximate, first.Diagnostics.Precision);
        Assert.AreEqual(1, provider.Selections);
        await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () =>
            await products.QueryPageAsync(x => x.Description.SimilarTo("origin", 2), 1, first.NextToken));
    }

    public sealed class Import : IProduct
    {
        [SearchIndex] public int Batch { get; set; }
        public int Id { get; set; }
        public int Price { get; set; }
        public string? Category { get; set; } = "Electronics";
        public string Description { get; set; } = "";
        public string? Notes { get; set; }
        public IObjectEnvelope<IProduct>? Envelope { get; private set; }
    }

    [TestMethod]
    public async Task ImplementationRestrictionPrecedesTopKAndDoesNotCollapseSharedBusinessIds()
    {
        await using var services = Open(new Model());
        var products = await Seed(services);
        await products.SaveAsync(new Import { Id = 1, Description = "0 import" });
        var both = await products.QueryPageAsync(branches: [x => x.Id == 1, x => x.Description.SimilarTo("origin", 2)]);
        Assert.HasCount(2, both.Items);
        Assert.HasCount(2, both.Exact);
        Assert.AreNotEqual(both.Items[0].GetType(), both.Items[1].GetType());
        var concrete = await products.QueryPageAsync<Product>(x => x.Description.SimilarTo("origin", 1));
        Assert.AreEqual(1, concrete.Items.Single().Id);
        var imports = await products.QueryPageAsync<Import>(branches: [x => x.Description.SimilarTo("origin", 2)]);
        Assert.AreEqual("0 import", imports.Vector.Single().Description);
        Assert.AreEqual(2, (await products.QueryManyAsync<Product>(x => x.Description.SimilarTo("origin", 2)).ToArrayAsync()).Length);
        Assert.AreEqual(1, (await products.SearchFirstAsync<Product>(x => x.Description.SimilarTo("origin")))!.Id);
    }
}
