// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB


using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Reporting;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class QueryPageTests
{
    private sealed class ProductVisibility : IPropertyAccessPolicy
    {
        internal string? Hidden;
        internal QueryAccessOperation? Grant;
        internal readonly List<QueryAccessRequest> Exceptions = [];
        public bool IsAllowed(in QueryAccessRequest request) =>
            request.Operation != QueryAccessOperation.Read || request.PropertyPath != Hidden;

        public bool IsAllowedWhenHidden(in QueryAccessRequest request)
        {
            Exceptions.Add(request);
            return request.Operation == Grant;
        }
    }

    [TestMethod]
    public async Task PropertyAccessRejectsWholeRowsBeforeReadingOrPlanningIncludingUnindexedProperties()
    {
        var visibility = new ProductVisibility();
        var planner = new ProductAccess();
        await using var provider = Open(new Model(), s =>
        {
            s.AddSingleton<IQueryAccessPolicy>(visibility);
            s.AddKeyedSingleton<IQueryPlanner>("products", planner);
        });
        var products = await Seed(provider);
        var many = products.QueryManyAsync(_ => true);
        var first = await products.QueryPageAsync(x => x.Price > 0, 1, order: ByNumber);
        Assert.IsNotNull(first.NextToken);
        var plans = planner.Plans;
        visibility.Hidden = nameof(IProduct.Notes);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await many.ToListAsync());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await products.QueryManyAsync<Product>(_ => true).ToListAsync());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await products.QueryFirstByStorageKeyAsync("missing"));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await products.QueryManyByStorageKeyAsync("missing").ToListAsync());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await products.QueryPageAsync(x => x.Price > 0, 1, first.NextToken, order: ByNumber));
        Assert.AreEqual(plans, planner.Plans);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await ((IMultiIndexSource<IProduct>)products).SearchIndexesAsync(
                new MultiIndexQuery<IProduct>().Exact(x => x.Id, 1)).ToListAsync());
        Assert.IsEmpty(visibility.Exceptions);
        visibility.Hidden = null;
        Assert.HasCount(4, await many.ToListAsync());
    }

    [TestMethod]
    public async Task PropertyAccessHiddenGrantOnlyPermitsThatOperationAndNeverReturnsTheHiddenField()
    {
        var visibility = new ProductVisibility { Hidden = nameof(IProduct.Price) };
        await using var provider = Open(new Model(), s => s.AddSingleton<IQueryAccessPolicy>(visibility));
        var products = await Seed(provider);
        var indexes = provider.GetRequiredKeyedService<IIndexManager<IProduct>>("products");
        Expression<Func<IProduct, bool>> filter = x => x.Price > 0;
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => indexes.ExplainSearch(filter));
        Assert.AreEqual(QueryAccessOperation.Filter, visibility.Exceptions.Single().Operation);
        visibility.Grant = QueryAccessOperation.Filter;
        indexes.ExplainSearch(filter);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await products.QueryFirstAsync(filter));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await ((IMultiIndexSource<IProduct>)products).SearchIndexesAsync(
                new MultiIndexQuery<IProduct>().Exact(x => x.Price, 1)).ToListAsync());
        Assert.AreEqual(QueryAccessOperation.Exact, visibility.Exceptions.Last().Operation);
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface IPlainRow : IStoredContract<IPlainRow>
    {
        string Notes { get; set; }
    }

    public sealed class PlainRow : IPlainRow
    {
        public string Notes { get; set; } = "";
        public IObjectEnvelope<IPlainRow>? Envelope { get; private set; }
    }

    [TestMethod]
    public async Task PropertyAccessAlsoProtectsUnindexedReadsAndNotificationDeliveryAfterRevocation()
    {
        var visibility = new ProductVisibility();
        var services = new ServiceCollection().AddSingleton<IQueryAccessPolicy>(visibility);
        services.AddMemoryRepository<IPlainRow>("plain", storagePolicy: StoragePolicy.Default with
        {
            RepositoryNotifications = new()
        });
        await using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredKeyedService<IRepository<IPlainRow>>("plain");
        await repository.InitializeAsync();
        var notifications = (IRepositoryNotifications<IPlainRow>)repository;
        using var subscription = notifications.SubscribeCreated(_ => ValueTask.CompletedTask);
        await subscription.Ready;
        var report = ((IReportSource<IPlainRow>)repository).ScanForReportAsync();
        visibility.Hidden = nameof(IPlainRow.Notes);
        Assert.ThrowsExactly<UnauthorizedAccessException>(() =>
            notifications.SubscribeCreated(_ => ValueTask.CompletedTask));
        await repository.SaveAsync(new PlainRow { Notes = "Private" });
        Assert.AreEqual(RepositorySubscriptionEndReason.KeepAliveExpired,
            await subscription.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.AreEqual(0L, subscription.DeliveredCount);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await report.ToListAsync());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await repository.QueryFirstAsync(_ => true));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await ((IRecordBatchReader<IPlainRow>)repository).GetByRecordIdsAsync(["missing"]));
        visibility.Hidden = null;
        Assert.AreEqual("Private", (await repository.QueryFirstAsync(_ => true))?.Notes);
    }

    private sealed class ProductAccess : IQueryAccessPolicy, IQueryPlanner
    {
        public string? Denied;
        public int Plans;
        public List<QueryAccessRequest> Requests { get; } = [];
        public bool IsAllowed(in QueryAccessRequest request)
        {
            Requests.Add(request);
            return request.PropertyPath != Denied;
        }
        public QueryPlanPolicy Plan(QueryShape shape) { Plans++; return new(); }
    }

    [TestMethod]
    public async Task AccessChecksPrecedeStatisticsPlanningAndEmbeddingAndApplyToEveryBookmark()
    {
        var model = new Model();
        var access = new ProductAccess { Denied = "Description" };
        var global = new ProductAccess();
        await using var provider = Open(model, s =>
        {
            s.AddSingleton<IQueryAccessPolicy>(global);
            s.AddKeyedSingleton<IQueryAccessPolicy>("products", access);
            s.AddKeyedSingleton<IQueryPlanner>("products", access);
        });
        var products = await Seed(provider);
        int embeddings = model.Calls;
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await products.QueryPageAsync(branches: [x => x.Id == 1, x => x.Description.SimilarTo("origin", 2)], pageSize: 1));
        Assert.AreEqual(QueryAccessOperation.Vector, access.Requests.Last().Operation);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await products.QueryFirstAsync(x => x.Description.FullText("gaming")));
        Assert.AreEqual(QueryAccessOperation.FullText, access.Requests.Last().Operation);
        access.Denied = "Id";
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await products.QueryPageAsync(x => x.Price > 0, 1, order: ByNumber));
        Assert.AreEqual(QueryAccessOperation.Order, access.Requests.Last().Operation);
        Assert.AreEqual(0, access.Plans);
        Assert.AreEqual(embeddings, model.Calls);
        access.Denied = null;
        access.Requests.Clear();
        var first = await products.QueryPageAsync(x => x.Price > 0, 1, order: ByNumber);
        Assert.IsNotNull(first.NextToken);
        Assert.HasCount(2, access.Requests);
        Assert.IsTrue(access.Requests.All(r => r.Contract == typeof(IProduct) && Equals(r.Store, "products")));
        access.Denied = "Price";
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await products.QueryPageAsync(x => x.Price > 0, 1, first.NextToken, order: ByNumber));
        Assert.IsEmpty(global.Requests);
    }

    [TestMethod]
    public async Task ScalarAccessChecksAllBranchesAndExplainWithoutCachingDecisions()
    {
        var access = new ProductAccess();
        await using var provider = Open(new Model(), s => s.AddSingleton<IQueryAccessPolicy>(access));
        var products = await Seed(provider);
        var indexes = provider.GetRequiredKeyedService<IIndexManager<IProduct>>("products");
        Expression<Func<IProduct, bool>> filter = x => x.Price > 0 || (x.Category!.Length > 2 && x.Price < 10);
        Assert.IsNotNull(await products.QueryFirstAsync(filter));
        Assert.HasCount(2, access.Requests);
        access.Denied = "Category";
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => indexes.ExplainSearch(filter));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await products.SearchFirstAsync(filter));
        Assert.IsNotNull(await products.QueryFirstAsync(_ => true));
        access.Denied = "Id";
        var results = ((IMultiIndexSource<IProduct>)products).SearchIndexesAsync(
            new MultiIndexQuery<IProduct>().Exact(x => x.Id, 1));
        var many = products.QueryManyAsync(x => x.Id == 1);
        access.Denied = null;
        Assert.HasCount(1, await many.ToListAsync());
        Assert.HasCount(1, await results.ToListAsync());
        access.Denied = "Id";
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await many.ToListAsync());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await results.ToListAsync());
        Assert.AreEqual(QueryAccessOperation.Exact, access.Requests.Last().Operation);
    }
}
