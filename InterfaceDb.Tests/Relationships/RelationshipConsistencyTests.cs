using Idb.Libraries.Implementation.Relationships;
using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Exceptions;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services;
using Idb.Libraries.Abstractions.Services.Indexes;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Extensions;
using Idb.Storage.SegmentCore;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDb.Tests.Relationships;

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

    private sealed class Interleaving : IRelationshipAccessPolicy
    {
        internal int Calls { get; private set; }
        internal Func<Task>? BeforeRelease { get; set; }
        internal bool Repeat { get; init; }

        public async ValueTask<RelationshipAccess?> AuthorizeAsync(RelationshipDefinition definition, CancellationToken token)
        {
            Calls++;
            if (Calls % 2 == 0 && BeforeRelease is { } run)
            {
                if (!Repeat) BeforeRelease = null;
                await run();
            }
            return new("local");
        }
    }
}
