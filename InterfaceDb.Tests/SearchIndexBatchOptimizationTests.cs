// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Relationships;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class SearchIndexBatchOptimizationTests
{
    [TestMethod]
    [DataRow(StorageObjectCacheMode.StrongObject)]
    [DataRow(StorageObjectCacheMode.WeakObject)]
    [DataRow(StorageObjectCacheMode.MetadataOnly)]
    public async Task CachedEditsMergeWithIndexCandidatesWithoutAStorageScan(StorageObjectCacheMode mode)
    {
        var records = Enumerable.Range(0, 200).Select(i => new DerivedRecord
            { Id = i.ToString(), Group = i == 1 ? "match" : "other", Label = i == 1 ? "match" : "other" }).ToArray();
        var repository = new CachedRepository(records);
        await using var manager = new SearchIndexManager<Record>(repository, StoragePolicy.Default with { ObjectCacheMode = mode });
        await manager.InitializeAsync();
        var initialScans = repository.Enumerations;
        // Both records move across the saved index boundary. A third, uncached result
        // still comes from the index. Only two objects need cache predicate checks.
        repository.CachedKeys.UnionWith(["0", "1"]);
        records[0].Group = records[0].Label = "match";
        records[1].Group = records[1].Label = "other";
        await manager.SaveAsync(new DerivedRecord { Id = "remote", Group = "match", Label = "match" });
        var plan = manager.ExplainSearch(r => r.Group == "match");
        Assert.IsTrue(plan.UsesIndexes);
        Assert.IsTrue(plan.RechecksCachedObjects);
        Assert.IsNull(plan.FallbackReason);
        CollectionAssert.AreEquivalent(new[] { "0", "remote" },
            (await Collect(manager.SearchAsync(r => r.Group == "match"))).Select(r => r.Id).ToArray());
        CollectionAssert.AreEquivalent(new[] { "0", "remote" },
            (await Collect(manager.SearchAsync<DerivedRecord>(r => r.Label == "match"))).Select(r => r.Id).ToArray());
        Assert.AreEqual(initialScans, repository.Enumerations);
        Assert.AreEqual(2, repository.PhysicalReads);
        Assert.IsTrue(await manager.DeleteAsync(records[0]));
        CollectionAssert.AreEquivalent(new[] { "remote" },
            (await Collect(manager.SearchAsync(r => r.Group == "match"))).Select(r => r.Id).ToArray());
    }

    [TestMethod]
    public async Task ExplainReportsIndexFailureWithoutTelemetryAndMatchesExecution()
    {
        var repository = new MemoryRepository(CreateRecords(100));
        await using var manager = CreateManager(repository);
        await manager.InitializeAsync();
        Assert.IsTrue(manager.ExplainSearch(r => r.Group == "new").UsesIndexes);
        repository.AfterWrite = record => record.ThrowOnGroupRead = true;
        var saved = await manager.SaveAsync(new Record { Id = "new", Group = "new" });
        saved.ThrowOnGroupRead = false;
        var plan = manager.ExplainSearch(r => r.Group == "new");
        Assert.IsFalse(plan.UsesIndexes);
        StringAssert.Contains(plan.FallbackReason!, "Index maintenance failed");
        var initialScans = repository.Enumerations;
        Assert.HasCount(1, await Collect(manager.SearchAsync(r => r.Group == "new")));
        Assert.AreEqual(initialScans + 1, repository.Enumerations);
    }

    [TestMethod]
    public async Task CustomProviderWithoutCacheCapabilityExplainsItsSafeFallback()
    {
        var repository = new MemoryRepository(CreateRecords(100));
        await using var manager = new SearchIndexManager<Record>(repository,
            StoragePolicy.Default with { ObjectCacheMode = StorageObjectCacheMode.StrongObject });
        await manager.InitializeAsync();
        var plan = manager.ExplainSearch(r => r.Group == "group");
        Assert.IsFalse(plan.UsesIndexes);
        StringAssert.Contains(plan.FallbackReason!, "cache-only enumeration");
        Assert.HasCount(100, await Collect(manager.SearchAsync(r => r.Group == "group")));
    }

    [TestMethod]
    public async Task OneStorageCachedTypeDoesNotDisableIndexesForOtherTypes()
    {
        var repository = new CachedRepository(CreateRecords(200));
        await using var manager = CreateManager(repository);
        await manager.InitializeAsync();
        var cached = await manager.SaveAsync(new CachedRecord { Id = "cached", Group = "initial" });
        repository.CachedKeys.Add("cached");
        cached.Group = "edited";
        Assert.IsTrue(manager.ExplainSearch(r => r.Group == "unrelated").UsesIndexes);
        var scans = repository.Enumerations;
        Assert.HasCount(1, await Collect(manager.SearchAsync(r => r.Group == "edited")));
        Assert.IsEmpty(await Collect(manager.SearchAsync(r => r.Group == "unrelated")));
        Assert.IsTrue(await manager.DeleteAsync(cached));
        Assert.IsTrue(manager.ExplainSearch(r => r.Group == "unrelated").UsesIndexes);
        Assert.IsEmpty(await Collect(manager.SearchAsync(r => r.Group == "edited")));
        Assert.AreEqual(scans, repository.Enumerations);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task StrongObjectCostReflectsWhetherTheProviderCopiesObjects(bool isolated)
    {
        var data = Enumerable.Range(0, 2_048).Select(i => new Record
        {
            Id = $"row-{i}", Group = i % 2 == 0 ? "one" : "two",
            PrefixOnly = i % 3 == 0 ? "keep" : "skip"
        }).ToArray();
        MemoryRepository repository = isolated ? new IsolatedRepository(data) : new CachedRepository(data);
        await using var manager = new SearchIndexManager<Record>(repository,
            StoragePolicy.Default with { ObjectCacheMode = StorageObjectCacheMode.StrongObject });
        await manager.InitializeAsync();
        var scans = repository.Enumerations;
        var reads = repository.PhysicalReads;
        var plan = manager.ExplainSearch(r => r.Group == "one" && r.PrefixOnly == "skip");
        Assert.AreEqual(isolated, plan.PlanText.Contains("Intersection", StringComparison.Ordinal), plan.PlanText);
        Assert.AreEqual(!isolated, plan.RechecksCachedObjects);
        var results = await Collect(manager.SearchAsync(r => r.Group == "one" && r.PrefixOnly == "skip"));
        CollectionAssert.AreEqual(data.Where(r => r.Group == "one" && r.PrefixOnly == "skip").Select(r => r.Id).ToArray(),
            results.Select(r => r.Id).ToArray());
        Assert.AreEqual(isolated ? results.Count : data.Length / 2, repository.PhysicalReads - reads);
        Assert.AreEqual(scans, repository.Enumerations);
    }

    [TestMethod]
    public async Task IndexedTextFiltersUseCurrentCultureAndTheLatestCommittedValues()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            var inputs = new[] { "éclair", "e\u0301clair", "café", "cafe\u0301", "tea", "Éclair" };
            var repository = new IsolatedRepository(inputs.Select((text, i) => new Record
                { Id = i.ToString(), Group = "example", Text = text }));
            await using var manager = CreateManager(repository);
            await manager.InitializeAsync();
            var scans = repository.Enumerations;
            Assert.IsTrue(manager.ExplainSearch(row => row.Text.StartsWith("é")).UsesIndexes);
            StringAssert.Contains(manager.ExplainSearch(row => row.Text.EndsWith("é")).PlanText, "current-culture");
            var prefix = await Collect(manager.SearchAsync(row => row.Text.StartsWith("é")));
            var suffix = await Collect(manager.SearchAsync(row => row.Text.EndsWith("é")));
            CollectionAssert.AreEquivalent(inputs.Where(text => text.StartsWith("é", StringComparison.CurrentCulture)).ToArray(),
                prefix.Select(row => row.Text).ToArray());
            CollectionAssert.AreEquivalent(inputs.Where(text => text.EndsWith("é", StringComparison.CurrentCulture)).ToArray(),
                suffix.Select(row => row.Text).ToArray());
            Assert.AreEqual(scans, repository.Enumerations);
            Assert.AreEqual(prefix.Count + suffix.Count, repository.PhysicalReads);
            var changed = await manager.SaveAsync(new Record { Id = "4", Group = "example", Text = "école" });
            Assert.HasCount(prefix.Count + 1, await Collect(manager.SearchAsync(row => row.Text.StartsWith("é"))));
            Assert.IsTrue(await manager.DeleteAsync(changed));
            Assert.HasCount(prefix.Count, await Collect(manager.SearchAsync(row => row.Text.StartsWith("é"))));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
                await Collect(manager.SearchAsync(row => row.Text.StartsWith("é"), cancelled.Token)));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
    }

    [TestMethod]
    public async Task IndexedTextPreservesNullSemanticsAndLeavesUncoveredQueriesOnTheScanPath()
    {
        var rows = new[] { new Record { Id = "a", Group = "a", Text = null! } };
        var repository = new IsolatedRepository(rows);
        await using var manager = CreateManager(repository);
        await manager.InitializeAsync();
        await Assert.ThrowsExactlyAsync<NullReferenceException>(async () =>
            await Collect(manager.SearchAsync(row => row.Text.EndsWith("a"))));
        var captured = "a";
        Assert.IsFalse(manager.ExplainSearch(row => row.Text.StartsWith(captured)).UsesIndexes);
        Assert.IsFalse(manager.ExplainSearch(row => row.Text.EndsWith("")).UsesIndexes);
        Assert.IsFalse(manager.ExplainSearch(row => row.Group.StartsWith("a")).UsesIndexes);
        Assert.IsFalse(manager.ExplainSearch(row => row.PrefixOnly.EndsWith("a")).UsesIndexes);
        await using var mutable = CreateManager(new CachedRepository(CreateRecords(5)));
        await mutable.InitializeAsync();
        Assert.IsFalse(mutable.ExplainSearch(row => row.Text.EndsWith("a")).UsesIndexes);
    }

    [TestMethod]
    public async Task IndexedFirstResultDoesNotPrefetchABatch()
    {
        var repository = new BatchRepository(CreateRecords(150));
        await using var manager = CreateManager(repository);
        await manager.InitializeAsync();
        await foreach (var row in manager.SearchAsync(row => row.Group == "group"))
        {
            Assert.IsNotNull(row.Envelope);
            break;
        }

        Assert.AreEqual(1, repository.PhysicalReads);
        Assert.IsEmpty(repository.BatchSizes);
    }

    [TestMethod]
    public async Task FullIndexedSearchUsesBoundedBatchesAndKeepsResidualFiltering()
    {
        var repository = new BatchRepository(CreateRecords(150));
        await using var manager = CreateManager(repository);
        await manager.InitializeAsync();
        var rows = await Collect(manager.SearchAsync(row => row.Group == "group" && row.Number % 2 == 0));

        CollectionAssert.AreEquivalent(Enumerable.Range(0, 150).Where(number => number % 2 == 0).ToArray(),
            rows.Select(row => row.Number).ToArray());
        Assert.AreEqual(1, repository.PhysicalReads);
        CollectionAssert.AreEqual(new[] { 64, 64, 21 }, repository.BatchSizes);
        Assert.IsTrue(rows.All(row => row.Envelope is not null));
    }

    [TestMethod]
    public async Task RuntimeImplementationSearchUsesTheSameBoundedPath()
    {
        var records = Enumerable.Range(0, 130).Select(number => new DerivedRecord
        {
            Id = number.ToString(),
            Group = "group",
            Number = number,
            Label = "derived"
        });
        var repository = new BatchRepository(records);
        await using var manager = CreateManager(repository);
        await manager.InitializeAsync();
        var rows = await Collect(manager.SearchAsync<DerivedRecord>(row => row.Label == "derived"));

        Assert.HasCount(130, rows);
        Assert.AreEqual(1, repository.PhysicalReads);
        CollectionAssert.AreEqual(new[] { 64, 64, 1 }, repository.BatchSizes);
        Assert.IsTrue(rows.All(row => row is DerivedRecord));
    }

    [TestMethod]
    public async Task ExistingProvidersRetainSingleReadFallback()
    {
        var repository = new MemoryRepository(CreateRecords(80));
        await using var manager = CreateManager(repository);
        await manager.InitializeAsync();
        var rows = await Collect(manager.SearchAsync(row => row.Group == "group"));

        Assert.HasCount(80, rows);
        Assert.AreEqual(80, repository.PhysicalReads);
    }

    [TestMethod]
    public async Task CancellationAfterFirstResultStopsBeforeBatchIo()
    {
        var repository = new BatchRepository(CreateRecords(150));
        await using var manager = CreateManager(repository);
        await manager.InitializeAsync();
        using var cancellation = new CancellationTokenSource();
        await using var iterator = manager.SearchAsync(row => row.Group == "group", cancellation.Token).GetAsyncEnumerator();
        Assert.IsTrue(await iterator.MoveNextAsync());
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => iterator.MoveNextAsync().AsTask());
        Assert.AreEqual(1, repository.PhysicalReads);
        Assert.IsEmpty(repository.BatchSizes);
    }

    [TestMethod]
    public async Task IndexRecovery_IncompleteBatchCannotEraseOrSilentlySkipLiveRecords()
    {
        var repository = new IncompleteRepository(CreateRecords(3));
        using var publication = new RelationshipPublication<Record>();
        publication.Bind(repository, static () => { });
        await using var manager = new SearchIndexManager<Record>(repository, StoragePolicy.Default, publication);
        await manager.InitializeAsync();

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Collect(manager.SearchAsync(x => x.Group == "group")));
        for (int id = 0; id < 3; id++)
            Assert.AreEqual(id, (await Collect(manager.SearchAsync(x => x.Number == id))).Single().Number);
    }

    [TestMethod]
    public async Task IndexRecovery_ResidualRejectionsDoNotReadOtherFieldsOrRepeatStorageReads()
    {
        var records = CreateRecords(6).ToArray();
        var repository = new IsolatedRepository(records);
        using var publication = new RelationshipPublication<Record>();
        publication.Bind(repository, static () => { });
        await using var manager = new SearchIndexManager<Record>(repository, StoragePolicy.Default, publication);
        await manager.InitializeAsync();
        foreach (var row in records) row.ThrowOnGroupRead = true;
        var matches = await Collect(manager.SearchAsync(x => x.Number >= 0 && x.Number % 2 == 0));
        Assert.HasCount(3, matches);
        Assert.AreEqual(6, repository.PhysicalReads);
    }

    [TestMethod]
    public async Task RuntimeTypeReplacementAndDeleteRemoveOnlyTheRelevantEntries()
    {
        var first = new DerivedRecord { Id = "one", Group = "group", Label = "first" };
        var survivor = new OtherRecord { Id = "two", Group = "group", Label = "second" };
        var repository = new BatchRepository(new Record[] { first, survivor });
        await using var manager = CreateManager(repository);
        await manager.InitializeAsync();
        var replacement = new OtherRecord { Id = "one", Group = "group", Label = "replacement" };
        await manager.SaveAsync(replacement);
        Assert.IsEmpty(await Collect(manager.SearchAsync<DerivedRecord>(row => row.Label == "first")));
        Assert.HasCount(1, await Collect(manager.SearchAsync<OtherRecord>(row => row.Label == "replacement")));

        Assert.IsTrue(await manager.DeleteAsync(replacement));
        Assert.IsEmpty(await Collect(manager.SearchAsync<OtherRecord>(row => row.Label == "replacement")));
        Assert.HasCount(1, await Collect(manager.SearchAsync<OtherRecord>(row => row.Label == "second")));
        Assert.HasCount(1, await Collect(manager.SearchAsync(row => row.Group == "group")));
    }

    [TestMethod]
    public async Task PassThroughSearchObservesMutableClosureAcrossRepeatedEnumeration()
    {
        var repository = new MemoryRepository(CreateRecords(6));
        var manager = new PassthroughIndexManager<Record>(repository);
        var minimum = 2;
        var query = manager.SearchAsync(row => row.Number > minimum);
        Assert.HasCount(3, await Collect(query));
        minimum = 4;
        Assert.HasCount(1, await Collect(query));
    }

    private static SearchIndexManager<Record> CreateManager(MemoryRepository repository)
        => new(repository, StoragePolicy.Default with { RaiseNotifications = false });

    private static IEnumerable<Record> CreateRecords(int count)
        => Enumerable.Range(0, count).Select(number => new Record
        {
            Id = number.ToString(),
            Group = "group",
            Number = number
        });

    private static async Task<List<T>> Collect<T>(IAsyncEnumerable<T> source)
    {
        var result = new List<T>();
        await foreach (var row in source) { result.Add(row); }
        return result;
    }

    private class Record : IStoredContract<Record>
    {
        private string _group = "";
        public required string Id { get; init; }
        [SearchIndex(SearchIndexMode.Exact)]
        public required string Group { get => ThrowOnGroupRead ? throw new InvalidOperationException("index getter") : _group; set => _group = value; }
        public bool ThrowOnGroupRead { get; set; }
        [SearchIndex] public int Number { get; init; }
        [SearchIndex(SearchIndexMode.Prefix | SearchIndexMode.Suffix)]
        public string Text { get; set; } = "example";
        [SearchIndex]
        public string PrefixOnly { get; init; } = "a";
        public IObjectEnvelope<Record>? Envelope { get; protected set; }
        public void Attach(IObjectEnvelope<Record> envelope) => Envelope = envelope;
    }

    private sealed class DerivedRecord : Record
    {
        [SearchIndex(SearchIndexMode.Exact)]
        public required string Label { get; set; }
    }

    private sealed class OtherRecord : Record
    {
        [SearchIndex(SearchIndexMode.Exact)]
        public required string Label { get; init; }
    }

    [StorageCached]
    private sealed class CachedRecord : Record { }

    private sealed class BatchRepository(IEnumerable<Record> records) : MemoryRepository(records), IBatchedEnvelopeRepository<Record>
    {
        public List<int> BatchSizes { get; } = new();
        public ValueTask<IReadOnlyList<IObjectEnvelope<Record>>> GetPhysicalManyAsync(
            IReadOnlyList<string> physicalStorageKeys, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BatchSizes.Add(physicalStorageKeys.Count);
            IReadOnlyList<IObjectEnvelope<Record>> result = physicalStorageKeys.Where(Envelopes.ContainsKey)
                .Select(key => Envelopes[key]).ToArray();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class IncompleteRepository(IEnumerable<Record> records)
        : IsolatedRepository(records), IBatchedEnvelopeRepository<Record>
    {
        public ValueTask<IReadOnlyList<IObjectEnvelope<Record>>> GetPhysicalManyAsync(
            IReadOnlyList<string> physicalStorageKeys, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<IObjectEnvelope<Record>>>([]);
    }

    private class IsolatedRepository(IEnumerable<Record> records) : MemoryRepository(records), ICachedEnvelopeSource<Record>
    {
        public bool IsolatesCachedReads => true;
        public IEnumerable<KeyValuePair<string, Record>> EnumerateCachedObjects() =>
            throw new AssertFailedException("Isolated providers should not scan live objects.");
    }

    private sealed class CachedRepository(IEnumerable<Record> records) : MemoryRepository(records), ICachedEnvelopeSource<Record>
    {
        public HashSet<string> CachedKeys { get; } = new();
        public IEnumerable<KeyValuePair<string, Record>> EnumerateCachedObjects()
        {
            foreach (var key in CachedKeys)
                if (Envelopes.TryGetValue(key, out var envelope) && envelope.ObjectInstance is { } instance)
                    yield return new(key, instance);
        }
    }

    private class MemoryRepository : IEnvelopeRepository<Record>
    {
        protected readonly Dictionary<string, IObjectEnvelope<Record>> Envelopes = new(StringComparer.Ordinal);
        public int PhysicalReads { get; private set; }
        public int Enumerations { get; private set; }
        public Action<Record>? AfterWrite { get; set; }
        public IReaderAndWriter<Record> ReaderAndWriter => throw new NotSupportedException();

        public MemoryRepository(IEnumerable<Record> records)
        {
            foreach (var record in records) { Store(record); }
        }

        private void Store(Record record)
        {
            var envelope = new FileObjectEnvelope<Record>
            {
                EnvelopeCacheKey = record.Id,
                VersionTag = "1.0.0",
                ObjectInstance = record,
                ImplementationTypeName = record.GetType().AssemblyQualifiedName,
                State = StorageObjectState.Active
            };
            record.Attach(envelope);
            Envelopes[record.Id] = envelope;
        }

        public bool Exists(string storageKey) => Envelopes.ContainsKey(storageKey);
        public bool TryGet(string storageKey, out IReadOnlyList<IObjectEnvelope<Record>> envelopes)
        {
            envelopes = Envelopes.TryGetValue(storageKey, out var envelope) ? [envelope] : [];
            return envelopes.Count != 0;
        }

        public ValueTask InitializeAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask<IObjectEnvelope<Record>?> GetPhysicalAsync(string physicalStorageKey, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PhysicalReads++;
            Envelopes.TryGetValue(physicalStorageKey, out var envelope);
            return ValueTask.FromResult(envelope);
        }

        public async IAsyncEnumerable<IObjectEnvelope<Record>> GetAsync(string storageKey, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var envelope = await GetPhysicalAsync(storageKey, cancellationToken);
            if (envelope is not null) { yield return envelope; }
        }

        public async IAsyncEnumerable<IObjectEnvelope<Record>> EnumerateAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Enumerations++;
            foreach (var envelope in Envelopes.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return envelope;
            }
            await Task.CompletedTask;
        }

        async IAsyncEnumerable<IObjectEnvelope<Record>> IEnvelopeRepository<Record>.EnumerateByImplementationTypeAsync<TImplementation>([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var envelope in EnumerateAsync(cancellationToken))
            {
                if (envelope.ObjectInstance is TImplementation) { yield return envelope; }
            }
        }

        public ValueTask<Record> WriteAsync(Record contractInstance, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Store(contractInstance);
            AfterWrite?.Invoke(contractInstance);
            return ValueTask.FromResult(contractInstance);
        }

        public ValueTask<bool> DeleteAsync(Record contractInstance, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Envelopes.Remove(contractInstance.Id));

        public IContractSubscription SubscribeToAdded(Func<IObjectEnvelope<Record>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null) => new Subscription();
        public IContractSubscription SubscribeToRemoved(Func<IObjectEnvelope<Record>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null) => new Subscription();
        public IContractSubscription SubscribeToStored(Func<IObjectEnvelope<Record>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null) => new Subscription();
        public IContractSubscription SubscribeToDeleted(Func<IObjectEnvelope<Record>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null) => new Subscription();
        public ValueTask ContractAdded(IObjectEnvelope<Record> @event, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ContractRemoved(IObjectEnvelope<Record> @event, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ContractStored(IObjectEnvelope<Record> @event, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ContractDeleted(IObjectEnvelope<Record> @event, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class Subscription : IContractSubscription
    {
        public bool IsDisposed { get; private set; }
        public void Dispose() => IsDisposed = true;
    }
}
