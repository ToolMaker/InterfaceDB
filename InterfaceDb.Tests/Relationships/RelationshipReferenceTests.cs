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
public sealed class RelationshipReferenceTests
{
    [TestMethod]
    [DataRow(RelationshipStrategy.SourceFirst)]
    [DataRow(RelationshipStrategy.TargetFirst)]
    [DataRow(RelationshipStrategy.FilteredHash)]
    public async Task EverySubsetOnEitherSideMatchesTheSameReferenceJoin(RelationshipStrategy strategy)
    {
        using var fixture = new RelationshipFixture();
        var planner = new Force(strategy);
        fixture.Services.AddKeyedSingleton<IRelationshipPlanner>("buyer", planner);
        await using var db = fixture.Orders();
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        var orders = db.Repo<IOrder>("orders");
        var customers = db.Repo<ICustomer>("customers");
        var a = await orders.SaveManyAsync([
            new Order { Id = 1, CustomerId = null, State = 0 },
            new Order { Id = 2, CustomerId = 2, State = 1 },
            new Order { Id = 3, CustomerId = 2, State = 2 },
            new Order { Id = 4, CustomerId = 3, State = 2 },
            new Order { Id = 5, CustomerId = 0, State = 0 }]);
        var b = await customers.SaveManyAsync([
            new Customer { Id = 2, Name = "A", Region = 0 },
            new Customer { Id = 2, Name = "B", Region = 1 },
            new Customer { Id = 3, Name = "C", Region = 2 },
            new Customer { Id = 4, Name = "D", Region = 1 }]);
        for (var mask = 0; mask < 64; mask++)
        {
            bool Selected(int bit) => (mask & (1 << bit)) != 0;
            var left0 = Selected(0);
            var left1 = Selected(1);
            var left2 = Selected(2);
            var right0 = Selected(3);
            var right1 = Selected(4);
            var right2 = Selected(5);
            var expected = (from order in a
                            from customer in b
                            where Selected(order.State) && Selected(customer.Region + 3)
                                && order.CustomerId == customer.Id
                            select (order.Id, customer.Name)).ToArray();
            System.Linq.Expressions.Expression<Func<IOrder, bool>> left = o =>
                (left0 && o.State == 0) || (left1 && o.State == 1) || (left2 && o.State == 2);
            System.Linq.Expressions.Expression<Func<ICustomer, bool>> right = c =>
                (right0 && c.Region == 0) || (right1 && c.Region == 1) || (right2 && c.Region == 2);
            var pairs = await link.JoinAsync(left, right).ToListAsync();
            CollectionAssert.AreEquivalent(expected, pairs.Select(x => (x.Source.Id, x.Target.Name)).ToArray(), $"mask {mask}");
            var found = await link.WhereRelatedAsync(left, right).ToListAsync();
            CollectionAssert.AreEquivalent(expected.Select(x => x.Id).Distinct().ToArray(),
                found.Select(x => x.Id).ToArray(), $"mask {mask}");
        }
        Assert.AreEqual(128, planner.Calls);
        int? pick = 3;
        Assert.AreEqual(1, await link.JoinAsync(x => x.CustomerId == pick).CountAsync());
        pick = null;
        Assert.AreEqual(0, await link.JoinAsync(x => x.CustomerId == pick).CountAsync());
        Assert.AreEqual(1, await link.JoinAsync(x => x.State >= 2 && x.State < 3, x => x.Region > 1).CountAsync());
        Assert.AreEqual(0, await link.JoinAsync(o => o.State == 1 && o.State == 2).CountAsync());
        Assert.AreEqual(0, await link.JoinAsync(o => o.CustomerId == 2 && o.CustomerId == 3).CountAsync());
        Assert.AreEqual(5, await link.JoinAsync(o => o.CustomerId == 2 || o.CustomerId == 3).CountAsync());
    }

    [TestMethod]
    public async Task StringsAreOrdinalWithExactMatchingAndNoImplicitNormalization()
    {
        using var fixture = new RelationshipFixture();
        fixture.Add<IOrder>("orders");
        fixture.Add<ICustomer>("customers");
        fixture.Services.AddRelationship<IOrder, ICustomer, string>("names", "orders", "customers", o => o.Code, c => c.Name);
        await using var db = fixture.Build();
        using var scope = db.CreateScope();
        var link = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<IOrder, ICustomer, string>>("names");
        string?[] names = [null, "", "A", "a", "İ", "i", "é", "e\u0301", " A", "A\0", "A "];
        await db.Repo<IOrder>("orders").SaveManyAsync(names.Select((name, id) =>
            new Order { Code = name!, Id = id, State = id % 2 }));
        await db.Repo<ICustomer>("customers").SaveManyAsync(names.Select((name, id) =>
            new Customer { Id = id, Name = name!, Region = id % 2 }));
        for (var group = 0; group <= 1; group++)
        {
            var rows = await link.JoinAsync(o => o.State == group).ToListAsync();
            CollectionAssert.AreEquivalent(Enumerable.Range(1, names.Length - 1)
                .Where(x => x % 2 == group).ToArray(), rows.Select(x => x.Source.Id).ToArray());
            Assert.IsTrue(rows.All(x => x.Source.Code == x.Target.Name && x.Source.Id == x.Target.Id));
        }
    }

    [TestMethod]
    public async Task GuidsAndNullableKeysRetainIdentityAcrossPrivateIndexRebuild()
    {
        using var fixture = new RelationshipFixture();
        fixture.Add<IReference>("history");
        fixture.Add<IReference>("catalog");
        fixture.Services.AddRelationship<IReference, IReference, Guid?>("reference", "history", "catalog",
            x => x.ReferenceId, y => y.Identity);
        await using var db = fixture.Build();
        using var scope = db.CreateScope();
        var link = scope.ServiceProvider
            .GetRequiredKeyedService<IRelationship<IReference, IReference, Guid?>>("reference");
        var source = db.Repo<IReference>("history");
        var target = db.Repo<IReference>("catalog");
        var id = Guid.NewGuid();
        await target.SaveManyAsync([new Reference { Identity = id }, new Reference { Identity = Guid.Empty }]);
        await source.SaveManyAsync([new Reference { ReferenceId = id }, new Reference { ReferenceId = null }]);
        var first = await link.JoinAsync().SingleAsync();
        Assert.AreEqual(id, first.Target.Identity);
        // More than 4,096 distinct touched keys switches incremental repair to a full private rebuild.
        foreach (var batch in Enumerable.Range(0, 4100).Chunk(256))
            await source.SaveManyAsync(batch.Select(i => new Reference { ReferenceId = i == 0 ? Guid.Empty : Guid.NewGuid() }));
        var now = await link.JoinAsync().ToListAsync();
        CollectionAssert.AreEquivalent(new[] { Guid.Empty, id }, now.Select(x => x.Target.Identity).ToArray());
        Assert.AreEqual(1, await link.JoinAsync(null, x => x.Identity == id).CountAsync());
    }

    private sealed class Force(RelationshipStrategy strategy) : IRelationshipPlanner
    {
        internal int Calls { get; private set; }
        public RelationshipStrategy Choose(RelationshipEstimate source, RelationshipEstimate target)
        {
            Calls++;
            return strategy;
        }
    }
}

[StorageScope(VersionTag = "1.0.0")]
public interface IReference : IStoredContract<IReference>
{
    [SearchIndex(SearchIndexMode.Exact)] Guid Identity { get; set; }
    Guid? ReferenceId { get; set; }
}

[MessagePackObject(true)]
public sealed partial class Reference : IReference
{
    public Guid Identity { get; set; }
    public Guid? ReferenceId { get; set; }
    [IgnoreMember] public IObjectEnvelope<IReference>? Envelope { get; private set; }
}
