// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Development.Samples.Designer;
using InterfaceDB.Tools.Designer.Workspace;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Tools.Designer;

[TestClass]
public sealed class StudioLayerRegistrationTests
{
    public interface IParent : IStoredContract<IParent>
    {
        string Secret { get; }
        IProtected Child { get; }
    }

    private sealed class Parent : IParent
    {
        public string Secret => "visible on parent";
        public IProtected Child { get; } = new Example("child");
        public IObjectEnvelope<IParent>? Envelope => throw new AssertFailedException("Envelope accessed.");
    }

    [TestMethod]
    public async Task NestedProjection_UsesItsOwnEncryptionRules_ForSameNamedFields()
    {
        var store = StudioRepository<IParent>.ForUser(ReadProbe<IParent>.From(new Parent()), new(Fixture.Issuer, "alice"));
        await using var provider = new ServiceCollection()
            .AddInterfaceDbStudio(new() { RequiredRole = "designer" })
            .AddStudioRepository<IParent>(new("parent") { Fields = ["Secret", "Child.Secret"] }, (_, _) => store)
            .BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        var host = scope.ServiceProvider.GetRequiredService<IStudioHost>();
        var row = (await host.ReadPageAsync(Fixture.Identity("alice"), "parent", 0)).Rows.Single();
        Assert.AreEqual("visible on parent", row.Cells.Single(c => c.Name == "Secret").Value);
        Assert.AreEqual("Encrypted", row.Cells.Single(c => c.Name == "Child").Members!.Single().Value);
    }

    private sealed class Session
    {
        public StudioRepository<IOrder>? Current { get; set; }
    }

    private static StudioRepository<IOrder> Orders(string owner, decimal total) =>
        StudioRepository<IOrder>.ForUser(ReadProbe<IOrder>.From(
            new Order { Number = 42, Status = "Paid", Currency = "ZAR", Total = total }), new(Fixture.Issuer, owner));

    [TestMethod]
    public async Task SameContract_DifferentAliases_KeepFieldOrderAndSeparatePermissionsAcrossScopes()
    {
        var generation = Guid.NewGuid();
        string[] dimensions = ["Status", "Currency", "Number"];
        string[] measures = ["Total", "ProductId"];
        var archive = Orders("alice", 7m);
        var services = new ServiceCollection()
            .AddInterfaceDbStudio(new() { RequiredRole = "designer" })
            .AddScoped<Session>()
            .AddStudioRepository<IOrder>(new("orders")
            {
                RepositoryKey = "current",
                Fields = ["Number", "Currency", "Status", "ProductId", "Total", "Notes"],
                Layers = new() { Dimensions = dimensions, Measures = measures, AllowReportCache = true, SnapshotId = _ => generation }
            }, (sp, _) => sp.GetRequiredService<Session>().Current)
            .AddStudioRepository<IOrder>(new("archive")
            {
                RepositoryKey = "history", Fields = ["Currency", "Number"],
                Layers = new() { Dimensions = ["Currency"], Measures = ["Number"], SnapshotId = _ => generation }
            }, (_, _) => archive);

        dimensions[0] = "Notes";
        measures[0] = "Number";
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();
        var alice = Fixture.Identity("alice");
        var bob = Fixture.Identity("bob");
        var session = first.ServiceProvider.GetRequiredService<Session>();
        session.Current = Orders("alice", 25m);
        second.ServiceProvider.GetRequiredService<Session>().Current = Orders("bob", 33m);
        var a = first.ServiceProvider.GetRequiredService<IStudioLayerHost>();
        var b = second.ServiceProvider.GetRequiredService<IStudioLayerHost>();
        var current = a.DescribeLayers(alice).Single(l => l.Alias == "orders");
        CollectionAssert.AreEqual(new[] { "Status", "Currency", "Number" }, current.Dimensions);
        CollectionAssert.AreEqual(new[] { "Total", "ProductId" }, current.Measures);
        current.Dimensions[0] = "Notes";
        current.Measures[0] = "Number";
        var other = b.DescribeLayers(bob).Single();
        Assert.AreEqual("orders", other.Alias);
        Assert.AreEqual("Status", other.Dimensions[0]);
        Assert.AreEqual("Total", other.Measures[0]);
        Assert.AreEqual("Currency", a.DescribeLayers(alice).Single(l => l.Alias == "archive").Dimensions.Single());

        var byStatus = new GroupQuery("Status", GroupOperation.Sum, "Total");
        var reports = await Task.WhenAll(
            a.ReadReportAsync(alice, "orders", byStatus, CacheRead.ReadThrough).AsTask(),
            b.ReadReportAsync(bob, "orders", byStatus, CacheRead.ReadThrough).AsTask(),
            a.ReadReportAsync(alice, "archive", new("Currency", GroupOperation.Sum, "Number"), CacheRead.Bypass).AsTask());
        Assert.AreEqual(25m, reports[0].Result!.Total);
        Assert.AreEqual(33m, reports[1].Result!.Total);
        Assert.AreEqual(42m, reports[2].Result!.Total);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
            a.ReadReportAsync(alice, "archive", byStatus, CacheRead.Bypass).AsTask());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
            a.ReadReportAsync(alice, "orders", new("Notes", GroupOperation.Count), CacheRead.Bypass).AsTask());
        session.Current = null;
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
            a.ReadReportAsync(alice, "orders", byStatus, CacheRead.CacheOnly).AsTask());
        Assert.AreEqual(33m, (await b.ReadReportAsync(bob, "orders", byStatus, CacheRead.CacheOnly)).Result!.Total);
    }

    [TestMethod]
    public void DifferentContracts_CanReuseRepositoryKey_WithDistinctCaseSensitiveAliases()
    {
        var orders = Orders("alice", 10m);
        var example = StudioRepository<IExample>.ForUser(ReadProbe<IExample>.From(), new(Fixture.Issuer, "alice"));
        using var provider = new ServiceCollection()
            .AddInterfaceDbStudio(new() { RequiredRole = "designer" })
            .AddStudioRepository<IOrder>(new("Store") { RepositoryKey = "primary" }, (_, _) => orders)
            .AddStudioRepository<IExample>(new("store") { RepositoryKey = "primary" }, (_, _) => example)
            .BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var host = scope.ServiceProvider.GetRequiredService<IStudioHost>();
        var contracts = host.GetCatalogue(Fixture.Identity("alice")).Contracts;
        CollectionAssert.AreEqual(new[] { "Store", "store" }, contracts.Select(c => c.Alias).ToArray());
    }

    [TestMethod]
    [DataRow("orders", "history")]
    [DataRow("archive", "current")]
    public void SameContract_DuplicateAliasOrRepositoryKey_IsRejected(string alias, string key)
    {
        using var provider = new ServiceCollection()
            .AddInterfaceDbStudio(new() { RequiredRole = "designer" })
            .AddStudioRepository<IOrder>(new("orders") { RepositoryKey = "current" }, (_, _) => null)
            .AddStudioRepository<IOrder>(new(alias) { RepositoryKey = key }, (_, _) => null)
            .BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        Assert.ThrowsExactly<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<IStudioHost>());
    }
}
