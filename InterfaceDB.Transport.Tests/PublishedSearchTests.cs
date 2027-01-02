// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    [TestMethod]
    [DoNotParallelize]
    public async Task PublishedSearch_AnotherClientCanFinishWhileTheFirstEvaluatesTheSameGeneration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        using var probe = new PausingIndexes();
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, fixture.Data,
            search: new() { IndexFactory = probe, MaximumCachedPartitions = 1 }));
        var connection = fixture.Client(host, "admin");
        await using var a = OpenUpdating(connection);
        await using var b = OpenUpdating(connection);
        var originals = await a.SaveManyAsync(Enumerable.Range(0, 6)
            .Select(i => new RemotePerson { Name = $"row-{i}", Score = i }), token);
        Assert.AreEqual(2, (await a.SearchFirstAsync(x => x.Score == 2, token))!.Score);
        Assert.AreEqual(3, (await b.SearchFirstAsync(x => x.Score == 3, token))!.Score);
        int built = probe.Created;
        probe.Arm();
        var first = a.SearchManyAsync(x => x.Score >= 1, token).ToListAsync(token).AsTask();
        try
        {
            await probe.Entered.Task.WaitAsync(token);
            var second = await b.SearchManyAsync(x => x.Score >= 4, token).ToListAsync(token)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.IsFalse(first.IsCompleted);
            Assert.AreEqual(built, probe.Created, "Both clients must read the same published index.");
            CollectionAssert.AreEquivalent(new[] { 4, 5 }, second.Select(x => x.Score).ToArray());
        }
        finally { probe.Release.Set(); }
        CollectionAssert.AreEquivalent(new[] { 1, 2, 3, 4, 5 }, (await first).Select(x => x.Score).ToArray());

        originals[0].Score = 9;
        originals[0].Name = null!;
        await a.SaveAsync(originals[0], token);
        await a.DeleteAsync(originals[5], token);
        var refreshed = await b.SearchManyAsync(x => x.Score >= 4, token).ToListAsync(token);
        CollectionAssert.AreEquivalent(new[] { 4, 9 }, refreshed.Select(x => x.Score).ToArray());
        Assert.AreEqual(9, (await a.SearchFirstAsync(x => x.Name == null, token))!.Score);
        Assert.IsNull(await b.SearchFirstAsync(x => x.Score == 5, token));
    }

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(1, true)]
    [DataRow(40, false)]
    [DataRow(40, true)]
    public async Task PublishedSearch_SelectiveRefreshChecksTiesChangesNullsAndDeletion(int edits, bool selective)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        using var probe = new PausingIndexes();
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, fixture.Data,
            search: new() { IndexFactory = probe, RetainUnchangedIndexEntries = selective }));
        var client = fixture.Client(host, "admin");
        await using var writer = OpenUpdating(client);
        await using var reader = OpenUpdating(client);
        for (var batch = 0; batch < 4; batch++)
            await writer.SaveManyAsync(Enumerable.Range(48 * batch, 48)
                .Select(i => new RemotePerson { Name = "tied", Score = i }), token);
        var all = await reader.SearchManyAsync(x => x.Name == "tied", token).ToListAsync(token);
        Assert.HasCount(192, all);
        var first = all[0].Envelope!.EnvelopeCacheKey;
        var changed = all.Take(edits).ToArray();
        foreach (var row in changed) row.Score += 1000;
        var before = (probe.Created, probe.StringAdds, probe.StringRemoves);
        var saved = await writer.SaveManyAsync(changed, token);
        var updated = await reader.SearchManyAsync(x => x.Name == "tied", token).ToListAsync(token);
        Assert.AreEqual(before.Created, probe.Created, "This must be an incremental refresh.");
        Assert.AreEqual(selective ? 0 : edits, probe.StringAdds - before.StringAdds);
        Assert.AreEqual(selective ? 0 : edits, probe.StringRemoves - before.StringRemoves);
        Assert.AreEqual(edits, updated.Count(x => x.Score >= 1000));
        CollectionAssert.AreEquivalent(all.Select(x => x.Score).ToArray(), updated.Select(x => x.Score).ToArray());
        if (selective) Assert.AreEqual(first, updated[0].Envelope!.EnvelopeCacheKey);
        Assert.AreEqual(updated[0].Envelope!.EnvelopeCacheKey,
            (await reader.SearchFirstAsync(x => x.Name == "tied", token))!.Envelope!.EnvelopeCacheKey);

        var nullable = saved[0];
        nullable.Name = null!;
        nullable = await writer.SaveAsync(nullable, token);
        Assert.AreEqual(first, (await reader.SearchFirstAsync(x => x.Name == null, token))!.Envelope!.EnvelopeCacheKey);
        nullable.Name = "restored";
        nullable = await writer.SaveAsync(nullable, token);
        Assert.IsNull(await reader.SearchFirstAsync(x => x.Name == null, token));
        Assert.AreEqual(first, (await reader.SearchFirstAsync(x => x.Name == "restored", token))!.Envelope!.EnvelopeCacheKey);
        Assert.IsTrue(await writer.DeleteAsync(nullable, token));
        if (edits > 1) await writer.SaveManyAsync(saved.Skip(1), token);
        Assert.IsNull(await reader.SearchFirstAsync(x => x.Name == "restored", token));
        Assert.HasCount(191, await reader.SearchManyAsync(x => x.Name == "tied", token).ToListAsync(token));
    }

    private sealed class OverlapProbe : IIndexStatistics
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        public int? EstimateIntersection(in IndexIntersection intersection)
        {
            Interlocked.Increment(ref _calls);
            return Math.Min(intersection.LeftCount, intersection.RightCount); // Assume complete overlap.
        }
    }

    [TestMethod]
    public async Task PublishedSearch_HostAndClientUseIndependentStatisticsAndRecheckBothFilters()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        var server = new OverlapProbe();
        var client = new OverlapProbe();
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, fixture.Data,
            search: new() { IndexStatistics = server }));
        var connection = fixture.Client(host, "admin");
        await using var db = OpenUpdating(connection);
        for (var batch = 0; batch < 12; batch++)
            await db.SaveManyAsync(Enumerable.Range(batch * 48, 48)
                .Select(i => new RemotePerson { Name = i % 2 == 0 ? "even" : "odd", Score = i }), token);

        var expected = Enumerable.Range(288, 288).Where(i => i % 2 == 0).ToArray();
        var remote = await db.SearchManyAsync(x => x.Name == "even" && x.Score >= 288, token).ToListAsync(token);
        CollectionAssert.AreEquivalent(expected, remote.Select(x => x.Score).ToArray());
        var calls = server.Calls;
        Assert.IsTrue(calls > 0);

        await using var local = new TcpRepository<IRemotePerson>(new()
        {
            Connection = connection with { UseConnectionLogin = true, UseDiscoveryLogin = true },
            Contract = new TcpRepositoryTests.PersonConfig(), RuntimeTypes = new(typeof(RemotePerson)),
            UseServerSearch = false, UseChangeTrackingForSearches = true, IndexStatistics = client,
            StoragePolicy = new() { ObjectCacheMode = StorageObjectCacheMode.MetadataOnly }
        });
        var retained = await local.SearchManyAsync(x => x.Name == "even" && x.Score >= 288, token).ToListAsync(token);
        CollectionAssert.AreEquivalent(expected, retained.Select(x => x.Score).ToArray());
        Assert.IsTrue(client.Calls > 0);
        Assert.AreEqual(calls, server.Calls);
    }

    private sealed class PausingIndexes : IPropertyIndexFactory, IDisposable
    {
        internal int Created;
        internal int StringAdds, StringRemoves;
        private int _armed;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Release { get; } = new(false);
        internal void Arm() => Volatile.Write(ref _armed, 1);
        public IPropertyIndex Create(Type type, IndexFeatures features)
        {
            Interlocked.Increment(ref Created);
            return new PausingIndex(ManagedPropertyIndexFactory.Instance.Create(type, features), BeforeQuery, this);
        }
        private void BeforeQuery()
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0) return;
            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(12))) throw new TimeoutException("The second query did not finish.");
        }
        public void Dispose() => Release.Dispose();
    }

    private sealed class PausingIndex(IPropertyIndex inner, Action query, PausingIndexes counters) : IPropertyIndex
    {
        public void Add(object value, string key)
        {
            if (value is string) Interlocked.Increment(ref counters.StringAdds);
            inner.Add(value, key);
        }
        public void Remove(object value, string key)
        {
            if (value is string) Interlocked.Increment(ref counters.StringRemoves);
            inner.Remove(value, key);
        }
        public void BeginBulkLoad() => inner.BeginBulkLoad();
        public void CompleteBulkLoad() => inner.CompleteBulkLoad();
        public void Clear() => inner.Clear();
        public void Dispose() => inner.Dispose();
        public bool TryNormalizeValue(object value, out object normalized) => inner.TryNormalizeValue(value, out normalized);
        public HashSet<string>? BorrowExact(object value) { query(); return inner.BorrowExact(value); }
        public HashSet<string>? Search(SearchComparisonOperator op, object value) { query(); return inner.Search(op, value); }
        public HashSet<string>? SearchRange(ObjectRangeQuery range) { query(); return inner.SearchRange(range); }
        public int? EstimateCount(SearchComparisonOperator op, object value) { query(); return inner.EstimateCount(op, value); }
        public int? EstimateRange(ObjectRangeQuery range) { query(); return inner.EstimateRange(range); }
        public bool TryIntersect(HashSet<string> target, int total, SearchComparisonOperator op, object value)
            => inner.TryIntersect(target, total, op, value);
        public bool TryIntersect(HashSet<string> target, int total, ObjectRangeQuery range)
            => inner.TryIntersect(target, total, range);
    }
}
