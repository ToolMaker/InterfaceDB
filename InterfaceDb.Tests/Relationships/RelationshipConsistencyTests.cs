// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Relationships;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories.Relationships;

[TestClass]
public sealed class RelationshipConsistencyTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ChangeAfterMaterializationIsRetriedBeforeEmptyOrNonEmptyResultsAreExposed(bool empty)
    {
        using var fixture = new RelationshipFixture();
        var policy = new Interleaving();
        fixture.Services.AddKeyedSingleton<IRelationshipAccessPolicy>("buyer", policy);
        await using var db = fixture.Orders();
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        var orders = db.Repo<IOrder>("orders");
        var customers = db.Repo<ICustomer>("customers");
        await orders.SaveAsync(new Order { Id = 1, CustomerId = 5 });
        var customer = await customers.SaveAsync(new Customer { Id = 5, Region = empty ? 2 : 1 });
        policy.BeforeRelease = async () =>
        {
            customer.Region = empty ? 1 : 2;
            await customers.SaveAsync(customer);
        };
        var projected = 0;
        var query = link.Source.Join(link.Target.Where(c => c.Region == 1), o => o.CustomerId, c => c.Id,
            (_, _) => ++projected);
        var count = await query.CountAsync();
        Assert.AreEqual(empty ? 1 : 0, count);
        Assert.AreEqual(count, projected);
        Assert.IsGreaterThanOrEqualTo(4, policy.Calls);
    }

    [TestMethod]
    public async Task SavingBeforeFirstLinkedReadNeverIndexesAThenEditedCallerObject()
    {
        using var fixture = new RelationshipFixture();
        await using var db = fixture.Orders();
        using var scope = db.CreateScope();
        var orders = db.Repo<IOrder>("orders");
        var customers = db.Repo<ICustomer>("customers");
        var order = await orders.SaveAsync(new Order { Id = 11, CustomerId = 20, State = 2 });
        var client = await customers.SaveAsync(new Customer { Id = 20, Region = 7 });
        order.CustomerId = 100;
        client.Region = 4;
        var match = await scope.Buyer().JoinAsync(o => o.State == 2, c => c.Region == 7).SingleAsync();
        Assert.AreEqual(20, match.Source.CustomerId);
        Assert.AreEqual(7, match.Target.Region);
        Assert.AreEqual(1, await customers.SearchManyAsync(c => c.Region == 7).CountAsync());
        Assert.AreEqual(1, await orders.SearchManyAsync(o => o.CustomerId == 20).CountAsync());
    }

    [TestMethod]
    public async Task WriterThatOverlapsEveryReadReturnsRetryableFailureAndNeverProjects()
    {
        using var fixture = new RelationshipFixture();
        var policy = new Interleaving { Repeat = true };
        fixture.Services.AddKeyedSingleton<IRelationshipAccessPolicy>("buyer", policy);
        await using var db = fixture.Orders(options: new() { MaximumAttempts = 2 });
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        await db.Repo<IOrder>("orders").SaveAsync(new Order { Id = 1, CustomerId = 5 });
        var customers = db.Repo<ICustomer>("customers");
        var customer = await customers.SaveAsync(new Customer { Id = 5 });
        policy.BeforeRelease = async () => { customer.Region++; customer = await customers.SaveAsync(customer); };
        var projected = 0;
        var query = link.Source.Join(link.Target, o => o.CustomerId, c => c.Id, (_, _) => ++projected);
        await Assert.ThrowsExactlyAsync<RelationshipConcurrencyException>(async () => await query.FirstAsync());
        Assert.AreEqual(0, projected);
        policy.BeforeRelease = null;
        Assert.AreEqual(1, await query.SingleAsync());
    }

    [TestMethod]
    public async Task ActiveAndOverlappingWritersPrecludeAStableRead()
    {
        using var fixture = new RelationshipFixture();
        await using var db = fixture.Orders(options: new() { MaximumAttempts = 1 });
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        var publication = db.GetRequiredKeyedService<RelationshipPublication<IOrder>>("orders");
        var initial = publication.Capture();
        using var first = publication.Begin();
        using var second = publication.Begin();
        first.Complete();
        await Assert.ThrowsExactlyAsync<RelationshipConcurrencyException>(async () => await link.ExplainAsync());
        Assert.IsNull(publication.Capture());
        second.Complete();
        Assert.AreNotEqual(initial, publication.Capture());
        Assert.IsEmpty(await link.JoinAsync().ToListAsync());
        using (publication.Begin()) { } // Failure before the commit attempt remains retryable.
        Assert.IsEmpty(await link.JoinAsync().ToListAsync());
        using (var uncertain = publication.Begin()) uncertain.Committing();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await link.JoinAsync().ToListAsync());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RetainedEditsImportsAndNotificationsStayIndependent(bool file)
    {
        using var fixture = new RelationshipFixture();
        await using var db = fixture.Orders(file, file, policy: StoragePolicy.Default with
        {
            RetainedVersions = new(), RaiseNotifications = true, WatchStorageChanges = false,
            DurabilityMode = StorageDurabilityMode.Durable, RepositoryNotifications = new()
        });
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        var orders = db.Repo<IOrder>("orders");
        var customers = db.Repo<ICustomer>("customers");
        using var sub = ((IRepositoryNotifications<IOrder>)orders).SubscribeCreated(_ => ValueTask.CompletedTask);
        var order = await orders.SaveAsync(new Order { Id = 2, CustomerId = 5 });
        var customer = await customers.SaveAsync(new Customer { Id = 5 });
        await sub.WaitForIdleAsync();
        Assert.AreEqual(1L, sub.DeliveredCount);
        await using var edit = await customers.BeginEditAsync(customer.Envelope!.EnvelopeCacheKey);
        edit.Working.Id = 6;
        Assert.AreEqual(5, (await link.JoinAsync().SingleAsync()).Target.Id);
        await edit.SaveAsync();
        Assert.IsEmpty(await link.JoinAsync().ToListAsync());
        var revision = order.Envelope!.RevisionTimestampUtcMicroseconds;
        await ((IEnvelopeImportRepository<IOrder>)orders).ImportWithoutNotificationsAsync(
            new Order { Id = 3, CustomerId = 6 }, "import-1-record", revision, null);
        var imported = await link.JoinAsync().SingleAsync();
        Assert.AreEqual(3, imported.Source.Id);
        Assert.AreEqual(revision, imported.Source.Envelope!.RevisionTimestampUtcMicroseconds);
        await sub.WaitForIdleAsync();
        Assert.AreEqual(1L, sub.DeliveredCount);
    }

    [TestMethod]
    public async Task FileSnapshotSeesAnotherWriterWithWatchersOffAndDoesNotBlockSubsequentWrites()
    {
        using var fixture = new RelationshipFixture();
        await using var db = fixture.Orders(true, true);
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        await db.Repo<IOrder>("orders").SaveAsync(new Order { Id = 1, CustomerId = 81 });
        Assert.IsEmpty(await link.JoinAsync().ToListAsync());
        await using var other = fixture.Build();
        var writer = other.Repo<ICustomer>("customers");
        var customer = await writer.SaveAsync(new Customer { Id = 81, Name = "New" });
        Assert.AreEqual("New", (await link.JoinAsync().SingleAsync()).Target.Name);
        customer.Name = "Updated";
        customer = await writer.SaveAsync(customer);
        Assert.AreEqual("Updated", (await link.JoinAsync().SingleAsync()).Target.Name);
        Assert.IsTrue(await writer.DeleteAsync(customer));
        Assert.IsEmpty(await link.JoinAsync().ToListAsync());
    }

    private sealed class Probe : IRelationshipPlanner
    {
        public RelationshipStrategy Choose(RelationshipEstimate source, RelationshipEstimate target)
            => RelationshipStrategy.SourceFirst;
    }

    private sealed class Recovery(bool allow = true) : IIndexRecoveryPolicy
    {
        public List<(IndexRecoveryKind, int)> Attempts { get; } = [];
        public bool ShouldRecover(IndexRecoveryKind kind, int attempt)
        {
            Attempts.Add((kind, attempt));
            return allow && attempt == 1;
        }
    }

    private static ITypedSearchIndex<ICustomer> Customers(IServiceProvider db) =>
        ((IRelationshipIndexProvider<ICustomer>)db.GetRequiredKeyedService<IIndexManager<ICustomer>>("customers"))
            .AvailableIndexes!;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MissingRelationshipCandidatesRepairOnceWithoutLeakingPartialResults(bool exists)
    {
        using var fixture = new RelationshipFixture();
        var recovery = new Recovery();
        fixture.Services.AddKeyedSingleton<IIndexRecoveryPolicy>("customers", recovery);
        fixture.Services.AddKeyedSingleton<IRelationshipPlanner>("buyer", new Probe());
        await using var db = fixture.Orders();
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        await db.Repo<IOrder>("orders").SaveAsync(new Order { Id = 1, CustomerId = 5 });
        await db.Repo<ICustomer>("customers").SaveAsync(new Customer { Id = 5, Name = "kept" });
        await link.ExplainAsync();
        var indexes = Customers(db);
        indexes.Upsert("missing-a", new Customer { Id = 5 });
        indexes.Upsert("missing-b", new Customer { Id = 5 });
        if (exists)
            Assert.AreEqual(1, (await link.WhereRelatedAsync().SingleAsync()).Id);
        else
        {
            var projections = 0;
            var query = link.Source.Join(link.Target, o => o.CustomerId, c => c.Id, (_, _) => ++projections);
            Assert.AreEqual(1, await query.SingleAsync());
            Assert.AreEqual(1, projections);
        }
        Assert.IsNull(indexes.GetValues("missing-a"));
        Assert.IsNull(indexes.GetValues("missing-b"));
        Assert.AreEqual("kept", (await link.JoinAsync().SingleAsync()).Target.Name);
        Assert.AreEqual((IndexRecoveryKind.Relationship, 1), recovery.Attempts.Single());
    }

    [TestMethod]
    public async Task AChangedJoinKeyIsRestoredFromTheCommittedRecord()
    {
        using var fixture = new RelationshipFixture();
        fixture.Services.AddKeyedSingleton<IRelationshipPlanner>("buyer", new Probe());
        await using var db = fixture.Orders();
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        var orders = db.Repo<IOrder>("orders");
        await orders.SaveAsync(new Order { Id = 1, CustomerId = 5 });
        var row = await db.Repo<ICustomer>("customers").SaveAsync(new Customer { Id = 6, Name = "kept" });
        await link.ExplainAsync();
        Customers(db).Upsert(row.Envelope!.EnvelopeCacheKey, new Customer { Id = 5 });
        Assert.IsEmpty(await link.JoinAsync().ToListAsync());
        await orders.SaveAsync(new Order { Id = 2, CustomerId = 6 });
        Assert.AreEqual(2, (await link.JoinAsync().SingleAsync()).Source.Id);
    }

    [TestMethod]
    public async Task SupplementalIndexWithALostDeleteRehydratesOnlyTheMissingKey()
    {
        using var fixture = new RelationshipFixture();
        var recovery = new Recovery();
        fixture.Services.AddKeyedSingleton<IIndexRecoveryPolicy>("sales", recovery);
        fixture.Services.AddKeyedSingleton<IRelationshipPlanner>("invoice", new Probe());
        fixture.Add<IInvoice>("sales");
        fixture.Add<ICustomer>("people");
        fixture.Services.AddRelationship<IInvoice, ICustomer, int>("invoice", "sales", "people",
            row => row.Client!.Id, customer => customer.Id);
        await using var db = fixture.Build();
        using var scope = db.CreateScope();
        var link = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<IInvoice, ICustomer, int>>("invoice");
        var sales = db.Repo<IInvoice>("sales");
        var row = await sales.SaveAsync(new Invoice { Number = 1, Client = new Customer { Id = 5 } });
        await db.Repo<ICustomer>("people").SaveAsync(new Customer { Id = 5 });
        Assert.AreEqual(1, await link.JoinAsync().CountAsync());
        var publication = db.GetRequiredKeyedService<RelationshipPublication<IInvoice>>("sales");
        var slot = await publication.GetSupplementalAsync(RelationshipPath.Parse<IInvoice, int>(x => x.Client!.Id),
            db.GetRequiredKeyedService<IEnvelopeRepository<IInvoice>>("sales"), publication.Capture()!.Value, new(), default);
        Assert.IsNotNull(slot);
        try
        {
            var key = row.Envelope!.EnvelopeCacheKey;
            Assert.IsTrue(await sales.DeleteAsync(row));
            Assert.IsTrue(slot.Dirty!.Remove(key)); // Lost delete notification.
            Assert.IsNotNull(slot.Index.GetValues(key));
            Assert.IsEmpty(await link.JoinAsync().ToListAsync());
            Assert.IsNull(slot.Index.GetValues(key));
            Assert.AreEqual((IndexRecoveryKind.Relationship, 1), recovery.Attempts.Single());
        }
        finally { slot.Release(); }
    }

    [TestMethod]
    public async Task RevokedAccessPreventsRepairOfAlreadyReadCandidates()
    {
        using var fixture = new RelationshipFixture();
        var recovery = new Recovery();
        var policy = new Interleaving();
        fixture.Services.AddKeyedSingleton<IRelationshipAccessPolicy>("buyer", policy);
        fixture.Services.AddKeyedSingleton<IIndexRecoveryPolicy>("customers", recovery);
        fixture.Services.AddKeyedSingleton<IRelationshipPlanner>("buyer", new Probe());
        await using var db = fixture.Orders();
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        await db.Repo<IOrder>("orders").SaveAsync(new Order { Id = 1, CustomerId = 5 });
        await link.ExplainAsync();
        var indexes = Customers(db);
        indexes.Upsert("missing", new Customer { Id = 5 });
        policy.BeforeRelease = () =>
        {
            policy.Revoked = true;
            return Task.CompletedTask;
        };
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await link.JoinAsync().CountAsync());
        Assert.IsNotNull(indexes.GetValues("missing"));
        Assert.IsEmpty(recovery.Attempts);
    }

    [TestMethod]
    public async Task DeclinedRepairFailsWithoutRemovingTheCandidate()
    {
        using var fixture = new RelationshipFixture();
        var recovery = new Recovery(allow: false);
        fixture.Services.AddKeyedSingleton<IIndexRecoveryPolicy>("customers", recovery);
        fixture.Services.AddKeyedSingleton<IRelationshipPlanner>("buyer", new Probe());
        await using var db = fixture.Orders();
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        await db.Repo<IOrder>("orders").SaveAsync(new Order { Id = 1, CustomerId = 5 });
        await link.ExplainAsync();
        var indexes = Customers(db);
        indexes.Upsert("missing", new Customer { Id = 5 });
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await link.JoinAsync().CountAsync());
        Assert.IsNotNull(indexes.GetValues("missing"));
        Assert.AreEqual((IndexRecoveryKind.Relationship, 1), recovery.Attempts.Single());
    }

    private sealed class Interleaving : IRelationshipAccessPolicy
    {
        internal int Calls { get; private set; }
        internal Func<Task>? BeforeRelease { get; set; }
        internal bool Repeat { get; init; }
        internal bool Revoked { get; set; }

        public async ValueTask<RelationshipAccess?> AuthorizeAsync(RelationshipDefinition definition, CancellationToken token)
        {
            Calls++;
            if (Calls % 2 == 0 && BeforeRelease is { } run)
            {
                if (!Repeat) BeforeRelease = null;
                await run();
            }
            return Revoked ? null : new("local");
        }
    }
}
