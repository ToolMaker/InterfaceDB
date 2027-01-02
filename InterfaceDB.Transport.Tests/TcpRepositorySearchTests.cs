// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage.Memory;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization.MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private TcpRepositoryOptions<IRemotePerson> SearchOptions(TcpStoreHost host)
        => Options(host, Token("parent-a")) with { UseChangeTrackingForSearches = true };

    [TestMethod]
    public async Task TrackedSearch_ResolvesTheRepositoryIndexFactoryAndReusesIndexesAcrossLeases()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await Host(store);
        await using var writer = Client(host, "parent-a");
        var saved = await writer.SaveAsync(new RemotePerson { Name = "one", Score = 1 });

        var fallback = new SearchFactoryProbe();
        var keyed = new SearchFactoryProbe();
        await using var services = new ServiceCollection()
            .AddSingleton<IPropertyIndexFactory>(fallback)
            .AddKeyedSingleton<IPropertyIndexFactory>("players", keyed)
            .AddSingleton<IIndexRepositoryFactory>(fallback)
            .AddKeyedSingleton<IIndexRepositoryFactory>("players", keyed)
            .AddTcpRepository(SearchOptions(host), "players")
            .AddTcpRepository(SearchOptions(host), "other")
            .BuildServiceProvider();
        var players = services.GetRequiredKeyedService<IRepository<IRemotePerson>>("players");
        Assert.AreSame<object>(players, services.GetRequiredKeyedService<ITcpRecordReader<IRemotePerson>>("players"));
        await players.InitializeAsync();
        Assert.IsTrue(keyed.Created.Any(x => x.Type == typeof(string) && x.Features.HasFlag(IndexFeatures.Exact)));
        Assert.IsTrue(keyed.Created.Any(x => x.Type == typeof(int) && x.Features.HasFlag(IndexFeatures.Range)));
        int created = keyed.Created.Count;
        int owners = keyed.Repositories;
        Assert.IsGreaterThan(0, owners);
        Assert.AreEqual(0, fallback.Repositories);
        Assert.IsTrue(fallback.Created.IsEmpty);

        Assert.AreEqual(1, (await players.SearchFirstAsync(p => p.Name == "one"))!.Score);
        saved.Score = 8;
        await writer.SaveAsync(saved);
        Assert.IsNull(await players.SearchFirstAsync(p => p.Score == 1));
        var matches = await players.SearchManyAsync(p => p.Score >= 8).ToListAsync();
        Assert.AreEqual("one", matches.Single().Name);
        Assert.AreEqual(created, keyed.Created.Count);
        Assert.AreEqual(owners, keyed.Repositories);
        Assert.IsTrue(fallback.Created.IsEmpty);

        var other = services.GetRequiredKeyedService<IRepository<IRemotePerson>>("other");
        Assert.AreNotSame(players, other);
        Assert.AreEqual(8, (await other.SearchFirstAsync(p => p.Name == "one"))!.Score);
        Assert.AreEqual(created, fallback.Created.Count);
        Assert.AreEqual(owners, fallback.Repositories);
        Assert.AreEqual(created, keyed.Created.Count);
        Assert.AreEqual(owners, keyed.Repositories);
    }

    private sealed class SearchFactoryProbe : IPropertyIndexFactory, IIndexRepositoryFactory
    {
        internal int Repositories;

        public IIndexRepository<TRow> CreateIndexRepository<TRow>() where TRow : notnull
        {
            Interlocked.Increment(ref Repositories);
            return ResidentStoreFactory.Instance.CreateIndexRepository<TRow>();
        }

        internal ConcurrentQueue<(Type Type, IndexFeatures Features)> Created { get; } = new();
        public IPropertyIndex Create(Type valueType, IndexFeatures features)
        {
            Created.Enqueue((valueType, features));
            return ManagedPropertyIndexFactory.Instance.Create(valueType, features);
        }
    }

    [TestMethod]
    public async Task TrackedSearch_WarmRangeFetchesOnlyMatchingKeysAndChecksResidualPredicate()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        await using var host = await Host(adapter);
        await using var writer = Client(host, "parent-a");
        var saved = await writer.SaveManyAsync(Enumerable.Range(0, 24)
            .Select(i => new RemotePerson { Score = i, Name = "person-" + i }));
        var options = SearchOptions(host);
        await using var services = new ServiceCollection().AddTcpRepository(options with
        {
            Connection = options.Connection with { Limits = new() { MaximumBatchItems = 2 } }
        }, "search").BuildServiceProvider();
        var reader = services.GetRequiredKeyedService<TcpRepository<IRemotePerson>>("search");
        await reader.InitializeAsync();
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        var rows = await reader.SearchManyAsync(p => p.Score >= 18 && p.Score % 2 == 0).ToListAsync();
        CollectionAssert.AreEquivalent(new[] { 18, 20, 22 }, rows.Select(p => p.Score).ToArray());
        Assert.AreEqual(1, calls.Count(x => x.Command == EncodedStoreCommand.Changes));
        Assert.IsFalse(calls.Any(x => x.Command == EncodedStoreCommand.Enumerate));
        var batches = calls.Where(x => x.Command == EncodedStoreCommand.GetMany).ToArray();
        Assert.AreEqual(3, batches.Length);
        var keys = batches.SelectMany(x => x.Keys!).ToArray();
        foreach (var row in saved.Where(p => p.Score >= 18))
            Assert.AreEqual(1, keys.Count(k => k.EndsWith(row.Envelope!.EnvelopeCacheKey, StringComparison.Ordinal)));
        var revision = rows[0].Envelope!.RevisionTimestampUtcMicroseconds;
        var score = rows[0].Score;
        rows[0].Name = "unsaved";
        rows[0].Score = 200;
        var original = await reader.SearchFirstAsync<IRemotePerson>(p => p.Score == score);
        Assert.AreEqual("person-" + score, original!.Name);
        Assert.AreEqual(revision, original.Envelope!.RevisionTimestampUtcMicroseconds);
        calls.Clear();
        Assert.IsNull(await reader.SearchFirstAsync(p => p.Score == 200));
        Assert.IsTrue(calls.Any(x => x.Command == EncodedStoreCommand.Changes));
        Assert.IsFalse(calls.Any(x => x.Command is EncodedStoreCommand.Enumerate or EncodedStoreCommand.GetMany));
        Assert.AreEqual(score, (await reader.QueryFirstByStorageKeyAsync(original.Envelope.EnvelopeCacheKey))!.Score);
        Assert.IsFalse(calls.Any(x => x.Command == EncodedStoreCommand.Enumerate));
    }

    [TestMethod]
    public async Task TrackedSearch_MergesInsertsUpdatesAndDeletesAcrossIndependentReaders()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        await using var host = await Host(adapter);
        await using var writer = Client(host, "parent-a");
        var rows = await writer.SaveManyAsync(Enumerable.Range(1, 5)
            .Select(i => new RemotePerson { Name = "row" + i, Score = i }));
        await using var reader = new TcpRepository<IRemotePerson>(SearchOptions(host));
        Assert.AreEqual(3, (await reader.SearchManyAsync(p => p.Score >= 3).ToListAsync()).Count);
        rows[0].Score = 10;
        rows[2].Score = 1;
        await writer.SaveManyAsync([rows[0], rows[2]]);
        await writer.DeleteAsync(rows[3]);
        var inserted = await writer.SaveAsync(new RemotePerson { Name = "new", Score = 11 });
        // The keyed directory may advance ahead of the independent search cursor.
        Assert.IsTrue(await reader.ExistsAsync(inserted));
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        var matches = await reader.SearchManyAsync<IRemotePerson>(p => p.Score >= 3).ToListAsync();
        CollectionAssert.AreEquivalent(new[] { 5, 10, 11 }, matches.Select(p => p.Score).ToArray());
        Assert.IsFalse(calls.Any(x => x.Command == EncodedStoreCommand.Enumerate));
        var batches = calls.Where(x => x.Command == EncodedStoreCommand.GetMany).ToArray();
        // Four touched keys (including the delete), then just the unchanged match.
        CollectionAssert.AreEqual(new[] { 4, 1 }, batches.Select(x => x.Keys!.Length).ToArray());
        Assert.IsTrue(batches[1].Keys![0].EndsWith(rows[4].Envelope!.EnvelopeCacheKey, StringComparison.Ordinal));
        var unchanged = matches.Single(p => p.Score == 5);
        unchanged.Score = 99;
        await reader.SaveAsync(unchanged);
        Assert.IsNull(await reader.SearchFirstAsync(p => p.Score == 5));
        Assert.AreEqual(99, (await reader.SearchFirstAsync(p => p.Name == "row5"))!.Score);
        // A planner scan must read all records, not just the most recent delta.
        var odd = await reader.SearchManyAsync(p => (p.Score & 1) == 1).ToListAsync();
        CollectionAssert.AreEquivalent(new[] { 1, 11, 99 }, odd.Select(p => p.Score).ToArray());
        Assert.IsTrue(calls.Any(x => x.Command == EncodedStoreCommand.Enumerate));
        await using var other = Client(host, "parent-b");
        Assert.IsNull(await other.SearchFirstAsync(p => p.Score == 99));
    }

    [TestMethod]
    public async Task TrackedSearch_BatchesBusyChangeWindowsAndAvoidsFetchingMatchesTwice()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        await using var host = await Host(adapter);
        await using var writer = Client(host, "parent-a");
        var rows = new List<IRemotePerson>();
        foreach (var group in Enumerable.Range(0, 256).Chunk(50))
            rows.AddRange(await writer.SaveManyAsync(group.Select(i => new RemotePerson { Score = i, Name = "before" })));
        await using var reader = new TcpRepository<IRemotePerson>(SearchOptions(host));
        Assert.IsNull(await reader.SearchFirstAsync(p => p.Name == "after"));
        foreach (var row in rows.Take(48)) row.Name = "after";
        await writer.SaveManyAsync(rows.Take(48));
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        var matches = await reader.SearchManyAsync(p => p.Name == "after").ToListAsync();
        CollectionAssert.AreEquivalent(Enumerable.Range(0, 48).ToArray(), matches.Select(p => p.Score).ToArray());
        Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
        Assert.AreEqual(1, calls.Count(c => c.Command == EncodedStoreCommand.Get)); // clock
        Assert.AreEqual(48, calls.Single(c => c.Command == EncodedStoreCommand.GetMany).Keys!.Length);
    }

    [TestMethod]
    public async Task TrackedSearch_ResizedRecordsCanSplitAcrossNegotiatedFrames()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        await using var host = await Host(adapter);
        await using var writer = Client(host, "parent-a");
        var rows = await writer.SaveManyAsync(Enumerable.Range(0, 4).Select(i => new RemotePerson { Name = "small", Score = i }));
        var options = SearchOptions(host);
        await using var reader = new TcpRepository<IRemotePerson>(options with { Connection = options.Connection with
            { Limits = new() { MaximumFrameBytes = 16384, MaximumPayloadBytes = 8192 } } });
        await reader.InitializeAsync();
        foreach (var row in rows) row.Name = new string('b', 5000);
        await writer.SaveManyAsync(rows);
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        var matches = await reader.SearchManyAsync(p => p.Score >= 0).ToListAsync();
        Assert.HasCount(4, matches);
        Assert.IsTrue(matches.All(p => p.Name.Length == 5000));
        Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
        CollectionAssert.AreEqual(new[] { 4, 2, 2 }, calls.Where(c => c.Command == EncodedStoreCommand.GetMany)
            .Select(c => c.Keys!.Length).ToArray());
    }

    [TestMethod]
    public async Task TrackedSearch_RechecksAuthorityEvenForAnEmptyMatchAndNeverRetriesDenial()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        var setup = HostOptions(adapter);
        bool allowFeed = true, allowBatch = true;
        await using var host = await TcpStoreHost.StartAsync(setup with
        {
            AuthorizeIdentity = (principal, alias, required) => setup.AuthorizeIdentity!(principal, alias, required)
                && (Volatile.Read(ref allowFeed) || required != EncodedStoreCapabilities.Enumerate)
                && (Volatile.Read(ref allowBatch) || required != EncodedStoreCapabilities.GetMany)
        });
        await using var reader = new TcpRepository<IRemotePerson>(SearchOptions(host));
        await reader.SaveAsync(new RemotePerson { Name = "private", Score = 3 });
        await reader.InitializeAsync();
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        Volatile.Write(ref allowFeed, false);
        await Rejected(RemoteErrorCode.Unauthorized, async () => await reader.SearchFirstAsync(p => p.Score == 10));
        Volatile.Write(ref allowFeed, true);
        // The failed refresh invalidates the cursor. Rebuild before testing batch authorization.
        Assert.IsNotNull(await reader.SearchFirstAsync(p => p.Score == 3));
        calls.Clear();
        Volatile.Write(ref allowBatch, false);
        await Rejected(RemoteErrorCode.Unauthorized, async () => await reader.SearchFirstAsync(p => p.Score == 3));
        Assert.IsFalse(calls.Any(x => x.Command == EncodedStoreCommand.Enumerate));
        Volatile.Write(ref allowBatch, true);
        Assert.IsNotNull(await reader.SearchFirstAsync(p => p.Score == 3));
    }

    [TestMethod]
    [DataRow("default")]
    [DataRow("encrypted")]
    [DataRow("projection")]
    [DataRow("custom")]
    [DataRow("custom-binary")]
    [DataRow("strong")]
    [DataRow("no-batch")]
    [DataRow("no-feed")]
    [DataRow("implementation")]
    public async Task TrackedSearch_FallsBackToAuthorizedSnapshotsWhenIneligible(string mode)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        await using var host = mode == "projection" ? await RecordHost(adapter) : await Host(adapter);
        var options = SearchOptions(host);
        options = mode switch
        {
            "default" => options with { UseChangeTrackingForSearches = false },
            "encrypted" => options with { Encryptor = new AesGcmEncryptor(new SerializerKey()) },
            "projection" => Profiles(host) with { UseChangeTrackingForSearches = true },
            "custom" => options with { Serializer = new MarkerSerializer(useMarker: false) },
            "custom-binary" => options with { Serializer = new BinaryObjectSerializer<IRemotePerson>(
                runtimeTypeAllowlist: options.RuntimeTypes) { SupportsRetainedIndexValues = false } },
            "strong" => options with { StoragePolicy = options.StoragePolicy with { ObjectCacheMode = StorageObjectCacheMode.StrongObject } },
            "no-batch" => options with { Connection = options.Connection with
                { RequiredCapabilities = EncodedStoreCapabilities.All & ~EncodedStoreCapabilities.GetMany } },
            _ => options
        };
        await using (var writer = new TcpRepository<IRemotePerson>(options))
            await writer.SaveAsync(new RemotePerson { Name = "hello", Score = 2 });
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = request =>
        {
            calls.Enqueue(request);
            if (mode == "no-feed" && request.Command == EncodedStoreCommand.Changes)
                throw new NotSupportedException();
        };
        await using var reader = new TcpRepository<IRemotePerson>(options);
        for (var i = 0; i < 2; i++)
        {
            var match = mode == "implementation"
                ? await reader.SearchFirstAsync<RemotePerson>(p => p.Name == "hello")
                : await reader.SearchFirstAsync(p => p.Name == "hello");
            Assert.AreEqual(mode == "projection" ? 42 : 2, match!.Score);
        }
        Assert.AreEqual(2, calls.Count(x => x.Command == EncodedStoreCommand.Enumerate));
        Assert.AreEqual(mode == "no-feed" ? 1 : 0, calls.Count(x => x.Command == EncodedStoreCommand.Changes));
        Assert.IsFalse(calls.Any(x => x.Command == EncodedStoreCommand.GetMany));
    }

    [TestMethod]
    public async Task TrackedSearch_IntersectsSelectiveIndexesAndSplitsLargeFrames()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        await using var host = await Host(adapter);
        await using var writer = Client(host, "parent-a");
        var group = new string('a', 3800);
        await writer.SaveManyAsync(Enumerable.Range(0, 32).Select(i =>
            new RemotePerson { Name = i % 2 == 0 ? group : "other", Score = i }));
        var options = SearchOptions(host);
        // Small pages also keep cold enumeration within the client's frame limit.
        await using var reader = new TcpRepository<IRemotePerson>(options with { Connection = options.Connection with
            { Limits = new() { MaximumFrameBytes = 16384, MaximumPayloadBytes = 8192, MaximumPageItems = 2 } } });
        await reader.InitializeAsync();
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        var result = await reader.SearchManyAsync(p => p.Score >= 20 && p.Name == group).ToListAsync();
        CollectionAssert.AreEquivalent(new[] { 20, 22, 24, 26, 28, 30 }, result.Select(p => p.Score).ToArray());
        var batches = calls.Where(c => c.Command == EncodedStoreCommand.GetMany).ToArray();
        Assert.IsTrue(batches.Length >= 2);
        Assert.AreEqual(6, batches.Sum(c => c.Keys!.Length));
        Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
    }

    [TestMethod]
    public async Task TrackedSearch_IncompleteBatchFaultsAndForcesACompleteRefresh()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new SearchBatchStore(store);
        await using var host = await Host(adapter);
        await using var reader = new TcpRepository<IRemotePerson>(SearchOptions(host));
        await reader.SaveManyAsync(Enumerable.Range(1, 4).Select(i => new RemotePerson { Name = "a", Score = i }));
        await reader.InitializeAsync();
        var original = await reader.SearchManyAsync(x => x.Name == "a").ToListAsync();
        var first = await reader.SearchFirstAsync(x => x.Name == "a");
        Assert.AreEqual(original[0].Score, first!.Score);
        adapter.Drop = true;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await reader.SearchManyAsync(p => p.Name == "a").ToListAsync());
        adapter.Drop = false;
        var before = adapter.Pages;
        Assert.HasCount(4, await reader.SearchManyAsync(p => p.Name == "a").ToListAsync());
        Assert.AreEqual(before + 1, adapter.Pages);
    }

    [TestMethod]
    public async Task TrackedSearch_RejectsAStaleBatchEvenWithAnIdenticalPayloadSize()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new SearchBatchStore(store);
        await using var host = await Host(adapter);
        await using var writer = Client(host, "parent-a");
        var saved = await writer.SaveAsync(new RemotePerson { Name = "same", Score = 1 });
        await using var reader = new TcpRepository<IRemotePerson>(SearchOptions(host));
        await reader.InitializeAsync();
        Assert.AreEqual(1, (await reader.SearchFirstAsync(x => x.Name == "same"))!.Score);
        var stale = adapter.LastPayload;
        Assert.IsNotNull(stale);
        saved.Score = 2;
        await writer.SaveAsync(saved);
        Assert.AreEqual(2, (await reader.SearchFirstAsync(x => x.Name == "same"))!.Score);
        adapter.Replay = stale;
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await reader.SearchFirstAsync(x => x.Name == "same"));
        StringAssert.Contains(error.Message, "revision");
        adapter.Replay = null;
        Assert.AreEqual(2, (await reader.SearchFirstAsync(x => x.Name == "same"))!.Score);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TrackedSearch_MissedChangeRechecksThePredicateAndRetainsTheRepair(bool delete)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new SearchBatchStore(store);
        await using var host = await Host(adapter);
        await using var writer = Client(host, "parent-a");
        var row = await writer.SaveAsync(new RemotePerson { Name = "old" });
        await using var reader = new TcpRepository<IRemotePerson>(SearchOptions(host));
        await reader.InitializeAsync();
        Assert.IsNotNull(await reader.SearchFirstAsync(x => x.Name == "old"));
        if (delete) await writer.DeleteAsync(row);
        else
        {
            row.Name = "new";
            await writer.SaveAsync(row);
        }
        var pages = adapter.Pages;
        adapter.OmitChanges = true;
        Assert.IsNull(await reader.SearchFirstAsync(x => x.Name == "old"));
        Assert.AreEqual(!delete, await reader.SearchFirstAsync(x => x.Name == "new") is not null);
        Assert.AreEqual(pages + 1, adapter.Pages);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TrackedSearch_ReplansMissingRankedHitBeforePublishingResults(bool paged)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new SearchBatchStore(store);
        await using var host = await Host(adapter);
        var options = new TcpRepositoryOptions<IRemoteText>
        {
            Connection = Options(host, Token("parent-a")).Connection, Contract = new TestNoteConfig<IRemoteText>(),
            RuntimeTypes = new(typeof(RemoteText)), UseChangeTrackingForSearches = true,
            StoragePolicy = new() { ObjectCacheMode = StorageObjectCacheMode.MetadataOnly }
        };
        await using var writer = new TcpRepository<IRemoteText>(options);
        var seed = await writer.SaveManyAsync([new RemoteText { Title = "A", Body = "rabbit" },
            new RemoteText { Title = "B", Body = "rabbit" }, new RemoteText { Title = "C", Body = "rabbit" }]);
        await using var reader = new TcpRepository<IRemoteText>(options);
        IRepository<IRemoteText> repository = reader;
        var order = QueryOrder<IRemoteText>.By(x => x.Title);
        var query = new MultiIndexQuery<IRemoteText>().FullText(x => x.Body, "rabbit");
        if (paged)
            Assert.AreEqual("A", (await repository.QueryPageAsync(x => x.Body.FullText("rabbit"), 1, order: order)).Items.Single().Title);
        else
            Assert.HasCount(3, (await repository.SearchIndexesAsync(query).ToGroupsAsync()).Combined);
        await writer.DeleteAsync(seed[0]);
        adapter.OmitChanges = true;
        var pages = adapter.Pages;
        if (paged)
        {
            var first = await repository.QueryPageAsync(x => x.Body.FullText("rabbit"), 1, order: order);
            Assert.AreEqual("B", first.Items.Single().Title);
            Assert.IsNotNull(first.NextToken);
            var next = await repository.QueryPageAsync(x => x.Body.FullText("rabbit"), 1, first.NextToken, order: order);
            Assert.AreEqual("C", next.Items.Single().Title);
        }
        else
        {
            var result = await repository.SearchIndexesAsync(query).ToGroupsAsync();
            CollectionAssert.AreEquivalent(new[] { "B", "C" }, result.Combined.Select(hit => hit.Entity.Title).ToArray());
        }
        Assert.AreEqual(pages + 1, adapter.Pages);
    }

    [TestMethod]
    public async Task TrackedSearch_KeyedRecoveryPolicyCanDeclineRepair()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new SearchBatchStore(store);
        await using var host = await Host(adapter);
        await using var writer = Client(host, "parent-a");
        var row = await writer.SaveAsync(new RemotePerson { Name = "old" });
        var policy = new DeclineRemoteRecovery();
        await using var services = new ServiceCollection()
            .AddKeyedSingleton<IIndexRecoveryPolicy>("players", policy)
            .AddTcpRepository(SearchOptions(host), "players")
            .BuildServiceProvider();
        var reader = services.GetRequiredKeyedService<IRepository<IRemotePerson>>("players");
        await reader.InitializeAsync();
        Assert.IsNotNull(await reader.SearchFirstAsync(x => x.Name == "old"));
        await writer.DeleteAsync(row);
        adapter.OmitChanges = true;
        var pages = adapter.Pages;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await reader.SearchFirstAsync(x => x.Name == "old"));
        Assert.AreEqual(1, policy.Attempts);
        Assert.AreEqual(pages, adapter.Pages);
        Assert.IsNull(await reader.SearchFirstAsync(x => x.Name == "old"));
    }

    private sealed class DeclineRemoteRecovery : IIndexRecoveryPolicy
    {
        internal int Attempts;
        public bool ShouldRecover(IndexRecoveryKind kind, int attempt)
        {
            Assert.AreEqual(IndexRecoveryKind.Remote, kind);
            Assert.AreEqual(1, attempt);
            Interlocked.Increment(ref Attempts);
            return false;
        }
    }

    private sealed class SearchBatchStore(IEncodedEnvelopeStore inner) : IEncodedEnvelopeStore
    {
        internal volatile bool OmitChanges;
        internal volatile bool Drop;
        internal volatile byte[]? Replay;
        internal volatile byte[]? LastPayload;
        internal int Pages;
        public EncodedStoreCapabilities Capabilities => inner.Capabilities;
        public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken token = default)
        {
            var response = await inner.ExecuteAsync(request, token);
            if (request.Command == EncodedStoreCommand.Enumerate) Interlocked.Increment(ref Pages);
            if (OmitChanges && request.Command == EncodedStoreCommand.Changes) return response with { Records = [] };
            if (request.Command != EncodedStoreCommand.GetMany) return response;
            if (response.Records is [var item])
            {
                LastPayload = item.Payload;
                if (Replay is { } old) return response with { Records = [item with { Payload = old }] };
            }
            return response with { Records = response.Records!.Reverse().Skip(Drop ? 1 : 0).ToArray() };
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestMethod]
    public async Task TrackedSearch_ExpiredHistoryRebuildsTheIndexAndPreservesGlobalBounds()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root, retainedChangeCount: 3);
        var adapter = new RecordTestStore(store);
        await using var host = await Host(adapter);
        await using var writer = Client(host, "parent-a");
        var row = await writer.SaveAsync(new RemotePerson { Name = "first", Score = 1 });
        await using var reader = new TcpRepository<IRemotePerson>(SearchOptions(host) with
            { MaximumSnapshotRecords = 2, MaximumSnapshotBytes = 4096 });
        await reader.InitializeAsync();
        row.Score = 7;
        await writer.SaveAsync(row);
        var second = await writer.SaveAsync(new RemotePerson { Name = "second", Score = 2 });
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        Assert.IsNull(await reader.SearchFirstAsync(p => p.Score == 1));
        Assert.AreEqual("first", (await reader.SearchFirstAsync(p => p.Score == 7))!.Name);
        Assert.AreEqual(1, calls.Count(x => x.Command == EncodedStoreCommand.Enumerate));
        second.Name = new string('x', 8192);
        second = await writer.SaveAsync(second);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await reader.SearchFirstAsync(p => p.Score == 7));
        await writer.DeleteAsync(second);
        Assert.IsNotNull(await reader.SearchFirstAsync(p => p.Score == 7));
        await writer.SaveManyAsync([new RemotePerson { Name = "a" }, new RemotePerson { Name = "b" }]);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await reader.SearchFirstAsync(p => p.Score == 7));
    }
}
