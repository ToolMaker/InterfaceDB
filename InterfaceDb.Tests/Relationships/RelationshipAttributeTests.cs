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

namespace InterfaceDB.Development.Tests.Repositories.Relationships;

[TestClass]
public sealed partial class RelationshipAttributeTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task RegistersBothShapesInEitherOrderAndTracksOnlyCommittedChanges(bool sourceFirst, bool file)
    {
        using var fixture = new RelationshipFixture();
        if (sourceFirst) fixture.Add<ISale>("sales", file);
        fixture.Add<ICustomer>("people", !sourceFirst && file);
        if (!sourceFirst) fixture.Add<ISale>("sales", file);
        fixture.Services.AddScoped<Report>();

        await using var db = fixture.Build();
        await using var scope = db.CreateAsyncScope();
        var sales = db.Repo<ISale>("sales");
        var people = db.Repo<ICustomer>("people");
        var report = scope.ServiceProvider.GetRequiredService<Report>();
        var scalar = report.Buyer;
        var embedded = report.Snapshot;
        Assert.AreEqual(new RelationshipDefinition("BuyerId", "sales", typeof(ISale), "BuyerId",
            "people", typeof(ICustomer), "Id", typeof(int?)), scalar.Definition);
        Assert.AreEqual(new RelationshipDefinition("at-purchase", "sales", typeof(ISale), "Original.Id",
            "people", typeof(ICustomer), "Id", typeof(int)), embedded.Definition);
        Assert.AreSame(scalar.Definition, db.GetRequiredKeyedService<RelationshipDefinition>("BuyerId"));

        var sale = await sales.SaveAsync(new Sale { BuyerId = 7, Original = new Customer { Id = 42, Name = "Then" } });
        await sales.SaveAsync(new Sale());
        Assert.IsEmpty(await scalar.JoinAsync().ToListAsync());
        var buyer = await people.SaveAsync(new Customer { Id = 7, Name = "Buyer" });
        await people.SaveAsync(new Customer { Id = 42, Name = "Today" });
        var query = from s in scalar.Source
                    join c in scalar.Target on s.BuyerId equals (int?)c.Id
                    select c.Name;
        Assert.AreEqual("Buyer", await query.SingleAsync());
        var pair = await embedded.JoinAsync().SingleAsync();
        Assert.AreEqual("Then", pair.Source.Original!.Name);
        Assert.AreEqual("Today", pair.Target.Name);
        var plan = await embedded.ExplainAsync();
        Assert.AreEqual(file ? RelationshipKeyAccess.FileSnapshot : RelationshipKeyAccess.InMemoryIndex, plan.Source.Access);
        Assert.AreEqual(!sourceFirst && file ? RelationshipKeyAccess.FileSnapshot : RelationshipKeyAccess.ExistingIndex, plan.Target.Access);

        sale.BuyerId = 42;
        Assert.AreEqual("Buyer", await query.SingleAsync());
        await sales.SaveAsync(sale);
        Assert.AreEqual("Today", await query.SingleAsync());
        await people.DeleteAsync(buyer);
        Assert.AreEqual(1, await scalar.WhereRelatedAsync().CountAsync());
        await people.DeleteAsync(pair.Target);
        Assert.IsEmpty(await embedded.JoinAsync().ToListAsync());
        Assert.AreEqual(2, await sales.QueryManyAsync(_ => true).CountAsync());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ExplicitSelectionAndItsPolicyWinWithoutCreatingABackDoor(bool manualFirst)
    {
        using var fixture = new RelationshipFixture();
        void Select() => fixture.Services.AddRelationship<ITicket, ICustomer, int>(
            "owner", "tickets", "private", s => s.CustomerId, c => c.Id, new() { RequireAccessPolicy = true });
        if (manualFirst) Select();
        fixture.Add<ICustomer>("public");
        fixture.Add<ITicket>("tickets");
        fixture.Add<ICustomer>("private");
        if (!manualFirst) Select();
        await using var db = fixture.Build();
        db.ValidateStorageRelationships();
        using var scope = db.CreateScope();
        Assert.IsNull(scope.ServiceProvider.GetKeyedService<IRelationship<ITicket, ICustomer, int>>("CustomerId"));
        Assert.IsNull(db.GetKeyedService<RelationshipDefinition>("CustomerId"));
        Assert.AreEqual("private", db.GetRequiredKeyedService<RelationshipDefinition>("owner").Target);
        Assert.ThrowsExactly<UnauthorizedAccessException>(() =>
            scope.ServiceProvider.GetRequiredKeyedService<IRelationship<ITicket, ICustomer, int>>("owner"));
        Assert.ThrowsExactly<ArgumentException>(Select);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ExplicitMappingCanReplaceTheSelectorWithoutTouchingOtherAttributedLinks(bool manualFirst)
    {
        using var fixture = new RelationshipFixture();
        void Select() => fixture.Services.AddRelationship<ISale, ICustomer, int?>(
            "BuyerId", "sales", "people", s => s.BuyerId, c => c.Region);
        if (manualFirst) Select();
        fixture.Add<ISale>("sales");
        fixture.Add<ICustomer>("people");
        if (!manualFirst) Select();
        await using var db = fixture.Build();
        await using var scope = db.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var scalar = sp.GetKeyedServices<IRelationship<ISale, ICustomer, int?>>("BuyerId").Single();
        var embedded = sp.GetRequiredKeyedService<IRelationship<ISale, ICustomer, int>>("at-purchase");
        Assert.AreEqual("Region", scalar.Definition.TargetPath);
        await db.Repo<ISale>("sales").SaveAsync(new Sale { BuyerId = 8, Original = new Customer { Id = 7 } });
        await db.Repo<ICustomer>("people").SaveAsync(new Customer { Id = 7, Region = 8 });
        Assert.AreEqual(7, (await scalar.JoinAsync().SingleAsync()).Target.Id);
        Assert.AreEqual(7, (await embedded.JoinAsync().SingleAsync()).Target.Id);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(false, true)]
    public async Task AmbiguityRequiresExplicitSelectionAndExistingProvidersKeepTheirBindings(bool source, bool file)
    {
        using var fixture = new RelationshipFixture();
        fixture.Add<ITicket>("tickets", file);
        fixture.Add<ICustomer>("people", file);
        await using var original = fixture.Build();
        if (source) fixture.Add<ITicket>("other", file);
        else fixture.Add<ICustomer>("other", file);

        await using var ambiguous = fixture.Build();
        var error = Assert.ThrowsExactly<InvalidOperationException>(() => ambiguous.Repo<ITicket>("tickets"));
        StringAssert.Contains(error.Message, "AddRelationship");
        Assert.ThrowsExactly<InvalidOperationException>(ambiguous.ValidateStorageRelationships);
        using var scope = ambiguous.CreateScope();
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredKeyedService<IRelationship<ITicket, ICustomer, int>>("CustomerId"));

        fixture.Services.AddRelationship<ITicket, ICustomer, int>("CustomerId", source ? "other" : "tickets",
            source ? "people" : "other", s => s.CustomerId, c => c.Id);
        await using var selected = fixture.Build();
        selected.ValidateStorageRelationships();
        var current = selected.GetRequiredKeyedService<RelationshipDefinition>("CustomerId");
        Assert.AreEqual("other", source ? current.Source : current.Target);
        original.ValidateStorageRelationships();
        var prior = original.GetRequiredKeyedService<RelationshipDefinition>("CustomerId");
        Assert.AreEqual("tickets", prior.Source);
        Assert.AreEqual("people", prior.Target);
        Assert.ThrowsExactly<InvalidOperationException>(ambiguous.ValidateStorageRelationships);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ConflictingExplicitNameAndSelectorsCannotSilentlyRemoveTwoLinks(bool manualFirst)
    {
        using var fixture = new RelationshipFixture();
        void Select() => fixture.Services.AddRelationship<ISale, ICustomer, int>(
            "BuyerId", "sales", "people", s => s.Original!.Id, c => c.Id);
        if (manualFirst)
        {
            Select();
            Assert.ThrowsExactly<ArgumentException>(() => fixture.Add<ISale>("sales"));
        }
        else
        {
            fixture.Add<ISale>("sales");
            Assert.ThrowsExactly<ArgumentException>(Select);
            Assert.HasCount(2, fixture.Services.Where(d => d.ServiceType == typeof(RelationshipDefinition)).ToArray());
        }
    }

    [TestMethod]
    public async Task StandaloneStoreDoesNotCreateATargetAndLinkValidationFailsClearly()
    {
        using var fixture = new RelationshipFixture();
        fixture.Add<ITicket>("tickets");
        await using var db = fixture.Build();
        Assert.IsNotNull(db.Repo<ITicket>("tickets"));
        Assert.IsNull(db.GetService<IRepository<ICustomer>>());
        var error = Assert.ThrowsExactly<InvalidOperationException>(db.ValidateStorageRelationships);
        StringAssert.Contains(error.Message, nameof(ICustomer));
        using var scope = db.CreateScope();
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredKeyedService<IRelationship<ITicket, ICustomer, int>>("CustomerId"));
    }

    [TestMethod]
    public void DiscoveryIncludesDeclaredScalarLinksWithoutGuessingFromPropertyNames()
    {
        var ticket = RelationshipDiscovery.Between<ITicket, ICustomer>().Single();
        Assert.AreEqual(nameof(ITicket.CustomerId), ticket.Property);
        Assert.IsFalse(ticket.Ambiguous);
        Assert.IsEmpty(RelationshipDiscovery.Between<IOrder, ICustomer>());
    }

    [TestMethod]
    public async Task UnmarkedReferencesAreStillHintsOnly()
    {
        using var fixture = new RelationshipFixture();
        fixture.Add<IInvoice>("invoices");
        fixture.Add<IOrder>("orders");
        fixture.Add<ICustomer>("people");
        await using var db = fixture.Build();
        db.ValidateStorageRelationships();
        Assert.IsEmpty(db.GetKeyedServices<RelationshipDefinition>(KeyedService.AnyKey));
        Assert.IsNull(db.GetService<IRelationshipPlanner>());
    }

    private sealed class Report(
        [FromKeyedServices(nameof(ISale.BuyerId))] IRelationship<ISale, ICustomer, int?> buyer,
        [FromKeyedServices("at-purchase")] IRelationship<ISale, ICustomer, int> snapshot)
    {
        public IRelationship<ISale, ICustomer, int?> Buyer => buyer;
        public IRelationship<ISale, ICustomer, int> Snapshot => snapshot;
    }

    public interface IBuyer
    {
        [StorageRelationship(typeof(ICustomer), nameof(ICustomer.Id))]
        int? BuyerId { get; set; }
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface ISale : IStoredContract<ISale>, IBuyer
    {
        [StorageRelationship(nameof(ICustomer.Id), Name = "at-purchase")]
        ICustomer? Original { get; set; }
    }

    public sealed partial class Sale : ISale
    {
        public int? BuyerId { get; set; }
        public ICustomer? Original { get; set; }
        [IgnoreDataMember] public IObjectEnvelope<ISale>? Envelope { get; private set; }
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface ITicket : IStoredContract<ITicket>
    {
        [StorageRelationship(typeof(ICustomer), nameof(ICustomer.Id))]
        int CustomerId { get; set; }
    }
}
