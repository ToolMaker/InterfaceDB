// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Relationships;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class QueryPageTests
{
    private sealed class RecoveryDecision(Func<bool> decide) : IIndexRecoveryPolicy
    {
        public List<IndexRecoveryKind> Requests { get; } = [];
        public bool ShouldRecover(IndexRecoveryKind kind, int attempt)
        {
            Assert.AreEqual(1, attempt);
            Requests.Add(kind);
            return decide();
        }
    }

    private static ITypedSearchIndex<IProduct> ProductIndexes(IServiceProvider provider) =>
        ((IRelationshipIndexProvider<IProduct>)provider.GetRequiredKeyedService<IIndexManager<IProduct>>("products"))
            .AvailableIndexes!;

    [TestMethod]
    public async Task IndexRecovery_RepairsOnlyTheMissingKeysAcrossManyReadWindows()
    {
        var decision = new RecoveryDecision(() => true);
        await using var provider = Open(new Model(), services => services.AddSingleton<IIndexRecoveryPolicy>(decision));
        var products = await Seed(provider);
        var indexes = ProductIndexes(provider);
        Assert.AreEqual(2, (await products.QueryFirstAsync(x => x.Id == 2))!.Id);
        Assert.IsEmpty(decision.Requests);
        for (int i = 0; i < 300; ++i) indexes.Upsert("gone-" + i, Item(0, 1));
        var rows = await products.QueryManyAsync(x => x.Price == 1).ToListAsync();
        Assert.AreEqual(1, rows.Single().Id);
        Assert.IsEmpty(indexes.TryEvaluate(x => x.Id == 0)!);
        Assert.HasCount(1, indexes.TryEvaluate(x => x.Price == 1)!);
        Assert.IsTrue(decision.Requests.Count > 0);
        Assert.IsTrue(decision.Requests.All(k => k == IndexRecoveryKind.Scalar));
        decision.Requests.Clear();
        Assert.AreEqual(1, (await products.QueryFirstAsync(x => x.Price == 1))!.Id);
        Assert.IsEmpty(decision.Requests);
    }

    [TestMethod]
    public async Task IndexRecovery_ExistingRowRestoresItsCurrentValuesAcrossIndexes()
    {
        await using var provider = Open(new Model());
        var products = await Seed(provider);
        var row = await products.QueryFirstAsync(x => x.Id == 1);
        var indexes = ProductIndexes(provider);
        indexes.Upsert(row!.Envelope!.EnvelopeCacheKey, Item(99));
        Assert.IsNull(await products.QueryFirstAsync(x => x.Price == 99));
        Assert.IsEmpty(indexes.TryEvaluate(x => x.Id == 99)!);
        Assert.AreEqual(1, (await products.QueryFirstAsync(x => x.Id == 1))!.Id);
        Assert.AreEqual(1, (await products.SearchFirstAsync(x => x.Description.SimilarTo("origin", 1)))!.Id);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IndexRecovery_ReplacesDeletedTopHitBeforeReturningResults(bool paged)
    {
        await using var provider = Open(new Model());
        var products = await Seed(provider);
        var indexes = ProductIndexes(provider);
        indexes.Upsert("gone", Item(0));
        int nearest = paged
            ? (await products.QueryPageAsync(match: x => x.Description.SimilarTo("origin", 1), pageSize: 1)).Items.Single().Id
            : (await products.SearchFirstAsync(x => x.Description.SimilarTo("origin", 1)))!.Id;
        Assert.AreEqual(1, nearest);
        Assert.IsEmpty(indexes.TryEvaluate(x => x.Id == 0)!);
    }

    [TestMethod]
    public async Task IndexRecovery_ContinuationFromRepairedFirstPageResumesInOrder()
    {
        await using var provider = Open(new Model());
        var products = await Seed(provider);
        ProductIndexes(provider).Upsert("gone", Item(0));
        var first = await products.QueryPageAsync(match: x => x.Description.SimilarTo("origin", 3), pageSize: 1);
        Assert.AreEqual(1, first.Items.Single().Id);
        Assert.IsNotNull(first.NextToken);
        var second = await products.QueryPageAsync(match: x => x.Description.SimilarTo("origin", 3),
            pageSize: 1, continuation: first.NextToken);
        Assert.AreEqual(2, second.Items.Single().Id);
    }

    [TestMethod]
    public async Task IndexRecovery_KeyedDecisionCanDeclineARepairWithoutReturningMissingRecords()
    {
        var global = new RecoveryDecision(() => true);
        var local = new RecoveryDecision(() => false);
        await using var provider = Open(new Model(), services => services.AddSingleton<IIndexRecoveryPolicy>(global)
            .AddKeyedSingleton<IIndexRecoveryPolicy>("products", local));
        var products = await Seed(provider);
        var indexes = ProductIndexes(provider);
        indexes.Upsert("gone", Item(0));
        Assert.IsNull(await products.QueryFirstAsync(x => x.Id == 0));
        Assert.HasCount(1, indexes.TryEvaluate(x => x.Id == 0)!);
        Assert.IsEmpty(global.Requests);
        Assert.HasCount(1, local.Requests);
    }

    [TestMethod]
    public async Task IndexRecovery_ConcurrentSaveWinsOverAnOlderRepair()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var decision = new RecoveryDecision(() =>
        {
            ready.TrySetResult();
            return resume.Wait(TimeSpan.FromSeconds(10));
        });
        await using var provider = Open(new Model(), services => services.AddSingleton<IIndexRecoveryPolicy>(decision));
        var products = await Seed(provider);
        var row = (await products.QueryFirstAsync(x => x.Id == 1))!;
        var indexes = ProductIndexes(provider);
        indexes.Upsert(row.Envelope!.EnvelopeCacheKey, Item(99));
        var pending = Task.Run(async () => await products.QueryFirstAsync(x => x.Price == 99));
        try
        {
            Assert.AreSame(ready.Task, await Task.WhenAny(ready.Task, pending).WaitAsync(TimeSpan.FromSeconds(10)));
            row.Price = 1234;
            await products.SaveAsync(row);
        }
        finally { resume.Set(); }
        Assert.IsNull(await pending);
        Assert.AreEqual(1, (await products.QueryFirstAsync(x => x.Price == 1234))!.Id);
        Assert.IsEmpty(indexes.TryEvaluate(x => x.Price == 1)!);
    }
}
