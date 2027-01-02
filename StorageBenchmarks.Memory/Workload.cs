// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Repositories.Notifications;
using Microsoft.Extensions.Caching.Memory;

namespace InterfaceDB.Development.Benchmarks.Memory;

internal sealed record Sample(string Operation, int Calls, int Objects, double AckMs, double P50Us, double P95Us,
    long? Pending, double? FlushMs, long AllocatedBytes, int Workers);

internal sealed class Series(string name, int rows)
{
    public string Name => name;
    public int Rows => rows;
    public bool ScalarSnapshots { get; set; }
    public bool? SharedImmutableField { get; set; }
    public int? ExtensionBytes { get; set; }
    public double? OpenMs { get; set; }
    public long? RetainedManagedBytes { get; set; }
    public long? WarmRetainedManagedBytes { get; set; }
    public long? ServerBytes { get; set; }
    public double? RestartMs { get; set; }
    public int? Recovered { get; set; }
    public string? Barrier { get; set; }
    public int? Notifications { get; set; }
    public double? NotificationTailMs { get; set; }
    public int? DeliveryWindow { get; set; }
    public double? SetupMs { get; set; }
    public string? ProviderVersion { get; set; }
    public List<Sample> Samples { get; } = [];
    public int Verified { get; set; }
    public int BatchSize => rows < 512 ? 16 : 128;
    public string Build => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        File.ReadAllBytes(typeof(IRepository<>).Assembly.Location)))[..16];
    public string Environment => $"{RuntimeInformation.OSDescription} | {RuntimeInformation.FrameworkDescription}";

    public void Record(string operation, double[] us, int objects, double elapsed, long allocations,
        int workers = 1, long? pending = null, double? flush = null)
    {
        Array.Sort(us);
        double P(double percentile) => us[(int)Math.Ceiling(us.Length * percentile) - 1];
        Samples.Add(new(operation, us.Length, objects, elapsed, P(.5), P(.95), pending, flush, allocations, workers));
    }
    public void Save(string folder)
    {
        Directory.CreateDirectory(folder);
        using var output = new FileStream(Path.Combine(folder, name + ".json"), FileMode.CreateNew);
        JsonSerializer.Serialize(output, this, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine($"{name}  {rows} rows  {Verified} verified  {Samples.Count} measurements");
    }
}

internal static class Workload
{
    private static long Bytes => GC.GetTotalAllocatedBytes(precise: true);
    private static double Ms(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    // Each row enters the store once. The three insert phases partition a single dataset.
    internal static async Task Run<T>(ITarget<T> db, Series run, Func<int, T> create, bool local,
        IQueries? queries = null, bool canRestart = false) where T : class, IFixtureModel
    {
        int n = run.Rows;
        int singles = Math.Min(n / 4, 512);
        int parallel = Math.Min(n / 4, 512);
        int batch = run.BatchSize;
        int reads = Math.Min(n, 1024);
        var items = Enumerable.Range(0, n).Select(create).ToArray();
        var expected = Enumerable.Range(0, n).Select(create).ToArray();
        var emptyKey = Data.Id(999999);
        var keys = items.Select(i => i.Values().Id).ToArray();
        var pages = items[singles..(n - parallel)].Chunk(batch).ToArray();
        var keyPages = keys.Chunk(batch).ToArray();
        // Pre-warm untimed operations on unrelated keys. These must also stay deleted after reopening.
        var warm = Enumerable.Range(800000, 32).Select(create).ToArray();
        foreach (var value in warm) await db.Put(value);
        foreach (var value in warm) Data.Check(await db.Get(value.Values().Id), value);
        foreach (var value in warm) await db.Delete(value);
        var warmBatch = Enumerable.Range(900000, 16).Select(create).ToArray();
        await db.PutMany(warmBatch);
        _ = await db.GetMany(warmBatch.Select(x => x.Values().Id).ToArray());
        foreach (var value in warmBatch) await db.Delete(value);
        await db.Flush();
        if (await db.Get(emptyKey) is not null) throw new InvalidDataException("Miss matched.");
        long retained = local ? GC.GetTotalMemory(true) : 0;
        long? server = await db.ResidentBytes();

        async Task Measure(string operation, int calls, int count, Func<int, ValueTask> action, int workers = 1, bool writes = false)
        {
            var samples = new double[calls];
            async Task Worker(int w)
            {
                if (db is IWorkerSelection selection) selection.BindWorker(w);
                for (int i = w; i < calls; i += workers)
                {
                    long start = Stopwatch.GetTimestamp();
                    await action(i);
                    samples[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                }
            }
            var initial = Bytes;
            var started = Stopwatch.GetTimestamp();
            if (workers == 1) await Worker(0);
            else await Task.WhenAll(Enumerable.Range(0, workers).Select(w => Task.Run(() => Worker(w))));
            var elapsed = Ms(started);
            var allocated = Bytes - initial;
            var pending = writes ? db.Pending : null;
            double? flush = null;
            if (writes)
            {
                if (db is IRemoteDelivery delivery) pending = await delivery.PendingChanges();
                await db.Flush();
                if (db.Pending is > 0) throw new InvalidDataException("Unflushed work.");
                if (canRestart) flush = Ms(started) - elapsed;
            }
            run.Record(operation, samples, count, elapsed, allocated, workers, pending, flush);
        }

        if (db is IRoundTripProbe probe)
            await Measure("ping", 96, 0, _ => probe.Ping());
        await Measure("insert", singles, singles, i => db.Put(items[i]), writes: true);
        await Measure("bulk-insert", pages.Length, n - singles - parallel, i => db.PutMany(pages[i]), writes: true);
        await Measure("insert-4", parallel, parallel, i => db.Put(items[n - parallel + i]), workers: 4, writes: true);
        if (local) run.RetainedManagedBytes = GC.GetTotalMemory(true) - retained;
        run.ServerBytes = (await db.ResidentBytes()) - server;

        var hits = new T?[reads];
        int At(int i) => (i * 197 + 31) % n;
        async ValueTask Hit(int i) => hits[i] = await db.Get(keys[At(i)]);
        foreach (int workers in new[] { 1, 4 })
        {
            await Measure(workers == 1 ? "get" : "get-4", reads, reads, Hit, workers);
            for (int i = 0; i < reads; i++) Data.Check(hits[i], expected[At(i)]);
        }
        // Same keys and worker as the first pass. Do not credit a four-worker
        // round with the effect of warming the cache.
        await Measure("get-repeat", reads, reads, Hit);
        for (int i = 0; i < reads; i++) Data.Check(hits[i], expected[At(i)]);
        await Measure("miss", reads, 0, async i => hits[i] = await db.Get(emptyKey));
        if (hits.Any(r => r is not null)) throw new InvalidDataException("Miss returned data.");
        // Buffer exactly one dataset and verify outside the interval. No timed checksum shortcut.
        var sets = new T[keyPages.Length][];
        await Measure("bulk-get", keyPages.Length, n, async i => sets[i] = await db.GetMany(keyPages[i]));
        int pos = 0;
        foreach (var set in sets)
            foreach (var actual in set) Data.Check(actual, expected[pos++]);
        if (pos != n) throw new InvalidDataException("Incomplete result.");
        run.Verified += pos;
        // Up to 1,024 already-read objects. Leave the full-store traversal separate.
        int hotPages = Math.Min(keyPages.Length, 1024 / batch);
        int hotCount = Math.Min(hotPages * batch, n);
        await Measure("bulk-get-repeat", hotPages, hotCount, async i => sets[i] = await db.GetMany(keyPages[i]));
        for (int i = 0; i < hotCount; i++) Data.Check(sets[i / batch][i % batch], expected[i]);
        // Release returned objects before measuring what the process retains. A weak
        // cache is allowed to lose its decoded owners during this untimed collection.
        Array.Clear(sets);
        if (local) run.WarmRetainedManagedBytes = GC.GetTotalMemory(true) - retained;

        if (queries is not null)
        {
            queries.CheckPlans();
            foreach (var query in Query.All)
            {
                var filter = query.Filter.Compile();
                var matches = expected.Cast<IIndexed>().Where(filter).ToDictionary(x => x.Id, x => x.Values());
                if (matches.Count == 0) throw new InvalidDataException($"Empty fixture for {query.Name}.");
                Data.CheckSet(await queries.Search(query), matches);
                int count = Math.Min(64, Math.Max(8, 4096 / matches.Count));
                var results = new IIndexed[count][];
                await Measure("search-" + query.Name, count, count * matches.Count, async i => results[i] = await queries.Search(query));
                foreach (var result in results) Data.CheckSet(result, matches);
            }
        }

        for (int i = 0; i < singles; i++)
        {
            items[i].Values().Version++; items[i].Values().Note += " edited";
            expected[i].Values().Version++; expected[i].Values().Note += " edited";
        }
        await Measure("update", singles, singles, i => db.Put(items[i]), writes: true);
        foreach (var page in pages)
            foreach (var item in page) item.Values().Version++;
        for (int i = singles; i < n - parallel; i++) expected[i].Values().Version++;
        await Measure("bulk-update", pages.Length, n - singles - parallel, i => db.PutMany(pages[i]), writes: true);
        int removed = Math.Min(n / 8, 128);
        await Measure("delete", removed, removed, i => db.Delete(items[n - i - 1]), writes: true);
        pos = 0;
        foreach (var page in keys[..(n - removed)].Chunk(batch))
            foreach (var actual in await db.GetMany(page)) Data.Check(actual, expected[pos++]);
        if (pos != n - removed) throw new InvalidDataException("Incomplete updates.");
        if (queries is not null)
        {
            foreach (var query in Query.All)
            {
                var matches = expected[..pos].Cast<IIndexed>().Where(query.Filter.Compile()).ToDictionary(x => x.Id, x => x.Values());
                Data.CheckSet(await queries.Search(query), matches);
            }
        }
        run.Verified += pos;
        foreach (var key in keys[(n - removed)..])
            if (await db.Get(key) is not null) throw new InvalidDataException("Stale deleted key.");
    }

    internal static async Task Local(string root, string output, string name, int rows)
    {
        var run = new Series(name, rows);
        if (rows < 128) throw new ArgumentOutOfRangeException(nameof(rows));
        if (name is "Dictionary" or "MemoryCache" or "ObjectDictionary" or "ObjectMemoryCache")
        {
            await using var db = new LocalCache(name.EndsWith("Dictionary", StringComparison.Ordinal)
                ? null : new MemoryCache(new MemoryCacheOptions()), objects: name.StartsWith("Object", StringComparison.Ordinal));
            await Run<IItem>(db, run, i => Data.Create<Item>(i), true);
        }
        else if (name.StartsWith("Indexed", StringComparison.Ordinal))
        {
            var reuse = run.ScalarSnapshots = name.StartsWith("IndexedScalar", StringComparison.Ordinal);
            var cache = Enum.Parse<StorageObjectCacheMode>(name[(reuse ? "IndexedScalar".Length : "Indexed".Length)..]);
            await using var db = await Targets.Open<IIndexed>(root, MemoryWriteMode.MemoryOnly, cache, reuseScalarSnapshots: reuse);
            await Run(db, run, i => Data.Create<Indexed>(i), true, Targets.Queries(db));
        }
        else if (name is "ScalarStrong" or "ScalarWeak")
        {
            run.ScalarSnapshots = true;
            var cache = name == "ScalarStrong" ? StorageObjectCacheMode.StrongObject : StorageObjectCacheMode.WeakObject;
            await using var db = await Targets.Open<IItem>(root, MemoryWriteMode.MemoryOnly, cache, reuseScalarSnapshots: true);
            await Run(db, run, i => Data.Create<Item>(i), true);
        }
        else
        {
            var events = name == "WithSubscribers";
            MemoryWriteMode? mode = name == "SegmentCore" ? null : events ? MemoryWriteMode.MemoryOnly : Enum.Parse<MemoryWriteMode>(name);
            if (mode is MemoryWriteMode.WriteBehind or MemoryWriteMode.WriteThrough) run.DeliveryWindow = 128;
            var start = Stopwatch.GetTimestamp();
            await using (var db = await Targets.Open<IItem>(root, mode, notifications: events))
            {
                run.OpenMs = Ms(start);
                if (events) await WithSubscribers(db, run);
                else await Run(db, run, i => Data.Create<Item>(i), true, canRestart: mode != MemoryWriteMode.MemoryOnly);
            }
            if (mode != MemoryWriteMode.MemoryOnly)
            {
                start = Stopwatch.GetTimestamp();
                await using var db = await Targets.Open<IItem>(root, mode);
                run.RestartMs = Ms(start);
                await VerifyRecovery(db.Repository, run);
            }
        }
        if (output.Length != 0) run.Save(output);
    }

    private static async Task WithSubscribers(RepositoryTarget<IItem> db, Series run)
    {
        var source = (IRepositoryNotifications<IItem>)db.Repository;
        int inserts = 0, changes = 0, deletes = 0;
        using var created = source.SubscribeCreated(_ => { Interlocked.Increment(ref inserts); return default; });
        using var changed = source.SubscribeChanged(_ => { Interlocked.Increment(ref changes); return default; }, _ => true);
        using var deleted = source.SubscribeDeleted(_ => { Interlocked.Increment(ref deletes); return default; });
        await Task.WhenAll(created.Ready, changed.Ready, deleted.Ready);
        await Run(db, run, i => Data.Create<Item>(i), true);
        long start = Stopwatch.GetTimestamp();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        foreach (var subscription in new[] { created, changed, deleted })
        {
            await subscription.WaitForIdleAsync(deadline.Token);
            if (subscription.Completion.IsCompleted) throw new InvalidDataException("Unexpected end of subscription.");
        }
        run.NotificationTailMs = Ms(start);
        if (inserts != run.Rows + 48 || changes != run.Rows - Math.Min(512, run.Rows / 4)
            || deletes != Math.Min(128, run.Rows / 8) + 48)
            throw new InvalidDataException($"Unexpected notifications {inserts}/{changes}/{deletes}.");
        run.Notifications = inserts + changes + deletes - 96;
    }

    internal static Dictionary<string, IFields> FinalState(Series run)
    {
        int n = run.Rows, singles = Math.Min(n / 4, 512), removed = Math.Min(n / 8, 128);
        var expected = Enumerable.Range(0, n - removed).Select(i =>
        {
            var value = Data.Create<Item>(i, i < n - singles ? 2 : 1);
            if (i < singles) value.Note += " edited";
            return value;
        }).ToDictionary(x => x.Id, x => x.Values());
        return expected;
    }

    internal static async Task VerifyRecovery(IRepository<IItem> db, Series run)
    {
        var expected = FinalState(run);
        var actual = await db.QueryManyAsync(_ => true).ToArrayAsync();
        Data.CheckSet(actual, expected);
        if (actual.Any(v => v.Envelope?.EnvelopeCacheKey != v.Id || v.Envelope!.RevisionTimestampUtcMicroseconds <= 0))
            throw new InvalidDataException("Invalid restored envelope.");
        run.Recovered = actual.Length;
    }
}
