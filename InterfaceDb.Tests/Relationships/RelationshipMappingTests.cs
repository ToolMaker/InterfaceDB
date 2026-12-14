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
public sealed class RelationshipMappingTests
{
    [TestMethod]
    public async Task NestedAndInheritedMappingsRemainIndependentAndPrivate()
    {
        using var fixture = new RelationshipFixture();
        fixture.Services.AddRelationship<IInvoice, ICustomer, int>("invoice", "sales", "people", i => i.Client!.Id, c => c.Id);
        fixture.Services.AddRelationship<IContractor, ICustomer, int>("contractor", "staff", "people", c => c.Id, c => c.Id);
        fixture.Services.AddRelationship<ICustomer, ICustomer, int>("reference", "other", "people", c => c.Id, c => c.Id);
        fixture.Add<IInvoice>("sales");
        fixture.Add<ICustomer>("people");
        fixture.Add<IContractor>("staff");
        fixture.Add<ICustomer>("other");
        long originalRevision;
        await using (var db = fixture.Build())
        {
            using var scope = db.CreateScope();
            var invoice = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<IInvoice, ICustomer, int>>("invoice");
            var staff = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<IContractor, ICustomer, int>>("contractor");
            var reference = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<ICustomer, ICustomer, int>>("reference");
            var sales = db.Repo<IInvoice>("sales");
            var people = db.Repo<ICustomer>("people");
            var contractors = db.Repo<IContractor>("staff");
            var other = db.Repo<ICustomer>("other");
            await contractors.SaveAsync(new Contractor { Id = 4, Name = "Jo" });
            Assert.IsEmpty(await staff.JoinAsync().ToListAsync());
            Assert.IsNull(await people.QueryAsync(_ => true));
            var history = await sales.SaveAsync(new Invoice { Number = 1, Client = new Customer { Id = 4, Name = "April" } });
            originalRevision = history.Envelope!.RevisionTimestampUtcMicroseconds;
            await sales.SaveAsync(new Invoice { Number = 2, Client = null });
            await other.SaveAsync(new Customer { Id = 4, Name = "Private" });
            Assert.IsEmpty(await invoice.WhereRelatedAsync().ToListAsync());
            var current = await people.SaveAsync(new Customer { Id = 4, Name = "May" });
            Assert.AreEqual(RelationshipKeyAccess.InMemoryIndex, (await invoice.ExplainAsync()).Source.Access);
            Assert.AreEqual(RelationshipKeyAccess.InMemoryIndex, (await staff.ExplainAsync()).Source.Access);
            Assert.AreEqual("Jo", (await staff.JoinAsync().SingleAsync()).Source.Name);
            Assert.AreEqual("Private", (await reference.JoinAsync().SingleAsync()).Source.Name);
            var live = await invoice.JoinAsync().SingleAsync();
            Assert.AreEqual("April", live.Source.Client!.Name);
            Assert.AreEqual("May", live.Target.Name);
            var ordinary = db.GetRequiredKeyedService<IIndexManager<IInvoice>>("sales");
            Assert.IsFalse(ordinary.ExplainSearch(i => i.Client!.Id == 4).UsesIndexes);
            await Assert.ThrowsExactlyAsync<NullReferenceException>(async () =>
                await sales.SearchManyAsync(i => i.Client!.Id == 4).ToListAsync());
            current.Name = "June";
            await people.SaveAsync(current);
            Assert.AreEqual("June", (await invoice.JoinAsync().SingleAsync()).Target.Name);
            Assert.AreEqual(originalRevision, (await invoice.JoinAsync().SingleAsync()).Source.Envelope!.RevisionTimestampUtcMicroseconds);
            var direct = db.GetRequiredKeyedService<IEnvelopeRepository<IInvoice>>("sales");
            var extra = await direct.WriteAsync(new Invoice { Number = 3, Client = new Customer { Id = 4 } });
            Assert.AreEqual(2, await invoice.JoinAsync().CountAsync());
            extra.Client!.Id = 99;
            extra = await direct.WriteAsync(extra);
            Assert.AreEqual(1, await invoice.JoinAsync().CountAsync());
            await direct.DeleteAsync(extra);
            await people.SaveAsync(new Customer { Id = 99 });
            Assert.AreEqual(1, await invoice.JoinAsync().CountAsync());
        }

        await using (var reopened = fixture.Build())
        {
            using var scope = reopened.CreateScope();
            var invoice = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<IInvoice, ICustomer, int>>("invoice");
            var live = await invoice.JoinAsync().SingleAsync();
            Assert.AreEqual("April", live.Source.Client!.Name);
            Assert.AreEqual("June", live.Target.Name);
            Assert.AreEqual(originalRevision, live.Source.Envelope!.RevisionTimestampUtcMicroseconds);
        }
    }

    [TestMethod]
    public async Task SwitchingLinksOffAndBackOnDoesNotLeaveACatalogOrMissSaves()
    {
        using var fixture = new RelationshipFixture();
        fixture.Add<IInvoice>("sales");
        fixture.Add<ICustomer>("customers");
        void Enable() => fixture.Services.AddRelationship<IInvoice, ICustomer, int>("buyer", "sales", "customers",
            o => o.Client!.Id, t => t.Id);
        Enable();
        await using (var db = fixture.Build())
        {
            using var scope = db.CreateScope();
            var link = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<IInvoice, ICustomer, int>>("buyer");
            await db.Repo<ICustomer>("customers").SaveAsync(new Customer { Id = 1 });
            await db.Repo<IInvoice>("sales").SaveAsync(new Invoice { Client = new Customer { Id = 1 } });
            Assert.AreEqual(1, await link.JoinAsync().CountAsync());
        }
        fixture.Services.Clear();
        fixture.Add<IInvoice>("sales");
        fixture.Add<ICustomer>("customers");
        await using (var db = fixture.Build())
        {
            Assert.IsNull(db.GetKeyedService<RelationshipDefinition>("buyer"));
            await db.Repo<IInvoice>("sales").SaveAsync(new Invoice { Client = new Customer { Id = 1 } });
        }
        Enable();
        await using (var db = fixture.Build())
        {
            using var scope = db.CreateScope();
            var link = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<IInvoice, ICustomer, int>>("buyer");
            Assert.AreEqual(2, await link.JoinAsync().CountAsync());
        }
    }

    [TestMethod]
    public void HintsAreBoundedAndDoNotGuessWhichRegistrationOrPropertyToUse()
    {
        var properties = RelationshipDiscovery.Between<ITwoAddresses, ICustomer>();
        Assert.AreEqual(2, properties.Count);
        Assert.IsTrue(properties.All(h => h.Ambiguous));
        Assert.AreEqual(RelationshipHintKind.Inheritance,
            RelationshipDiscovery.Between<IContractor, ICustomer>().Single().Kind);
        Assert.AreEqual(RelationshipHintKind.SharedImplementation,
            RelationshipDiscovery.Between<ICustomer, IContractor>(typeof(Contractor)).Single().Kind);
        Assert.IsEmpty(RelationshipDiscovery.Between<IOrder, ICustomer>());
    }

    [StorageScope]
    public interface ITwoAddresses : IStoredContract<ITwoAddresses>
    {
        ICustomer Shipping { get; }
        ICustomer Billing { get; }
    }
}
