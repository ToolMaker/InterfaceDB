using Idb.Diagnostics;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.PubSub;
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
public sealed class RelationshipIntegrationTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EncryptedMixedProvidersRespectIndependentKeysAndReopen(bool file)
    {
        using var fixture = new RelationshipFixture();
        fixture.Services.AddInterfaceDbAesGcmEncryption("orders", new Key());
        fixture.Services.AddInterfaceDbAesGcmEncryption("customers", new Key());
        fixture.Add<IOrder>("orders", file);
        fixture.Add<ICustomer>("customers", !file);
        fixture.Services.AddRelationship<IOrder, ICustomer, int?>("buyer", "orders", "customers", o => o.CustomerId, c => c.Id);
        await using (var first = fixture.Build())
        {
            await first.Repo<IOrder>("orders").SaveAsync(new Order { Id = 10, CustomerId = 1 });
            await first.Repo<ICustomer>("customers").SaveAsync(new Customer { Id = 1, Name = "Encrypted" });
        }
        await using var second = fixture.Build();
        using var scope = second.CreateScope();
        var row = await scope.Buyer().JoinAsync(o => o.Id == 10).SingleAsync();
        Assert.AreEqual("Encrypted", row.Target.Name);
        Assert.AreEqual(10, row.Source.Id);
        Assert.IsTrue(row.Target.Envelope!.RevisionTimestampUtcMicroseconds > 0);
        row.Target.Name = "Edited";
        Assert.AreEqual("Encrypted", (await scope.Buyer().JoinAsync().SingleAsync()).Target.Name);
        await second.Repo<ICustomer>("customers").SaveAsync(row.Target);
        Assert.AreEqual("Edited", (await scope.Buyer().JoinAsync().SingleAsync()).Target.Name);
    }

    [TestMethod]
    public async Task LostIndexFallsBackAndPrivateIndexTracksDirectSavesWithoutNotifications()
    {
        using var fixture = new RelationshipFixture();
        await using var db = fixture.Orders();
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        await db.Repo<IOrder>("orders").SaveAsync(new Order { Id = 1, CustomerId = 5 });
        var customers = db.Repo<ICustomer>("customers");
        var customer = await customers.SaveAsync(new Customer { Id = 4 });
        Assert.IsEmpty(await link.JoinAsync().ToListAsync());
        var manager = db.GetRequiredKeyedService<IIndexManager<ICustomer>>("customers");
        var subscription = (IContractSubscription)manager.GetType().GetField("_storedSubscription",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(manager)!;
        subscription.Dispose();
        Assert.AreEqual(RelationshipKeyAccess.InMemoryIndex, (await link.ExplainAsync()).Target.Access);
        customer.Id = 5;
        var envelopes = db.GetRequiredKeyedService<IEnvelopeRepository<ICustomer>>("customers");
        customer = await envelopes.WriteAsync(customer);
        Assert.AreEqual(1, await link.JoinAsync(null, x => x.Id == 5).CountAsync());
        Assert.IsFalse(manager.ExplainSearch(x => x.Id == 5).UsesIndexes);
        Assert.IsTrue(await customers.DeleteAsync(customer));
        Assert.IsEmpty(await link.JoinAsync().ToListAsync());
        await envelopes.WriteAsync(new Customer { Id = 5, Name = "Second" });
        Assert.AreEqual("Second", (await link.JoinAsync().SingleAsync()).Target.Name);
    }

    [TestMethod]
    public async Task PolicyAndTelemetryAreRespectedOnEveryEnumeration()
    {
        using var fixture = new RelationshipFixture();
        var monitor = new Monitor();
        var policy = new Gate();
        fixture.Services.AddSingleton<IRelationshipAccessPolicy>(policy);
        await using var db = fixture.Orders(policy: StoragePolicy.Default with { Telemetry = monitor });
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        await db.Repo<IOrder>("orders").SaveAsync(new Order { CustomerId = 5 });
        await db.Repo<ICustomer>("customers").SaveAsync(new Customer { Id = 5 });
        var query = link.JoinAsync();
        Assert.AreEqual(1, await query.CountAsync());
        Assert.AreEqual(2, policy.Calls);
        Assert.AreEqual(1, monitor.Count);
        policy.Allow = false;
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await query.FirstAsync());
        Assert.AreEqual(3, policy.Calls);
    }

    [TestMethod]
    public async Task MissingRequiredOrAmbiguousPolicyFailsClosedBeforeDelivery()
    {
        using var fixture = new RelationshipFixture();
        await using var db = fixture.Orders(options: new() { RequireAccessPolicy = true });
        using var scope = db.CreateScope();
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => scope.Buyer());
        fixture.Services.AddSingleton<IRelationshipAccessPolicy>(new Gate());
        fixture.Services.AddKeyedSingleton<IRelationshipAccessPolicy>("buyer", new Gate());
        await using var ambiguous = fixture.Build();
        using var other = ambiguous.CreateScope();
        Assert.ThrowsExactly<InvalidOperationException>(() => other.Buyer());
    }

    [TestMethod]
    public async Task FileSnapshotUsesConfiguredSizeLimitAndRejectsSharedRoot()
    {
        using var fixture = new RelationshipFixture();
        await using (var initial = fixture.Orders(true, true))
        {
            await initial.Repo<IOrder>("orders").SaveAsync(new Order { Code = new string('a', 4096), CustomerId = 1 });
            await initial.Repo<ICustomer>("customers").SaveAsync(new Customer { Id = 1 });
        }
        fixture.ResetRegistrations();
        await using (var limited = fixture.Orders(true, true, policy: StoragePolicy.Default with
        {
            WatchStorageChanges = false, MaximumStoredObjectBytes = 1024, HydrateOnInitialize = false
        }))
        {
            using var scope = limited.CreateScope();
            await Assert.ThrowsAsync<InvalidDataException>(async () => await scope.Buyer().JoinAsync().CountAsync());
        }

        fixture.ResetRegistrations();
        fixture.Add<IOrder>("orders", true, directory: "shared");
        fixture.Add<ICustomer>("customers", true, directory: Path.Combine("shared", "nested"));
        fixture.Services.AddRelationship<IOrder, ICustomer, int?>("buyer", "orders", "customers", o => o.CustomerId, c => c.Id);
        await using var db = fixture.Build();
        using var sameRoot = db.CreateScope();
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () => await sameRoot.Buyer().ExplainAsync());
    }

    [TestMethod]
    public async Task PrivateIndexBudgetIncludesRetainedKeysAndCanRecoverAfterDelete()
    {
        using var fixture = new RelationshipFixture();
        fixture.Add<IInvoice>("history");
        fixture.Add<ICustomer>("people");
        fixture.Services.AddRelationship<IInvoice, ICustomer, int>("invoice", "history", "people",
            i => i.Client!.Id, c => c.Id, new() { MaximumCandidates = 2 });
        await using var db = fixture.Build();
        using var scope = db.CreateScope();
        var link = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<IInvoice, ICustomer, int>>("invoice");
        var history = db.Repo<IInvoice>("history");
        await db.Repo<ICustomer>("people").SaveAsync(new Customer { Id = 5 });
        await history.SaveAsync(new Invoice { Client = new Customer { Id = 5 } });
        Assert.AreEqual(1, await link.JoinAsync().CountAsync());
        await history.SaveAsync(new Invoice { Client = new Customer { Id = 5 } });
        Assert.AreEqual(2, await link.JoinAsync().CountAsync());
        var extra = await history.SaveAsync(new Invoice { Client = new Customer { Id = 5 } });
        await Assert.ThrowsExactlyAsync<RelationshipLimitException>(async () => await link.JoinAsync().FirstAsync());
        Assert.IsTrue(await history.DeleteAsync(extra));
        Assert.AreEqual(2, await link.JoinAsync().CountAsync());
    }

    [TestMethod]
    public async Task PhysicalEventsWithoutCommitsDoNotAlterIndexesOrGenerateLinkedWrites()
    {
        using var fixture = new RelationshipFixture();
        await using var db = fixture.Orders();
        using var scope = db.CreateScope();
        var orders = db.Repo<IOrder>("orders");
        var customers = db.Repo<ICustomer>("customers");
        await orders.SaveAsync(new Order { CustomerId = 1 });
        var saved = await customers.SaveAsync(new Customer { Id = 1, Name = "One" });
        Assert.AreEqual("One", (await scope.Buyer().JoinAsync().SingleAsync()).Target.Name);
        var envelopes = db.GetRequiredKeyedService<IEnvelopeRepository<ICustomer>>("customers");
        await envelopes.ContractDeleted(saved.Envelope!);
        var copy = (await customers.QueryAsync(x => x.Id == 1))!;
        copy.Id = 2;
        await envelopes.ContractStored(copy.Envelope!);
        Assert.AreEqual(1, await customers.SearchManyAsync(x => x.Id == 1).CountAsync());
        Assert.AreEqual(0, await customers.SearchManyAsync(x => x.Id == 2).CountAsync());
        Assert.AreEqual("One", (await scope.Buyer().JoinAsync().SingleAsync()).Target.Name);
    }

    private sealed class Gate : IRelationshipAccessPolicy
    {
        internal int Calls { get; private set; }
        internal bool Allow { get; set; } = true;
        public ValueTask<RelationshipAccess?> AuthorizeAsync(RelationshipDefinition definition, CancellationToken token)
        {
            Calls++;
            return ValueTask.FromResult<RelationshipAccess?>(Allow ? new("local") : null);
        }
    }

    private sealed class Key : IKeyProvider
    {
        private readonly byte[] _key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        public ReadOnlyMemory<byte> GetCurrentKey() => _key;
    }

    private sealed class Monitor : IDatabaseTelemetry
    {
        public bool IsEnabled => true;
        internal int Count { get; private set; }
        public void TryRecord(in DatabaseObservation observation)
        {
            if (observation is { Component: DatabaseComponent.Repository, Operation: DatabaseOperation.Query }) Count++;
        }
        public void AdjustGauge(DatabaseGauge gauge, long delta) { }
    }
}
