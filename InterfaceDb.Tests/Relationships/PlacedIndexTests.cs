// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Relationships;
using global::MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories.Relationships;

[TestClass]
public sealed class PlacedIndexTests
{
    private static void Register(RelationshipFixture fixture, bool persistent, IndexStartupStrategy startup = IndexStartupStrategy.ValidateAndRepair)
    {
        fixture.Add<ICustomer>("people");
        if (persistent) fixture.Add<INameEntry>("entries");
        else fixture.Services.AddMemoryRepository<INameEntry>("entries");
        fixture.Services.AddPlacedIndex<ICustomer, INameEntry>("names", "people", "entries",
            row => new NameEntry { Label = row.Name }, new()
            {
                Location = persistent ? IndexLocation.LocalPersistent : IndexLocation.LocalMemory,
                Startup = startup
            });
    }

    private static IPlacedIndex<ICustomer, INameEntry> Names(IServiceProvider provider)
        => provider.GetRequiredKeyedService<IPlacedIndex<ICustomer, INameEntry>>("names");

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MaintainsOnlyCommittedChangesWithoutPublicNotifications(bool persistent)
    {
        using var fixture = new RelationshipFixture();
        Register(fixture, persistent);
        await using var db = fixture.Build();
        var source = db.Repo<ICustomer>("people");
        var saved = await source.SaveManyAsync([new Customer { Name = "Ada", Id = 13 }, new Customer { Name = "Bea", Id = 2 }]);
        var names = Names(db);
        Assert.AreEqual(new IndexRefresh(true, 2, 2, 0), await names.SynchronizeAsync());
        Assert.AreEqual(default(IndexRefresh), await names.SynchronizeAsync());
        Assert.AreEqual(13, (await names.SearchAsync(row => row.Label == "Ada")).Single().Id);
        saved[0].Name = "Changed";
        var latest = await source.SaveAsync(saved[0]);
        Assert.AreEqual(new IndexRefresh(false, 1, 1, 0), await names.SynchronizeAsync());
        Assert.IsEmpty(await names.SearchAsync(row => row.Label == "Ada"));
        var hits = await names.SearchIndexesAsync(new MultiIndexQuery<INameEntry>().Exact(row => row.Label, "Changed"));
        Assert.AreEqual(13, hits.Single().Entity.Id);
        Assert.AreEqual(SearchIndexMode.Exact, hits.Single().Matches.Single().Mode);
        var text = await names.SearchIndexesAsync(new MultiIndexQuery<INameEntry>().FullText(row => row.Label, "changed"));
        Assert.AreEqual(13, text.Single().Entity.Id);
        Assert.IsTrue(await source.DeleteAsync(latest));
        Assert.AreEqual(new IndexRefresh(false, 0, 0, 1), await names.SynchronizeAsync());
        Assert.IsEmpty(await names.SearchAsync(row => row.Label == "Changed"));
        Assert.AreEqual(2, (await names.SearchAsync(row => row.Label == "Bea")).Single().Id);
    }

    [TestMethod]
    public async Task ReopenValidatesThenRepairsAndRebuildCanBeSelected()
    {
        using var fixture = new RelationshipFixture();
        Register(fixture, true);
        await using (var db = fixture.Build())
        {
            await db.Repo<ICustomer>("people").SaveAsync(new Customer { Name = "Ada", Id = 4 });
            await db.InitializePlacedIndexesAsync();
        }
        await using (var db = fixture.Build())
        {
            Assert.AreEqual(new IndexRefresh(true, 1, 0, 0), await Names(db).SynchronizeAsync());
            var destination = db.Repo<INameEntry>("entries");
            var row = await destination.QuerySingleAsync(_ => true);
            row.Label = "fault";
            await destination.SaveAsync(row);
            Assert.AreEqual(new IndexRefresh(true, 1, 1, 0), await Names(db).SynchronizeAsync());
            Assert.AreEqual(4, (await Names(db).SearchAsync(r => r.Label == "Ada")).Single().Id);
        }
        fixture.ResetRegistrations();
        Register(fixture, true, IndexStartupStrategy.Rebuild);
        await using var reopened = fixture.Build();
        Assert.AreEqual(new IndexRefresh(true, 1, 1, 0), await Names(reopened).SynchronizeAsync());
    }

    [TestMethod]
    public async Task OfflineSourceDeletePurgesStaleDependencyAtReopen()
    {
        using var fixture = new RelationshipFixture();
        Register(fixture, true);
        await using (var db = fixture.Build())
        {
            await db.Repo<ICustomer>("people").SaveAsync(new Customer { Name = "gone" });
            await db.InitializePlacedIndexesAsync();
        }
        fixture.ResetRegistrations();
        fixture.Add<ICustomer>("people");
        await using (var db = fixture.Build())
        {
            var people = db.Repo<ICustomer>("people");
            Assert.IsTrue(await people.DeleteAsync(await people.QuerySingleAsync(_ => true)));
        }
        fixture.ResetRegistrations();
        Register(fixture, true, IndexStartupStrategy.ReplayChanges);
        await using var reopened = fixture.Build();
        var index = Names(reopened);
        Assert.AreEqual(new IndexRefresh(true, 0, 0, 1), await index.SynchronizeAsync());
        Assert.IsEmpty(await index.SearchAsync(row => row.Label == "gone"));
        Assert.IsNull(await reopened.Repo<INameEntry>("entries").QueryFirstAsync(_ => true));
    }

    [TestMethod]
    public async Task NeverAdoptsForeignRecordsOrPublishesAnIncompleteIndex()
    {
        using var fixture = new RelationshipFixture();
        Register(fixture, false);
        await using var db = fixture.Build();
        var destination = db.Repo<INameEntry>("entries");
        await destination.SaveAsync(new NameEntry { IndexOwner = "other", SourceRecordId = "abc", Label = "private" });
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await db.InitializePlacedIndexesAsync());
        Assert.AreEqual("private", (await destination.QuerySingleAsync(_ => true)).Label);
    }

    private sealed class Access : IPropertyAccessPolicy
    {
        public QueryAccessOperation? Block { get; set; }
        public bool IsAllowed(in QueryAccessRequest request) => request.PropertyPath != nameof(ICustomer.Name)
            || request.Operation != Block;
    }

    [TestMethod]
    public async Task RenamingDoesNotChangeSourcePermissions()
    {
        using var fixture = new RelationshipFixture();
        var access = new Access();
        fixture.Services.AddKeyedSingleton<IQueryAccessPolicy>("people", access);
        Register(fixture, false);
        await using var db = fixture.Build();
        await db.Repo<ICustomer>("people").SaveAsync(new Customer { Name = "Ada" });
        var names = Names(db);
        access.Block = QueryAccessOperation.Filter;
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await names.SearchAsync(row => row.Label == "Ada"));
        access.Block = QueryAccessOperation.Exact;
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await names.SearchIndexesAsync(new MultiIndexQuery<INameEntry>().Exact(row => row.Label, "Ada")));
        access.Block = QueryAccessOperation.Read;
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await names.SynchronizeAsync());
        Assert.IsNull(await db.Repo<INameEntry>("entries").QueryFirstAsync(_ => true));
    }

    [TestMethod]
    public async Task LazyAndEagerInitializationRespectDependencyOrder()
    {
        using var fixture = new RelationshipFixture();
        fixture.Services.AddMemoryRepository<INameEntry>("next");
        fixture.Services.AddPlacedIndex<INameEntry, INameEntry>("dependent", "entries", "next",
            e => new NameEntry { Label = e.Label }, new() { DependsOn = ["names"] });
        Register(fixture, false);
        await using var db = fixture.Build();
        await db.Repo<ICustomer>("people").SaveAsync(new Customer { Name = "Ada" });
        var second = db.GetRequiredKeyedService<IPlacedIndex<INameEntry, INameEntry>>("dependent");
        Assert.AreEqual("Ada", (await second.SearchAsync(e => e.Label == "Ada")).Single().Label);
        await db.InitializePlacedIndexesAsync();
        Assert.AreEqual(default(IndexRefresh), await second.SynchronizeAsync());
    }

    private sealed class BeforeLookup : IQueryAccessPolicy
    {
        public Action? OnSearch { get; set; }
        private int _checks;
        public bool IsAllowed(in QueryAccessRequest request)
        {
            if (request.Operation == QueryAccessOperation.Filter && request.PropertyPath == "Label" && ++_checks == 2)
                OnSearch?.Invoke();
            return true;
        }
    }

    private sealed class RecoveryDecision(bool allow = false) : IIndexRecoveryPolicy
    {
        public int Requests { get; private set; }

        public bool ShouldRecover(IndexRecoveryKind kind, int attempt)
        {
            Assert.AreEqual(IndexRecoveryKind.Placement, kind);
            Assert.AreEqual(1, attempt);
            Requests++;
            return allow;
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConcurrentDeleteAtRootInvalidatesDependentResultsAndRetryRepairsBoth(bool decline)
    {
        using var fixture = new RelationshipFixture();
        var policy = new RecoveryDecision();
        if (decline) fixture.Services.AddKeyedSingleton<IIndexRecoveryPolicy>("entries", policy);
        var observer = new BeforeLookup();
        fixture.Services.AddKeyedSingleton<IQueryAccessPolicy>("next", observer);
        fixture.Services.AddMemoryRepository<INameEntry>("next");
        fixture.Services.AddPlacedIndex<INameEntry, INameEntry>("dependent", "entries", "next",
            e => new NameEntry { Label = e.Label }, new() { DependsOn = ["names"] });
        Register(fixture, false);
        await using var db = fixture.Build();
        var source = db.Repo<ICustomer>("people");
        var person = await source.SaveAsync(new Customer { Name = "Ada" });
        var second = db.GetRequiredKeyedService<IPlacedIndex<INameEntry, INameEntry>>("dependent");
        await db.InitializePlacedIndexesAsync();
        observer.OnSearch = () => Assert.IsTrue(source.DeleteAsync(person).AsTask().GetAwaiter().GetResult());
        if (decline)
        {
            await Assert.ThrowsExactlyAsync<IndexChangedException>(async () => await second.SearchAsync(e => e.Label == "Ada"));
            Assert.AreEqual(1, policy.Requests);
        }
        Assert.IsEmpty(await second.SearchAsync(e => e.Label == "Ada"));
        Assert.IsNull(await source.QueryFirstAsync(_ => true));
        Assert.IsNull(await db.Repo<INameEntry>("entries").QueryFirstAsync(_ => true));
        Assert.IsNull(await db.Repo<INameEntry>("next").QueryFirstAsync(_ => true));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SilentProjectionDriftIsVerifiedAgainstTheOwnerBeforeReturningAnyHit(bool ranked)
    {
        using var fixture = new RelationshipFixture();
        Register(fixture, false);
        await using var db = fixture.Build();
        await db.Repo<ICustomer>("people").SaveAsync(new Customer { Name = "Ada", Id = 17 });
        var names = Names(db);
        await names.SynchronizeAsync();
        var destination = db.Repo<INameEntry>("entries");
        var stale = await destination.QuerySingleAsync(_ => true);
        stale.Label = "wrong";
        await destination.SaveAsync(stale);

        // Simulate a lost destination change. Even a matching owner revision cannot certify
        // that the value in a stale entry is still the projected value.
        var cursor = names.GetType().GetField("_current",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var previous = (PlacementStamp)cursor.GetValue(names)!;
        var endpoint = db.GetRequiredKeyedService<RelationshipPublication<INameEntry>>("entries");
        cursor.SetValue(names, previous with { Target = endpoint.Capture() });
        Assert.AreEqual(default(IndexRefresh), await names.SynchronizeAsync());
        if (ranked)
            Assert.IsEmpty(await names.SearchIndexesAsync(new MultiIndexQuery<INameEntry>().FullText(x => x.Label, "wrong")));
        else
            Assert.IsEmpty(await names.SearchAsync(x => x.Label == "wrong"));
        Assert.AreEqual("Ada", (await destination.QuerySingleAsync(_ => true)).Label);
        Assert.AreEqual(17, (await names.SearchAsync(x => x.Label == "Ada")).Single().Id);
    }

    private sealed class DuringRefresh : IQueryAccessPolicy
    {
        public Action? OnLookup { get; set; }

        public bool IsAllowed(in QueryAccessRequest request)
        {
            if (request.Operation == QueryAccessOperation.Filter && request.PropertyPath == nameof(IPlacedIndexEntry.SourceRecordId))
            {
                var action = OnLookup;
                OnLookup = null;
                action?.Invoke();
            }
            return true;
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExplicitSyncRetriesOnlyOnceWhenSourceMoves(bool moveAgain)
    {
        using var fixture = new RelationshipFixture();
        var policy = new RecoveryDecision(allow: true);
        fixture.Services.AddKeyedSingleton<IIndexRecoveryPolicy>("people", policy);
        var observer = new DuringRefresh();
        fixture.Services.AddKeyedSingleton<IQueryAccessPolicy>("entries", observer);
        Register(fixture, false);
        await using var db = fixture.Build();
        var source = db.Repo<ICustomer>("people");
        var saved = await source.SaveAsync(new Customer { Name = "first" });
        var names = Names(db);
        await names.SynchronizeAsync();
        saved.Name = "second";
        saved = await source.SaveAsync(saved);

        void ChangeTo(string name)
        {
            saved.Name = name;
            saved = source.SaveAsync(saved).AsTask().GetAwaiter().GetResult();
        }

        observer.OnLookup = () =>
        {
            ChangeTo("third");
            if (moveAgain) observer.OnLookup = () => ChangeTo("fourth");
        };
        var entries = db.Repo<INameEntry>("entries");
        if (moveAgain)
        {
            await Assert.ThrowsExactlyAsync<IndexChangedException>(async () => await names.SynchronizeAsync());
            Assert.AreEqual("first", (await entries.QuerySingleAsync(_ => true)).Label);
        }
        await names.SynchronizeAsync();
        Assert.AreEqual(1, policy.Requests);
        Assert.AreEqual(moveAgain ? "fourth" : "third", (await entries.QuerySingleAsync(_ => true)).Label);
    }

    [TestMethod]
    public async Task UnavailableDestinationIsNeverTreatedAsADeletion()
    {
        using var fixture = new RelationshipFixture();
        var policy = new RecoveryDecision();
        var observer = new BeforeLookup();
        fixture.Services.AddKeyedSingleton<IIndexRecoveryPolicy>("people", policy);
        fixture.Services.AddKeyedSingleton<IQueryAccessPolicy>("entries", observer);
        Register(fixture, false);
        await using var db = fixture.Build();
        var source = db.Repo<ICustomer>("people");
        await source.SaveAsync(new Customer { Name = "Ada" });
        var names = Names(db);
        await names.SynchronizeAsync();
        observer.OnSearch = () => throw new IOException("Destination unavailable");
        await Assert.ThrowsExactlyAsync<IOException>(async () => await names.SearchAsync(x => x.Label == "Ada"));
        Assert.AreEqual(0, policy.Requests);
        Assert.AreEqual("Ada", (await db.Repo<INameEntry>("entries").QuerySingleAsync(_ => true)).Label);
        Assert.AreEqual("Ada", (await names.SearchAsync(x => x.Label == "Ada")).Single().Name);
    }

    [TestMethod]
    public async Task CancellationAndQuotaNeverPublishAPartialView()
    {
        using var fixture = new RelationshipFixture();
        fixture.Services.AddMemoryRepository<ICustomer>("people");
        fixture.Services.AddMemoryRepository<INameEntry>("entries");
        fixture.Services.AddPlacedIndex<ICustomer, INameEntry>("names", "people", "entries",
            customer => new NameEntry { Label = customer.Name }, new() { MaximumEntries = 1 });
        await using var db = fixture.Build();
        var source = db.Repo<ICustomer>("people");
        var saved = await source.SaveManyAsync([new Customer { Name = "one" }, new Customer { Name = "two" }]);
        var names = Names(db);
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await names.SynchronizeAsync(new(true)));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await names.SynchronizeAsync());
        Assert.IsNull(await db.Repo<INameEntry>("entries").QueryFirstAsync(_ => true));
        Assert.IsTrue(await source.DeleteAsync(saved[0]));
        Assert.AreEqual("two", (await names.SearchAsync(e => e.Label == "two")).Single().Name);
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("cycle")]
    [DataRow("duplicate")]
    public async Task InvalidGraphFailsBeforeAnyRepositoryIsOpened(string reason)
    {
        var services = new ServiceCollection();
        services.AddPlacedIndex<ICustomer, INameEntry>("a", "people", "entries",
            x => new NameEntry { Label = x.Name }, new() { DependsOn = [reason == "missing" ? "none" : "b"] });
        services.AddPlacedIndex<ICustomer, INameEntry>("b", "people", reason == "duplicate" ? "entries" : "other",
            x => new NameEntry { Label = x.Name }, new() { DependsOn = ["a"] });
        using var db = services.BuildServiceProvider();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await db.InitializePlacedIndexesAsync());
    }
}

[StorageScope(VersionTag = "1.0.0")]
public interface INameEntry : IStoredContract<INameEntry>, IPlacedIndexEntry
{
    [SearchIndex(SearchIndexMode.Exact | SearchIndexMode.FullText)] string Label { get; set; }
}

[MessagePackObject(true)]
public sealed partial class NameEntry : INameEntry
{
    public string SourceRecordId { get; set; } = "";
    public long SourceRevision { get; set; }
    public string IndexOwner { get; set; } = "";
    public string Label { get; set; } = "";
    [IgnoreMember] public IObjectEnvelope<INameEntry>? Envelope { get; private set; }
}
