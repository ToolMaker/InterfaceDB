// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Claims;
using InterfaceDB.Contracts;
using InterfaceDB.Tools.Designer.Workspace;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Tools.Designer;

[StorageAccess(StorageAccessMode.Membership, "Team")]
public interface ITeam : IStoredContract<ITeam>
{
    string Label { get; }
}

[EncryptedStorage]
public interface IWholeRecord : IStoredContract<IWholeRecord>
{
    string Value { get; }
}

public interface IOwned : IStoredContract<IOwned>
{
    [StorageAccessClaim("owner")] string User { get; }
}

[TestClass]
public sealed class StudioAccessTests
{
    [TestMethod]
    public void Configuration_RequiresOneExplicitEntryRule()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new StudioAccessPolicy(new()));
        Assert.ThrowsExactly<ArgumentException>(() => new StudioAccessPolicy(new() { RequiredClaim = "admin" }));
        Assert.ThrowsExactly<ArgumentException>(() => new StudioAccessPolicy(new()
            { RequiredClaim = "studio", RequiredValue = "yes", RequiredRole = "designer" }));
        Assert.ThrowsExactly<ArgumentException>(() => new StudioAccessPolicy(new()
            { RequiredRole = "designer", KeycloakClientId = "console", KeycloakRealmRoles = true }));
    }

    [TestMethod]
    public void Access_RequiresAuthenticatedStableIdentity_AndExactValues()
    {
        var policy = new StudioAccessPolicy(new() { RequiredRole = "designer" });
        Assert.IsFalse(policy.CanOpen(Fixture.Identity("alice", seconds: -1)));
        Assert.IsFalse(policy.CanOpen(Fixture.Identity("alice", role: "Designer")));
        Assert.IsTrue(policy.CanOpen(Fixture.Identity("alice")));
        Assert.IsFalse(policy.CanOpen(new(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, "designer")], "login")), DateTimeOffset.UtcNow.AddSeconds(30), Fixture.Issuer)));
        Assert.IsFalse(policy.CanOpen(new(new ClaimsPrincipal(new ClaimsIdentity()), DateTimeOffset.UtcNow.AddHours(1), "a")));
        var claim = new StudioAccessPolicy(new() { RequiredClaim = "application", RequiredValue = "view", DataRole = "read" });
        var design = Fixture.Identity("alice", claims: [new Claim("application", "view")]);
        Assert.IsTrue(claim.CanOpen(design));
        Assert.IsFalse(claim.CanRead(design));
        Assert.IsFalse(claim.CanOpen(Fixture.Identity("alice", claims: [new Claim("application", "views")])));
        Assert.IsTrue(claim.CanRead(Fixture.Identity("alice", role: "read", claims: [new Claim("application", "view")])));
    }

    [TestMethod]
    public void RealmRoles_RejectMalformedDuplicateOrWrongRoleSources()
    {
        var policy = new StudioAccessPolicy(new() { RequiredRole = "designer", KeycloakRealmRoles = true });
        var valid = new Claim("realm_access", """{"roles":["designer","reader"]}""");
        Assert.IsTrue(policy.CanOpen(Fixture.Identity("alice", claims: [valid])));
        Assert.IsFalse(policy.CanOpen(Fixture.Identity("alice", claims: [valid, valid])));
        Assert.IsFalse(policy.CanOpen(Fixture.Identity("alice")));
        foreach (var roles in new[] { """{"roles":["designer",1]}""", """{"roles":["designer"],"roles":[]}""", "{", "null" })
            Assert.IsFalse(policy.CanOpen(Fixture.Identity("alice", claims: [new Claim("realm_access", roles)])));
    }

    [TestMethod]
    public async Task DesignAndData_AreLimitedToAuthorizedBindings_ForEveryRegistrationOfAnInterface()
    {
        var repo = ReadProbe<IExample>.From(new Example("reader"));
        await using var services = new ServiceCollection().AddInterfaceDbStudio(new() { RequiredRole = "designer" })
            .AddStudioRepository<IExample>(new("visible") { Fields = ["Name", "Secret"] }, (_, _) =>
                StudioRepository<IExample>.ForUser(repo, new(Fixture.Issuer, "alice")))
            .AddStudioRepository<IExample>(new("other"), (_, _) =>
                StudioRepository<IExample>.ForUser(repo, new(Fixture.Issuer, "bob")))
            .AddStudioRepository<IExample>(new("wrong-mode"), (_, _) =>
                StudioRepository<IExample>.Shared(repo, Fixture.Issuer))
            .AddStudioRepository<IExample>(new("unavailable"), (_, _) => null)
            .AddStudioRepository<ITeam>(new("colleagues"), (_, _) =>
                StudioRepository<ITeam>.ForMembership(ReadProbe<ITeam>.From(), Fixture.Issuer, "Team", "finance"))
            .BuildServiceProvider(true);
        await using var scope = services.CreateAsyncScope();
        var host = scope.ServiceProvider.GetRequiredService<IStudioHost>();
        var alice = Fixture.Identity("alice");
        Assert.AreEqual("visible", host.GetCatalogue(alice).Contracts.Single().Alias);
        Assert.IsEmpty(host.GetCatalogue(Fixture.Identity("alice", issuer: "other")).Contracts);
        var member = Fixture.Identity("alice", memberships: new Dictionary<string, IReadOnlyCollection<string>> { ["Team"] = ["finance"] });
        Assert.AreEqual(2, host.GetCatalogue(member).Contracts.Length);
        var bob = Fixture.Identity("bob");
        Assert.IsFalse(host.GetCatalogue(bob).Contracts.Single().CanRead);
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => host.GetCatalogue(Fixture.Identity("alice", "customer")));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => host.ReadPageAsync(bob, "other", 0).AsTask());
        foreach (var key in new[] { "other", "unavailable", "wrong-mode", "colleagues", "UNKNOWN", "VISIBLE", "page/visible" })
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => host.ReadPageAsync(alice, key, 0).AsTask());
        Assert.AreEqual(0, ((ReadProbe<IExample>)repo).Enumerated);
        var page = await host.ReadPageAsync(alice, "visible", 0);
        Assert.AreEqual("reader", page.Rows[0].Cells[0].Value);
        Assert.AreEqual("Encrypted", page.Rows[0].Cells[1].Value);
    }

    [TestMethod]
    public async Task ProtectedWholeRecordsAndClaimFields_RemainDesignOnly()
    {
        var full = ReadProbe<IWholeRecord>.From();
        var claims = ReadProbe<IOwned>.From();
        await using var provider = new ServiceCollection().AddInterfaceDbStudio(new() { RequiredRole = "designer" })
            .AddStudioRepository<IWholeRecord>(new("full") { Fields = ["Value"] }, (_, _) =>
                StudioRepository<IWholeRecord>.ForUser(full, new(Fixture.Issuer, "alice")))
            .AddStudioRepository<IOwned>(new("claims") { Fields = ["User"] }, (_, _) =>
                StudioRepository<IOwned>.ForUser(claims, new(Fixture.Issuer, "alice"))).BuildServiceProvider(true);
        await using var scope = provider.CreateAsyncScope();
        var host = scope.ServiceProvider.GetRequiredService<IStudioHost>();
        var alice = Fixture.Identity("alice");
        var catalogue = host.GetCatalogue(alice);
        Assert.AreEqual(2, catalogue.Contracts.Length);
        foreach (var contract in catalogue.Contracts)
        {
            Assert.IsFalse(contract.CanRead);
            Assert.IsFalse(contract.Fields.Single().Visible);
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => host.ReadPageAsync(alice, contract.Alias, 0).AsTask());
        }
    }

    [TestMethod]
    public async Task AChangedBindingOrCancelledReadCannotPublishAnOldPage()
    {
        var owner = true;
        var repo = ReadProbe<IExample>.From(new Example("private"));
        var probe = (ReadProbe<IExample>)repo;
        await using var services = new ServiceCollection().AddInterfaceDbStudio(new() { RequiredRole = "designer" })
            .AddStudioRepository<IExample>(new("example") { Fields = ["Name"] },
                (_, _) => owner ? StudioRepository<IExample>.ForUser(repo, new(Fixture.Issuer, "alice")) : null)
            .BuildServiceProvider(true);
        await using var scope = services.CreateAsyncScope();
        var host = scope.ServiceProvider.GetRequiredService<IStudioHost>();
        var alice = Fixture.Identity("alice");
        probe.OnRead = () => owner = false;
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => host.ReadPageAsync(alice, "example", 0).AsTask());
        owner = true;
        using var cancellation = new CancellationTokenSource();
        probe.OnRead = cancellation.Cancel;
        await Assert.ThrowsAsync<OperationCanceledException>(() => host.ReadPageAsync(alice, "example", 0, cancellation.Token).AsTask());
    }
}
