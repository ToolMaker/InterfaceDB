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
public sealed class RelationshipQueryTests
{
    [TestMethod]
    [DataRow(false, false, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(false, false, StorageObjectCacheMode.WeakObject)]
    [DataRow(false, false, StorageObjectCacheMode.StrongObject)]
    [DataRow(false, true, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(true, false, StorageObjectCacheMode.StrongObject)]
    [DataRow(true, true, StorageObjectCacheMode.WeakObject)]
    public async Task QuerySyntaxPreservesPairsAndSnapshots(bool fileSource, bool fileTarget, StorageObjectCacheMode mode)
    {
        using var fixture = new RelationshipFixture();
        await using var db = fixture.Orders(fileSource, fileTarget, policy: StoragePolicy.Default with
        {
            ObjectCacheMode = mode, RaiseNotifications = false, WatchStorageChanges = false
        });
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        var orders = db.Repo<IOrder>("orders");
        var customers = db.Repo<ICustomer>("customers");
        var selectedRegion = 7;
        var query = from order in link.Source
                    where order.State == 1
                    join customer in link.Target.Where(c => c.Region == selectedRegion)
                        on order.CustomerId equals (int?)customer.Id
                    select new { order.Id, customer.Name };
        Assert.IsEmpty(await query.ToListAsync());
        var first = await customers.SaveAsync(new Customer { Id = 101, Name = "Ada", Region = 7 });
        var second = await customers.SaveAsync(new Customer { Id = 101, Name = "Ben", Region = 7 });
        await customers.SaveAsync(new Customer { Id = 102, Name = "Claire", Region = 9 });
        var saved = await orders.SaveManyAsync([
            new Order { Id = 1, CustomerId = 101, State = 1 },
            new Order { Id = 2, CustomerId = 101, State = 1 },
            new Order { Id = 3, CustomerId = 101, State = 0 },
            new Order { Id = 4, CustomerId = null, State = 1 },
            new Order { Id = 5, CustomerId = 333, State = 1 },
            new Order { Id = 6, CustomerId = 102, State = 1 }]);
        var revision = saved[0].Envelope!.RevisionTimestampUtcMicroseconds;
        var matches = await query.ToListAsync();
        CollectionAssert.AreEquivalent(new[] { "1-Ada", "2-Ada", "1-Ben", "2-Ben" },
            matches.Select(x => $"{x.Id}-{x.Name}").ToArray());
        var unique = await link.WhereRelatedAsync(o => o.State == 1, c => c.Region == selectedRegion).ToListAsync();
        CollectionAssert.AreEquivalent(new[] { 1, 2 }, unique.Select(x => x.Id).ToArray());
        selectedRegion = 9;
        Assert.AreEqual(6, (await query.SingleAsync()).Id);
        selectedRegion = 7;
        first.Name = "Changed";
        unique[0].State = 0;
        Assert.AreEqual(4, (await query.ToListAsync()).Count);
        Assert.IsFalse((await query.ToListAsync()).Any(x => x.Name == "Changed"));
        first.Region = 9;
        await customers.SaveAsync(first);
        Assert.AreEqual(2, (await query.ToListAsync()).Count);
        Assert.IsTrue(await customers.DeleteAsync(second));
        Assert.IsEmpty(await query.ToListAsync());
        Assert.AreEqual(revision, (await orders.QueryAsync(o => o.Id == 1))!.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.AreEqual(6, await orders.QueryManyAsync(_ => true).CountAsync());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task BooleanPostingNarrowsNestedKeysBeforeBudgeting(bool declared)
    {
        using var fixture = new RelationshipFixture();
        fixture.Add<IBill>("bills");
        fixture.Add<ICustomer>("people");
        // The private index must hold every bill. The declared path can run with a smaller
        // budget than the number of bills in the open posting.
        var options = new RelationshipOptions { MaximumCandidates = declared ? 4 : 60 };
        System.Linq.Expressions.Expression<Func<IBill, int>> id = declared
            ? b => b.IndexedBuyer!.Id
            : b => b.Buyer!.Id;
        fixture.Services.AddRelationship<IBill, ICustomer, int>(
            "customer", "bills", "people", id, c => c.Id, options);
        await using var db = fixture.Build();
        using var scope = db.CreateScope();
        var link = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<IBill, ICustomer, int>>("customer");
        var bills = db.Repo<IBill>("bills");
        await db.Repo<ICustomer>("people").SaveAsync(new Customer { Id = 7 });
        var saved = await bills.SaveManyAsync(Enumerable.Range(0, 48).Select(n => new Bill
        {
            Number = n, Open = n % 2 == 0, Buyer = new Customer { Id = n < 2 ? 7 : 8 },
            IndexedBuyer = new Customer { Id = n < 2 ? 7 : 8 }
        }));
        var plan = await link.ExplainAsync(b => b.Open, c => c.Id == 7);
        Assert.AreEqual(declared ? RelationshipKeyAccess.ExistingIndex : RelationshipKeyAccess.InMemoryIndex, plan.Source.Access);
        Assert.AreEqual(24, plan.Source.Candidates);
        Assert.AreEqual(1, plan.SourceKeysToRead);
        Assert.AreEqual(plan, await link.ExplainAsync(b => b.Open == true, c => c.Id == 7));
        Assert.AreEqual(plan, await link.ExplainAsync(b => !b.Open, c => c.Id == 7));
        Assert.AreEqual(0, (await link.WhereRelatedAsync(b => b.Open, c => c.Id == 7).SingleAsync()).Number);
        Assert.AreEqual(0, (await link.WhereRelatedAsync(b => b.Open == true, c => c.Id == 7).SingleAsync()).Number);
        Assert.AreEqual(1, (await link.JoinAsync(b => !b.Open, c => c.Id == 7).SingleAsync()).Source.Number);
        var edit = saved.Single(b => b.Number == 1);
        edit.Open = true;
        await bills.SaveAsync(edit);
        Assert.IsEmpty(await link.JoinAsync(b => !b.Open).ToListAsync());
        Assert.AreEqual(2, await link.JoinAsync(b => b.Open).CountAsync());
        Assert.IsEmpty(await link.JoinAsync(b => b.Open && !b.Open).ToListAsync());
    }

    [TestMethod]
    public async Task SelectiveFiltersNarrowBothIndexesAndBroadQueriesUseHash()
    {
        using var fixture = new RelationshipFixture();
        await using var db = fixture.Orders();
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        await db.Repo<IOrder>("orders").SaveManyAsync(Enumerable.Range(1, 120)
            .Select(x => new Order { Id = x, CustomerId = x % 30, State = x % 2 }));
        await db.Repo<ICustomer>("customers").SaveManyAsync(Enumerable.Range(0, 30)
            .Select(x => new Customer { Id = x, Region = x < 4 ? 7 : 2 }));
        var selective = await link.ExplainAsync(x => x.State == 1, x => x.Region == 7);
        Assert.AreEqual(RelationshipStrategy.TargetFirst, selective.Strategy);
        Assert.AreEqual(RelationshipKeyAccess.ExistingIndex, selective.Source.Access);
        Assert.IsTrue(selective.Source.FilterIndexed && selective.Target.FilterIndexed);
        Assert.AreEqual(60, selective.Source.Candidates);
        Assert.AreEqual(4, selective.Target.Candidates);
        Assert.AreEqual(8, selective.SourceKeysToRead);
        Assert.AreEqual(2, selective.TargetKeysToRead);
        Assert.AreEqual(8, await link.JoinAsync(o => o.State == 1, c => c.Region == 7).CountAsync());
        Assert.AreEqual(RelationshipStrategy.FilteredHash, (await link.ExplainAsync()).Strategy);
        Assert.AreEqual(120, await link.JoinAsync().CountAsync());
        Assert.AreEqual(RelationshipStrategy.SourceFirst, (await link.ExplainAsync(o => o.CustomerId == 2)).Strategy);
        Assert.AreEqual(4, await link.JoinAsync(o => o.CustomerId == 2).CountAsync());
    }
}

[StorageScope(VersionTag = "1.0.0")]
public interface IBill : IStoredContract<IBill>
{
    int Number { get; set; }
    [SearchIndex] bool Open { get; set; }
    [SearchIndex] ICustomer? IndexedBuyer { get; set; }
    ICustomer? Buyer { get; set; }
}

[MessagePackObject(true)]
public sealed partial class Bill : IBill
{
    public int Number { get; set; }
    public bool Open { get; set; }
    public ICustomer? IndexedBuyer { get; set; }
    public ICustomer? Buyer { get; set; }
    [IgnoreMember] public IObjectEnvelope<IBill>? Envelope { get; private set; }
}
