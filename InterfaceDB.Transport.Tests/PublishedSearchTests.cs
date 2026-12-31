using InterfaceDB.Engine.Indexes;
using InterfaceDB.Networking.Tcp;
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

    private sealed class PausingIndexes : IPropertyIndexFactory, IDisposable
    {
        internal int Created;
        private int _armed;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Release { get; } = new(false);
        internal void Arm() => Volatile.Write(ref _armed, 1);
        public IPropertyIndex Create(Type type, IndexFeatures features)
        {
            Interlocked.Increment(ref Created);
            return new PausingIndex(ManagedPropertyIndexFactory.Instance.Create(type, features), BeforeQuery);
        }
        private void BeforeQuery()
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0) return;
            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(12))) throw new TimeoutException("The second query did not finish.");
        }
        public void Dispose() => Release.Dispose();
    }

    private sealed class PausingIndex(IPropertyIndex inner, Action query) : IPropertyIndex
    {
        public void Add(object value, string key) => inner.Add(value, key);
        public void Remove(object value, string key) => inner.Remove(value, key);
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
