// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB


using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories.Relationships;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories.Relationships;

[TestClass]
public sealed class RelationshipQueryAccessTests
{
    private sealed class Access : IQueryAccessPolicy
    {
        public string? Denied;
        public bool IsAllowed(in QueryAccessRequest request) => request.PropertyPath != Denied;
    }

    private sealed class Visibility(string hidden) : IPropertyAccessPolicy
    {
        public bool AllowHiddenJoin { get; set; }
        public bool IsAllowed(in QueryAccessRequest request) =>
            request.Operation != QueryAccessOperation.Read || request.PropertyPath != hidden;
        public bool IsAllowedWhenHidden(in QueryAccessRequest request) =>
            AllowHiddenJoin && request.Operation == QueryAccessOperation.Join;
    }

    [TestMethod]
    public async Task HiddenKeyCannotDiscloseMatchesOrEstimatesWithoutExplicitJoinPermission()
    {
        using var fixture = new RelationshipFixture();
        var policy = new Visibility(nameof(ICustomer.Id));
        fixture.Services.AddKeyedSingleton<IQueryAccessPolicy>("customers", policy);
        await using var db = fixture.Orders();
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await link.ExplainAsync());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await link.WhereRelatedAsync().ToListAsync());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await link.JoinAsync().ToListAsync());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await link.SelectRelatedAsync((o, c) => o.Id).ToListAsync());

        policy.AllowHiddenJoin = true;
        await db.Repo<ICustomer>("customers").SaveAsync(new Customer { Id = 3, Region = 5 });
        await db.Repo<IOrder>("orders").SaveAsync(new Order { Id = 1, CustomerId = 3 });
        await link.ExplainAsync();
        Assert.AreEqual(1, (await link.WhereRelatedAsync().SingleAsync()).Id);
        Assert.AreEqual(5, await link.SelectRelatedAsync((o, c) => c.Region).SingleAsync());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await link.JoinAsync().ToListAsync());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await link.SelectRelatedAsync((o, c) => c.Id).ToListAsync());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProjectionChecksOnlyReturnedPropertiesAndRejectsOpaqueSelectors(bool fileTarget)
    {
        using var fixture = new RelationshipFixture();
        fixture.Services.AddKeyedSingleton<IQueryAccessPolicy>("customers", new Visibility(nameof(ICustomer.Name)));
        await using var db = fixture.Orders(fileTarget: fileTarget);
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        await db.Repo<ICustomer>("customers").SaveAsync(new Customer { Id = 3, Region = 5, Name = "private" });
        await db.Repo<IOrder>("orders").SaveAsync(new Order { Id = 1, CustomerId = 3, Code = "A" });
        var projected = await link.SelectRelatedAsync((o, c) => new { o.Code, c.Region }).SingleAsync();
        Assert.AreEqual("A", projected.Code);
        Assert.AreEqual(5, projected.Region);
        Assert.AreEqual(1, (await link.WhereRelatedAsync().SingleAsync()).Id);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await link.JoinAsync().ToListAsync());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await link.SelectRelatedAsync((o, c) => new { o.Id, c.Name }).ToListAsync());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await link.ExplainAsync(targetFilter: c => c.Name == "private"));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await link.SelectRelatedAsync((o, c) => new { o.Code, Customer = c }).ToListAsync());
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await link.SelectRelatedAsync((o, c) => c.Name.ToString()).ToListAsync());
    }

    [TestMethod]
    public async Task RelationshipExplainHonoursBothJoinKeyAndFilterPermissions()
    {
        using var fixture = new RelationshipFixture();
        fixture.Add<IOrder>("orders");
        fixture.Add<ICustomer>("customers");
        var policy = new Access { Denied = "Id" };
        fixture.Services.AddKeyedSingleton<IQueryAccessPolicy>("customers", policy);
        fixture.Services.AddRelationship<IOrder, ICustomer, int?>("buyer", "orders", "customers", o => o.CustomerId, c => c.Id);
        await using var db = fixture.Build();
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await link.ExplainAsync());
        policy.Denied = "Region";
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await link.ExplainAsync(targetFilter: x => x.Region == 7));
        await link.ExplainAsync();
    }
}
