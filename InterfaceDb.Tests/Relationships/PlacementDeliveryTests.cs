// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories.Relationships;

[TestClass]
public sealed class PlacementDeliveryTests
{
    private sealed class Availability : IPropertyAccessPolicy
    {
        public volatile bool Offline;
        public readonly TaskCompletionSource Refused = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsAllowed(in QueryAccessRequest request)
        {
            if (!Offline || request.Operation != QueryAccessOperation.Read) return true;
            Refused.TrySetResult();
            return false;
        }
    }

    private static Availability Register(RelationshipFixture fixture, bool offline = false, bool file = false)
    {
        var policy = new Availability { Offline = offline };
        fixture.Add<ICustomer>("people", file);
        fixture.Services.AddKeyedSingleton<IQueryAccessPolicy>("entries", policy);
        fixture.Add<INameEntry>("entries");
        fixture.Services.AddPlacedIndex<ICustomer, INameEntry>("names", "people", "entries",
            x => new NameEntry { Label = x.Name }, new()
            {
                Location = IndexLocation.LocalPersistent,
                Startup = IndexStartupStrategy.ValidateAndRepair,
                Consistency = IndexConsistency.Eventual,
                JournalDirectory = fixture.Journal("names")
            });
        return policy;
    }

    private static async Task AwaitDeliveryAsync(IServiceProvider provider)
    {
        var delivery = provider.GetRequiredKeyedService<PlacementDelivery>("names");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (delivery.Journal.Pending) await Task.Delay(10, timeout.Token);
    }

    [TestMethod]
    public async Task DeliveryCoalescesRepeatedWritesAndRemovesDeletedRowAfterOutage()
    {
        using var fixture = new RelationshipFixture();
        var policy = Register(fixture, offline: true);
        await using var db = fixture.Build();
        var source = db.Repo<ICustomer>("people");
        var saved = await source.SaveManyAsync([new Customer { Id = 1, Name = "first" }, new Customer { Id = 2, Name = "remove" }]);
        await policy.Refused.Task.WaitAsync(TimeSpan.FromSeconds(10));
        saved[0].Name = "last";
        await source.SaveAsync(saved[0]);
        Assert.IsTrue(await source.DeleteAsync(saved[1]));
        Assert.IsTrue(db.GetRequiredKeyedService<PlacementDelivery>("names").Journal.Pending);
        var index = db.GetRequiredKeyedService<IPlacedIndex<ICustomer, INameEntry>>("names");
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await index.SearchAsync(x => x.Label == "first"));
        policy.Offline = false;
        await AwaitDeliveryAsync(db);
        Assert.AreEqual("last", (await db.Repo<INameEntry>("entries").QuerySingleAsync(_ => true)).Label);
        Assert.IsEmpty(await index.SearchAsync(x => x.Label == "remove"));
        Assert.AreEqual(1, (await index.SearchAsync(x => x.Label == "last")).Single().Id);
    }

    [TestMethod]
    public async Task InterruptedDeleteResumesOnSourceActivationWithoutAnotherWriteOrSearch()
    {
        using var fixture = new RelationshipFixture();
        var policy = Register(fixture);
        await using (var db = fixture.Build())
        {
            var source = db.Repo<ICustomer>("people");
            var saved = await source.SaveAsync(new Customer { Name = "first" });
            await AwaitDeliveryAsync(db);
            Assert.IsNotNull(await db.Repo<INameEntry>("entries").QueryFirstAsync(_ => true));
            policy.Offline = true;
            Assert.IsTrue(await source.DeleteAsync(saved));
            await policy.Refused.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        policy.Offline = false;
        await using var reopened = fixture.Build();
        await reopened.Repo<ICustomer>("people").InitializeAsync();
        await AwaitDeliveryAsync(reopened);
        Assert.IsNull(await reopened.Repo<INameEntry>("entries").QueryFirstAsync(_ => true));
    }

    [TestMethod]
    public async Task CannotSilentlySkipCoordinationOnFileSource()
    {
        using var fixture = new RelationshipFixture();
        Register(fixture, file: true);
        await using var provider = fixture.Build();
        Assert.ThrowsExactly<NotSupportedException>(() => provider.Repo<ICustomer>("people"));
    }

    [TestMethod]
    public void CoordinationRequiresAnExplicitDurableLocation()
    {
        var services = new ServiceCollection();
        foreach (var mode in new[] { IndexConsistency.Transactional, IndexConsistency.Eventual })
            Assert.ThrowsExactly<ArgumentException>(() => services.AddPlacedIndex<ICustomer, INameEntry>(
                "names", "people", "entries", row => new NameEntry { Label = row.Name },
                new() { Consistency = mode, JournalDirectory = "relative" }));
    }
}
