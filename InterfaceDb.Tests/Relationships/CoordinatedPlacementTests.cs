// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories.Relationships;

[TestClass]
public sealed class CoordinatedPlacementTests
{
    private static void Register(RelationshipFixture fixture, string name, bool persistent, int maximumEntries = 8)
    {
        var target = name + "-entries";
        if (persistent) fixture.Add<INameEntry>(target);
        else fixture.Services.AddMemoryRepository<INameEntry>(target);
        fixture.Services.AddPlacedIndex<ICustomer, INameEntry>(name, "people", target,
            row => new NameEntry { Label = row.Name }, new()
            {
                Location = persistent ? IndexLocation.LocalPersistent : IndexLocation.LocalMemory,
                Consistency = IndexConsistency.Transactional,
                JournalDirectory = fixture.Journal(name),
                MaximumEntries = maximumEntries
            });
    }

    private static IPlacedIndex<ICustomer, INameEntry> Names(IServiceProvider provider, string name = "names")
        => provider.GetRequiredKeyedService<IPlacedIndex<ICustomer, INameEntry>>(name);

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task FirstWriteUpdateAndDeleteReachThePrivateStoreBeforeSearch(bool diskSource, bool diskTarget)
    {
        using var fixture = new RelationshipFixture();
        if (diskSource) fixture.Add<ICustomer>("people");
        else fixture.Services.AddMemoryRepository<ICustomer>("people");
        Register(fixture, "names", diskTarget);
        await using var db = fixture.Build();
        var people = db.Repo<ICustomer>("people");

        // Do not resolve the index, initialize it, or search it until after the first write.
        var saved = await people.SaveAsync(new Customer { Id = 7, Name = "Ada" });
        var entries = db.Repo<INameEntry>("names-entries");
        Assert.AreEqual("Ada", (await entries.QuerySingleAsync(_ => true)).Label);
        saved.Name = "Bea";
        var updated = await people.SaveAsync(saved);
        Assert.AreEqual("Bea", (await entries.QuerySingleAsync(_ => true)).Label);
        var names = Names(db);
        Assert.AreEqual(default(IndexRefresh), await names.SynchronizeAsync(),
            "A confirmed write must not require a second projection.");
        Assert.IsEmpty(await names.SearchAsync(row => row.Label == "Ada"));
        Assert.AreEqual(7, (await names.SearchAsync(row => row.Label == "Bea")).Single().Id);

        Assert.IsTrue(await people.DeleteAsync(updated));
        Assert.IsNull(await entries.QueryFirstAsync(_ => true));
        Assert.IsEmpty(await names.SearchAsync(row => row.Label == "Bea"));
        Assert.IsNull(await people.QueryFirstAsync(_ => true));
    }

    private sealed class Together : IIndexTransactionStrategy
    {
        public IReadOnlyList<IReadOnlyList<string>> Plan(IReadOnlyList<string> indexes) => [indexes];
    }

    [TestMethod]
    public async Task RetryAfterAParallelRefusalRestoresAllMatches()
    {
        using var fixture = new RelationshipFixture();
        fixture.Services.AddSingleton<IIndexTransactionStrategy, Together>();
        fixture.Add<ICustomer>("people");
        Register(fixture, "limited", true, maximumEntries: 1);
        Register(fixture, "other", true);
        await using var db = fixture.Build();
        var people = db.Repo<ICustomer>("people");
        var saved = await people.SaveAsync(new Customer { Id = 1, Name = "kept" });
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await people.SaveAsync(new Customer { Id = 2, Name = "refused" }));
        foreach (var name in new[] { "limited", "other" })
            Assert.IsEmpty(await Names(db, name).SearchAsync(x => x.Label == "refused"));
        Assert.IsTrue(await people.DeleteAsync(saved));
        foreach (var name in new[] { "limited", "other" })
            Assert.IsEmpty(await Names(db, name).SearchAsync(x => x.Label == "kept"));
    }

    [TestMethod]
    public async Task ChainedTransactionalPlacementRemovesEveryDependentMatch()
    {
        using var fixture = new RelationshipFixture();
        fixture.Services.AddMemoryRepository<ICustomer>("people");
        Register(fixture, "names", false);
        fixture.Services.AddMemoryRepository<INameEntry>("leaf");
        fixture.Services.AddPlacedIndex<INameEntry, INameEntry>("downstream", "names-entries", "leaf",
            entry => new NameEntry { Label = entry.Label }, new()
            {
                Consistency = IndexConsistency.Transactional,
                JournalDirectory = fixture.Journal("downstream"),
                DependsOn = ["names"]
            });
        await using var provider = fixture.Build();
        var source = provider.Repo<ICustomer>("people");
        var saved = await source.SaveAsync(new Customer { Name = "linked" });
        var leaf = provider.Repo<INameEntry>("leaf");
        Assert.AreEqual("linked", (await leaf.QuerySingleAsync(_ => true)).Label);
        Assert.IsTrue(await source.DeleteAsync(saved));
        Assert.IsNull(await leaf.QueryFirstAsync(_ => true));
        var index = provider.GetRequiredKeyedService<IPlacedIndex<INameEntry, INameEntry>>("downstream");
        Assert.IsEmpty(await index.SearchAsync(x => x.Label == "linked"));
    }

    private sealed class Strategy(bool invalid = false) : IIndexTransactionStrategy
    {
        public IReadOnlyList<IReadOnlyList<string>> Plan(IReadOnlyList<string> indexes)
        {
            CollectionAssert.AreEquivalent(new[] { "a-limit", "z-room" }, indexes.ToArray());
            return [["z-room"], [invalid ? "z-room" : "a-limit"]];
        }
    }

    private sealed class Observe(string name, ConcurrentQueue<string> order) : IPropertyAccessPolicy
    {
        public bool Reject { get; set; }
        internal Action? OnKeyLookup;

        public bool IsAllowed(in QueryAccessRequest request)
        {
            if (request.Operation == QueryAccessOperation.Filter
                && request.PropertyPath == nameof(INameEntry.SourceRecordId))
                Interlocked.Exchange(ref OnKeyLookup, null)?.Invoke();
            if (request.Operation == QueryAccessOperation.Read && request.PropertyPath == nameof(INameEntry.Label))
            {
                order.Enqueue(name);
                return !Reject;
            }
            return true;
        }
    }

    private static (ConcurrentQueue<string> Order, Observe Limit) RegisterPair(RelationshipFixture fixture, bool invalid = false)
    {
        var order = new ConcurrentQueue<string>();
        var limit = new Observe("a-limit", order);
        fixture.Services.AddKeyedSingleton<IIndexTransactionStrategy>("people", new Strategy(invalid));
        fixture.Services.AddKeyedSingleton<IQueryAccessPolicy>("a-limit-entries", limit);
        fixture.Services.AddKeyedSingleton<IQueryAccessPolicy>("z-room-entries", new Observe("z-room", order));
        fixture.Add<ICustomer>("people");
        Register(fixture, "a-limit", true, maximumEntries: 1);
        Register(fixture, "z-room", true);
        return (order, limit);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LaterParticipantFailureKeepsSourceAndRepairsEarlierParticipant(bool reopen)
    {
        using var fixture = new RelationshipFixture();
        var (order, _) = RegisterPair(fixture);
        await using (var db = fixture.Build())
        {
            var people = db.Repo<ICustomer>("people");
            await people.SaveAsync(new Customer { Id = 1, Name = "kept" });
            order.Clear();
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                await people.SaveAsync(new Customer { Id = 2, Name = "rejected" }));
            CollectionAssert.AreEqual(new[] { "z-room", "a-limit" }, order.Distinct().ToArray());
            Assert.AreEqual("kept", (await people.QuerySingleAsync(_ => true)).Name);
            if (!reopen) await VerifyRepairAsync(db);
        }

        if (reopen)
        {
            await using var recovered = fixture.Build();
            await recovered.InitializePlacedIndexesAsync();
            await VerifyRepairAsync(recovered);
        }

        static async Task VerifyRepairAsync(IServiceProvider db)
        {
            foreach (var name in new[] { "z-room", "a-limit" })
            {
                var index = Names(db, name);
                Assert.IsEmpty(await index.SearchAsync(row => row.Label == "rejected"));
                Assert.AreEqual(1, (await index.SearchAsync(row => row.Label == "kept")).Single().Id);
                Assert.AreEqual("kept", (await db.Repo<INameEntry>(name + "-entries").QuerySingleAsync(_ => true)).Label);
            }
            var source = db.Repo<ICustomer>("people");
            Assert.IsTrue(await source.DeleteAsync(await source.QuerySingleAsync(_ => true)));
            await source.SaveAsync(new Customer { Id = 3, Name = "replacement" });
            Assert.AreEqual(3, (await Names(db, "a-limit").SearchAsync(row => row.Label == "replacement")).Single().Id);
        }
    }

    [TestMethod]
    public async Task RejectedDeleteRestoresTheMatchInBothIndexesAndLeavesTheSameSourceDeletable()
    {
        using var fixture = new RelationshipFixture();
        var (order, limit) = RegisterPair(fixture);
        await using var db = fixture.Build();
        var people = db.Repo<ICustomer>("people");
        var saved = await people.SaveAsync(new Customer { Id = 7, Name = "Ada" });
        order.Clear();
        limit.Reject = true;
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await people.DeleteAsync(saved));
        CollectionAssert.AreEqual(new[] { "z-room", "a-limit" }, order.Distinct().ToArray());
        limit.Reject = false;
        Assert.IsNotNull(await people.SearchFirstAsync(row => row.Name == "Ada"));
        foreach (var name in new[] { "z-room", "a-limit" })
            Assert.AreEqual(7, (await Names(db, name).SearchAsync(row => row.Label == "Ada")).Single().Id);
        Assert.IsTrue(await people.DeleteAsync(saved));
        Assert.IsEmpty(await Names(db, "z-room").SearchAsync(row => row.Label == "Ada"));
        Assert.IsEmpty(await Names(db, "a-limit").SearchAsync(row => row.Label == "Ada"));
    }

    [TestMethod]
    public async Task PendingDeleteLeavesSourceReadableAndRejectsPlacedReadsWithoutWaitingOnTheWriter()
    {
        using var fixture = new RelationshipFixture();
        var (_, limit) = RegisterPair(fixture);
        await using var db = fixture.Build();
        var people = db.Repo<ICustomer>("people");
        var saved = await people.SaveAsync(new Customer { Id = 7, Name = "Ada" });

        // Pause inside the second private lookup, while it holds its own refresh gate.
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        limit.OnKeyLookup = () =>
        {
            reached.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Pending delete was not released.");
        };
        var deleting = Task.Run(async () => await people.DeleteAsync(saved));
        try
        {
            await Task.WhenAny(reached.Task, deleting).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(reached.Task.IsCompletedSuccessfully);
            Assert.IsFalse(deleting.IsCompleted);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Assert.IsNotNull(await people.SearchFirstAsync(row => row.Name == "Ada", timeout.Token));
            foreach (var name in new[] { "z-room", "a-limit" })
                await Assert.ThrowsExactlyAsync<IndexChangedException>(async () =>
                    await Names(db, name).SearchAsync(row => row.Label == "Ada", timeout.Token));
        }
        finally
        {
            release.Set();
            await deleting.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.IsTrue(await deleting);
        Assert.IsNull(await people.SearchFirstAsync(row => row.Name == "Ada"));
        Assert.IsEmpty(await Names(db, "z-room").SearchAsync(row => row.Label == "Ada"));
        Assert.IsEmpty(await Names(db, "a-limit").SearchAsync(row => row.Label == "Ada"));
    }

    [TestMethod]
    public async Task DuplicateOrOmittedParticipantCannotCommit()
    {
        using var fixture = new RelationshipFixture();
        RegisterPair(fixture, invalid: true);
        await using (var db = fixture.Build())
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                await db.Repo<ICustomer>("people").SaveAsync(new Customer { Id = 7, Name = "forbidden" }));
        }

        // Reopen without the invalid planner to inspect each authoritative repository directly.
        fixture.ResetRegistrations();
        fixture.Add<ICustomer>("people");
        fixture.Add<INameEntry>("a-limit-entries");
        fixture.Add<INameEntry>("z-room-entries");
        await using var recovered = fixture.Build();
        Assert.IsNull(await recovered.Repo<ICustomer>("people").QueryFirstAsync(_ => true));
        Assert.IsNull(await recovered.Repo<INameEntry>("a-limit-entries").QueryFirstAsync(_ => true));
        Assert.IsNull(await recovered.Repo<INameEntry>("z-room-entries").QueryFirstAsync(_ => true));
    }
}
