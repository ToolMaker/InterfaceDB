// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.Serialization;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Relationships;
using Microsoft.Extensions.DependencyInjection;
using Account = InterfaceDB.Development.Tests.Repositories.Relationships.RelationshipScopeTests.Account;
using IAccount = InterfaceDB.Development.Tests.Repositories.Relationships.RelationshipScopeTests.IAccount;
using ITicket = InterfaceDB.Development.Tests.Repositories.Relationships.RelationshipAttributeTests.ITicket;

namespace InterfaceDB.Development.Tests.Repositories.Relationships;

[TestClass]
public sealed partial class RelationshipAttributeValidationTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AttributedLinksKeepPolicyScopedAndApplyClaimsOnBothSides(bool file)
    {
        using var fixture = new RelationshipFixture();
        fixture.Add<IReceipt>("sales", file);
        fixture.Add<IAccount>("accounts");
        await using (var denied = fixture.Build())
        {
            denied.ValidateStorageRelationships();
            await using var scope = denied.CreateAsyncScope();
            var link = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<IReceipt, IAccount, int>>("receipt");
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await link.ExplainAsync());
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await link.JoinAsync().CountAsync());
        }

        fixture.Services.AddScoped<Grant>();
        fixture.Services.AddKeyedScoped<IRelationshipAccessPolicy>("receipt", (sp, _) => sp.GetRequiredService<Grant>());
        await using var db = fixture.Build();
        await db.Repo<IReceipt>("sales").SaveManyAsync([
            new Receipt { AccountId = 5, Owner = "A" }, new Receipt { AccountId = 5, Owner = "B" }]);
        await db.Repo<IAccount>("accounts").SaveManyAsync([
            new Account { Code = 5, Owner = "B" }, new Account { Code = 5, Owner = "A" }]);
        foreach (var tenant in new[] { "A", "B" })
        {
            await using var scope = db.CreateAsyncScope();
            var grant = scope.ServiceProvider.GetRequiredService<Grant>();
            Assert.IsNull(grant.Tenant);
            grant.Tenant = tenant;
            var link = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<IReceipt, IAccount, int>>("receipt");
            var pair = await link.JoinAsync().SingleAsync();
            Assert.AreEqual(tenant, pair.Source.Owner);
            Assert.AreEqual(tenant, pair.Target.Owner);
            Assert.IsNull((await link.ExplainAsync()).Target.Total);
            grant.Tenant = null;
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await link.WhereRelatedAsync().CountAsync());
        }
    }

    [TestMethod]
    public void BadKeysAreRejectedBeforePublishingAnyRelationship()
    {
        using var fixture = new RelationshipFixture();
        Assert.ThrowsExactly<NotSupportedException>(() => fixture.Add<ISecret>("secret"));
        Assert.ThrowsExactly<NotSupportedException>(() => fixture.Add<IExcluded>("excluded"));
        Assert.ThrowsExactly<NotSupportedException>(() => fixture.Add<IRestrictedTarget>("restricted"));
        Assert.ThrowsExactly<NotSupportedException>(() => fixture.Add<IWideKey>("wide"));
        Assert.ThrowsExactly<NotSupportedException>(() => fixture.Add<IUnscoped>("unscoped"));
        Assert.ThrowsExactly<ArgumentException>(() => fixture.Add<IBadPath>("bad"));
        Assert.ThrowsExactly<ArgumentException>(() => fixture.Add<INotAContract>("shape"));
        Assert.ThrowsExactly<ArgumentException>(() => fixture.Add<IDuplicate>("duplicate", true));
        Assert.ThrowsExactly<ArgumentException>(() => fixture.Add<IInvalidName>("blank"));
        Assert.IsEmpty(fixture.Services);
    }

    [TestMethod]
    public void CollidingNamesOnUnrelatedSourcesNeverOverrideARegistration()
    {
        using var fixture = new RelationshipFixture();
        fixture.Add<ITicket>("tickets");
        Assert.ThrowsExactly<ArgumentException>(() =>
            fixture.Services.AddRelationship<IOrder, ICustomer, int?>("CustomerId", "orders", "people",
                o => o.CustomerId, c => c.Id));
        Assert.ThrowsExactly<ArgumentException>(() => fixture.Add<IAnotherTicket>("others"));
        Assert.HasCount(1, fixture.Services.Where(s => s.ServiceType == typeof(RelationshipDefinition)).ToArray());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DoesNotGuessBetweenAnIndependentStoreAndAComposedRepository(bool localFirst)
    {
        using var fixture = new RelationshipFixture();
        if (localFirst) fixture.Add<ICustomer>("private");
        fixture.Add<ITicket>("tickets");
        RelationshipRegistration.AddStore<ICustomer>(fixture.Services, "managed", local: false);
        fixture.Services.AddKeyedSingleton<IRepository<ICustomer>>("managed", (_, _) =>
            throw new AssertFailedException("Discovery must never construct a composed repository."));
        if (!localFirst) fixture.Add<ICustomer>("private");
        await using var db = fixture.Build();
        StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(db.ValidateStorageRelationships).Message,
            "AddRelationship");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReplacingPublicMetadataDoesNotRedirectARegisteredQuery(bool manual)
    {
        using var fixture = new RelationshipFixture();
        fixture.Add<ITicket>("tickets");
        fixture.Add<ICustomer>("people");
        if (manual)
            fixture.Services.AddRelationship<ITicket, ICustomer, int>(
                "CustomerId", "tickets", "people", s => s.CustomerId, c => c.Id);
        fixture.Services.AddKeyedSingleton("CustomerId", new RelationshipDefinition(
            "forged", "other", typeof(ITicket), "CustomerId", "other", typeof(ICustomer), "Id", typeof(int)));
        await using var db = fixture.Build();
        using var scope = db.CreateScope();
        var actual = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<ITicket, ICustomer, int>>("CustomerId");
        Assert.AreEqual("tickets", actual.Definition.Source);
        Assert.AreEqual("people", actual.Definition.Target);
        Assert.AreEqual("CustomerId", actual.Definition.Name);
    }

    [TestMethod]
    public async Task AutomaticSelfLinkRequiresTwoExplicitRegistrations()
    {
        using var fixture = new RelationshipFixture();
        fixture.Add<INode>("left");
        await using var invalid = fixture.Build();
        Assert.ThrowsExactly<InvalidOperationException>(invalid.ValidateStorageRelationships);
        fixture.Add<INode>("right");
        fixture.Services.AddRelationship<INode, INode, int>("ParentId", "left", "right", n => n.ParentId, n => n.Id);
        await using var valid = fixture.Build();
        valid.ValidateStorageRelationships();
        Assert.AreEqual("right", valid.GetRequiredKeyedService<RelationshipDefinition>("ParentId").Target);
    }

    private sealed class Grant : IRelationshipAccessPolicy
    {
        public string? Tenant { get; set; }

        public ValueTask<RelationshipAccess?> AuthorizeAsync(RelationshipDefinition relationship, CancellationToken token)
        {
            Assert.AreEqual("receipt", relationship.Name);
            Assert.AreEqual("sales", relationship.Source);
            Assert.AreEqual("accounts", relationship.Target);
            return new(Tenant is null ? null : new RelationshipAccess(Tenant, new Dictionary<string, string> { ["tenant"] = Tenant }));
        }
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface IReceipt : IStoredContract<IReceipt>
    {
        [StorageAccessClaim("tenant")] string Owner { get; set; }
        [StorageRelationship(typeof(IAccount), nameof(IAccount.Code), Name = "receipt")] int AccountId { get; set; }
    }

    public sealed partial class Receipt : IReceipt
    {
        public string Owner { get; set; } = "";
        public int AccountId { get; set; }
        [IgnoreDataMember] public IObjectEnvelope<IReceipt>? Envelope { get; private set; }
    }

    [StorageScope]
    public interface ISecret : IStoredContract<ISecret>
    {
        [EncryptedStorageField, StorageRelationship(typeof(ICustomer), nameof(ICustomer.Name))]
        string Name { get; }
    }

    [StorageScope]
    public interface IExcluded : IStoredContract<IExcluded>
    {
        [NotSearchIndexed, StorageRelationship(nameof(ICustomer.Id))] ICustomer Linked { get; }
    }

    [StorageScope]
    public interface IRestrictedTarget : IStoredContract<IRestrictedTarget>
    {
        [StorageRelationship(typeof(ISecret), nameof(ISecret.Name))] string Key { get; }
    }

    [StorageScope]
    public interface IWideKey : IStoredContract<IWideKey>
    {
        [StorageRelationship(typeof(ICustomer), nameof(ICustomer.Id))] long Key { get; }
    }

    [StorageScope]
    public interface IUnscoped : IStoredContract<IUnscoped>
    {
        [StorageRelationship(typeof(IAccount), nameof(IAccount.Code))] int Key { get; }
    }

    [StorageScope]
    public interface IBadPath : IStoredContract<IBadPath>
    {
        [StorageRelationship(typeof(ICustomer), "Missing")] int Key { get; }
    }

    [StorageScope]
    public interface INotAContract : IStoredContract<INotAContract>
    {
        [StorageRelationship(nameof(ICustomer.Id))] int Key { get; }
    }

    [StorageScope]
    public interface IDuplicate : IStoredContract<IDuplicate>
    {
        [StorageRelationship(typeof(ICustomer), nameof(ICustomer.Id), Name = "buyer")] int Key { get; }
        [StorageRelationship(nameof(ICustomer.Id), Name = " buyer ")] ICustomer Snapshot { get; }
    }

    [StorageScope]
    public interface IInvalidName : IStoredContract<IInvalidName>
    {
        [StorageRelationship(nameof(ICustomer.Id), Name = " ")] ICustomer Snapshot { get; }
    }

    [StorageScope]
    public interface IAnotherTicket : IStoredContract<IAnotherTicket>
    {
        [StorageRelationship(typeof(ICustomer), nameof(ICustomer.Id))] int CustomerId { get; }
    }

    [StorageScope]
    public interface INode : IStoredContract<INode>
    {
        int Id { get; }
        [StorageRelationship(typeof(INode), nameof(Id))] int ParentId { get; }
    }
}
