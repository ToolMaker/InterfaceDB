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
public sealed partial class RelationshipScopeTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClaimsOnBothSidesLimitPairsExistenceAndEstimates(bool file)
    {
        using var fixture = new RelationshipFixture();
        var policy = new Access();
        AddAccounts(fixture, file);
        fixture.Services.AddKeyedSingleton<IRelationshipAccessPolicy>("accounts", policy);
        await using var db = fixture.Build();
        using var scope = db.CreateScope();
        var link = Accounts(scope);
        var left = db.Repo<IAccount>("left");
        var right = db.Repo<IAccount>("right");
        await left.SaveManyAsync([
            new Account { Owner = "one", Code = 1 }, new Account { Owner = "two", Code = 1 },
            new Account { Owner = "one", Code = 2 }, new Account { Owner = "One", Code = 1 }]);
        await right.SaveManyAsync([
            new Account { Owner = "one", Code = 1 }, new Account { Owner = "two", Code = 1 },
            new Account { Owner = "two", Code = 2 }, new Account { Owner = "One", Code = 2 }]);
        var query = link.JoinAsync();
        var one = await query.SingleAsync();
        Assert.AreEqual("one", one.Source.Owner);
        Assert.AreEqual("one", one.Target.Owner);
        Assert.AreEqual(1, await link.WhereRelatedAsync().CountAsync());
        var plan = await link.ExplainAsync();
        Assert.IsNull(plan.Source.Total);
        Assert.IsNull(plan.Target.Total);
        Assert.AreEqual(file ? null : (int?)2, plan.Source.Candidates);
        Assert.AreEqual(file ? null : (int?)1, plan.Target.Candidates);
        Assert.IsEmpty(await link.JoinAsync(x => x.Owner == "two").ToListAsync());

        policy.Identity = "two";
        var two = await query.SingleAsync();
        Assert.AreEqual("two", two.Source.Owner);
        Assert.AreEqual("two", two.Target.Owner);
        policy.Identity = null;
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await query.ToListAsync());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await link.ExplainAsync());
    }

    [TestMethod]
    public async Task OwnershipIsMandatoryAndPolicyFailuresCannotOpenAnUnrestrictedPath()
    {
        using var fixture = new RelationshipFixture();
        AddAccounts(fixture, false);
        await using (var db = fixture.Build())
        {
            using var scope = db.CreateScope();
            var link = Accounts(scope);
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await link.ExplainAsync());
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await link.WhereRelatedAsync().CountAsync());
        }

        var policy = new Access { Claim = "wrong" };
        fixture.Services.AddKeyedSingleton<IRelationshipAccessPolicy>("accounts", policy);
        await using (var db = fixture.Build())
        {
            using var scope = db.CreateScope();
            var link = Accounts(scope);
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await link.JoinAsync().CountAsync());
            policy.Claim = "tenant";
            policy.Fail = true;
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await link.ExplainAsync());
        }
        Assert.ThrowsExactly<NotSupportedException>(() => fixture.Services
            .AddRelationship<IAccount, ICustomer, int>("mixed", "left", "other", a => a.Code, b => b.Id));
    }

    [TestMethod]
    public async Task IdentityChangeDuringExecutionDeniesBeforeProjectingEvenOnEmptyReads()
    {
        using var fixture = new RelationshipFixture();
        var policy = new Access { ChangeOnEachCall = true };
        AddAccounts(fixture, false);
        fixture.Services.AddKeyedSingleton<IRelationshipAccessPolicy>("accounts", policy);
        await using var db = fixture.Build();
        using var scope = db.CreateScope();
        var link = Accounts(scope);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await link.ExplainAsync());
        await db.Repo<IAccount>("left").SaveAsync(new Account { Code = 1, Owner = "one" });
        await db.Repo<IAccount>("right").SaveAsync(new Account { Code = 1, Owner = "one" });
        var projected = 0;
        var query = link.Source.Join(link.Target, a => a.Code, b => b.Code, (a, b) => ++projected);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await query.SingleAsync());
        Assert.AreEqual(0, projected);
    }

    [TestMethod]
    public async Task AuthorizationPrecedesResolvingUnsupportedRepositoriesAndKeys()
    {
        var services = new ServiceCollection();
        var access = new Access { Identity = null };
        services.AddKeyedScoped<IRelationshipAccessPolicy>("accounts", (_, _) => access);
        services.AddRelationship<IAccount, IAccount, int>("accounts", "left", "right", a => a.Code, b => b.Code);
        await using var db = services.BuildServiceProvider();
        using var scope = db.CreateScope();
        var link = Accounts(scope);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await link.ExplainAsync());
        access.Identity = "one";
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await link.ExplainAsync());
    }

    private static void AddAccounts(RelationshipFixture fixture, bool file)
    {
        fixture.Add<IAccount>("left", file);
        fixture.Add<IAccount>("right", file);
        fixture.Services.AddRelationship<IAccount, IAccount, int>("accounts", "left", "right", a => a.Code, b => b.Code);
    }

    private static IRelationship<IAccount, IAccount, int> Accounts(IServiceScope scope)
        => scope.ServiceProvider.GetRequiredKeyedService<IRelationship<IAccount, IAccount, int>>("accounts");

    private sealed class Access : IRelationshipAccessPolicy
    {
        internal string? Identity { get; set; } = "one";
        internal string Claim { get; set; } = "tenant";
        internal bool ChangeOnEachCall { get; set; }
        internal bool Fail { get; set; }

        public ValueTask<RelationshipAccess?> AuthorizeAsync(RelationshipDefinition relationship, CancellationToken cancellationToken)
        {
            Assert.AreEqual("accounts", relationship.Name);
            Assert.AreEqual("left", relationship.Source);
            Assert.AreEqual("right", relationship.Target);
            if (Fail) throw new InvalidOperationException("Policy unavailable.");
            return new(Identity is null ? null : new RelationshipAccess(
                ChangeOnEachCall ? Guid.NewGuid().ToString("N") : Identity,
                new Dictionary<string, string> { [Claim] = Identity }));
        }
    }

    public interface IScoped
    {
        [StorageAccessClaim("tenant")] string Owner { get; set; }
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface IAccount : IStoredContract<IAccount>, IScoped
    {
        [SearchIndex] int Code { get; set; }
    }

    [MessagePackObject(true)]
    public sealed partial class Account : IAccount
    {
        public string Owner { get; set; } = "";
        public int Code { get; set; }
        [IgnoreMember] public IObjectEnvelope<IAccount>? Envelope { get; private set; }
    }
}
