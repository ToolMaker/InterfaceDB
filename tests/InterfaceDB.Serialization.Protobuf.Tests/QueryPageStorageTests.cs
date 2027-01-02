// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Serialization.Protobuf;

public sealed partial class StringFieldTests
{
    [TestMethod]
    [DataRow(ContractRepositoryType.Memory, false, StorageObjectCacheMode.StrongObject)]
    [DataRow(ContractRepositoryType.Memory, true, StorageObjectCacheMode.WeakObject)]
    [DataRow(ContractRepositoryType.SegmentCore, false, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(ContractRepositoryType.SegmentCore, true, StorageObjectCacheMode.StrongObject)]
    [DataRow(ContractRepositoryType.AtlasCore, false, StorageObjectCacheMode.WeakObject)]
    [DataRow(ContractRepositoryType.AtlasCore, true, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(ContractRepositoryType.FileSystem, false, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(ContractRepositoryType.FileSystem, true, StorageObjectCacheMode.MetadataOnly)]
    public async Task QueryPage_StorageMatrixRetainsSelectionAndRejectsAnotherOwner(
        ContractRepositoryType engine, bool protobuf, StorageObjectCacheMode mode)
    {
        using var fixture = new Articles(engine, protobuf, VectorMetric.CosineSimilarity, rank: true);
        ValueTask<IMultiIndexPage<IArticle>> Read(IRepository<IArticle> db, string? next = null) =>
            db.QueryPageAsync(filter: p => p.Category == "visible",
                branches: [p => p.Text.SimilarTo("wild bunny", 2), p => p.Text.FullText("forest rabbit")],
                pageSize: 1, continuation: next);
        string? token;
        await using (var provider = fixture.Open(cacheMode: mode))
        {
            var db = provider.GetRequiredKeyedService<IRepository<IArticle>>("articles");
            await db.InitializeAsync();
            await Seed(db);
            var count = fixture.Provider.Count;
            var first = await Read(db);
            token = first.NextToken;
            Assert.IsTrue(first.HasMore);
            Assert.AreSame(first.FullText.Single(), first.Vector.Single());
            Assert.AreEqual("A", first.Items.Single().Title);
            Assert.AreEqual(3, first.Diagnostics.Candidates);
            Assert.AreEqual(1, first.Diagnostics.EntitiesHydrated);
            Assert.AreEqual(1, first.Diagnostics.QueryEmbeddingCalls);
            var second = await Read(db, token);
            var third = await Read(db, second.NextToken);
            Assert.IsFalse(third.HasMore);
            Assert.IsNotNull(third.PreviousToken);
            var back = await Read(db, third.PreviousToken);
            Assert.AreEqual(second.Items.Single().Title, back.Items.Single().Title);
            Assert.AreEqual(0L, back.Diagnostics.DistanceEvaluations);
            CollectionAssert.AreEquivalent(new[] { "A", "B", "C" },
                first.Items.Concat(second.Items).Concat(third.Items).Select(p => p.Title).ToArray());
            Assert.AreEqual(1, fixture.Ranker.Count);
            Assert.AreEqual(count + 1, fixture.Provider.Count);
            var ordinary = await db.QueryPageAsync(p => p.Category == "visible", 2,
                order: QueryOrder<IArticle>.By(p => p.Title, descending: true));
            Assert.AreEqual(PageTraversal.OrderedSeek, ordinary.Diagnostics.Traversal);
            CollectionAssert.AreEqual(new[] { "C", "B" }, ordinary.Items.Select(p => p.Title).ToArray());
            var last = await db.QueryPageAsync(p => p.Category == "visible", 2, ordinary.NextToken,
                order: QueryOrder<IArticle>.By(p => p.Title, descending: true));
            Assert.IsFalse(last.HasMore);
            Assert.AreEqual("A", last.Items.Single().Title);
            var number = await db.QueryPageAsync(p => p.Category == "visible", pageNumber: 2, pageSize: 2,
                order: QueryOrder<IArticle>.By(p => p.Category).ThenBy(p => p.Title),
                pagination: p => p.CombinedResults().Use<PositionalStrategy>());
            Assert.AreEqual("C", number.Items.Single().Title);
            Assert.AreEqual(1L, number.Diagnostics.KeysExamined);
            Assert.IsNotNull(number.PreviousToken);
            Console.WriteLine($"{engine} protobuf={protobuf} {mode} first {first.Diagnostics} next {second.Diagnostics}");
        }
        fixture.Provider.Model = fixture.Provider.Model with { Version = "2" };
        await using var nextOwner = fixture.Open(cacheMode: mode);
        var reopened = nextOwner.GetRequiredKeyedService<IRepository<IArticle>>("articles");
        await reopened.InitializeAsync();
        await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () => await Read(reopened, token));
        if (engine != ContractRepositoryType.Memory)
        {
            var fresh = await Read(reopened);
            Assert.AreEqual("A", fresh.Items.Single().Title);
        }
    }

    private sealed class UnapprovedFactory : IVectorIndexFactory
    {
        public int Calls;
        public IVectorIndex Create(VectorIndexDefinition definition)
        {
            Calls++;
            throw new AssertFailedException("Unapproved vector provider received a protected definition.");
        }
    }

    [TestMethod]
    public async Task QueryPage_RejectsUnapprovedVectorProviderBeforeAnyProtectedInput()
    {
        using var fixture = new Articles(ContractRepositoryType.Memory, false, VectorMetric.CosineSimilarity, rank: false);
        var factory = new UnapprovedFactory();
        await using var provider = fixture.Open(vectors: factory);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            var db = provider.GetRequiredKeyedService<IRepository<IArticle>>("articles");
            await db.InitializeAsync();
        });
        Assert.AreEqual(0, factory.Calls);
        Assert.AreEqual(0, fixture.Provider.Count);
    }
}
