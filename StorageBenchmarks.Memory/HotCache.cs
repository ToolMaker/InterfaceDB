// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Repositories.Adapters.Memory;
using Microsoft.Extensions.Caching.Memory;

namespace InterfaceDB.Development.Benchmarks.Memory;

// Revisit a small, hot dataset without reseeding between samples. Each call still
// materializes an isolated object. The main matrix separately measures cold hits.
internal static class HotCache
{
    private static readonly StorageObjectCacheMode[] Policies =
        [StorageObjectCacheMode.MetadataOnly, StorageObjectCacheMode.StrongObject, StorageObjectCacheMode.WeakObject];

    internal static async Task Run(string root, int n, string output, string scenario)
    {
        if (n > 512) throw new ArgumentOutOfRangeException(nameof(n), "Use 128 to 512 records.");
        if (scenario == "controls")
        {
            await CompareKeyReads(root, n, output);
            return;
        }
        bool reuse = scenario == "scalar";
        if (reuse) scenario = "all";
        if (scenario is not ("all" or "read" or "write" or "search")) throw new ArgumentException("Unknown hot-cache scenario.");
        foreach (var mode in Policies)
        {
            if (scenario == "write" && mode != Policies[0]) continue;
            await using var db = await Targets.Open<IIndexed>(root, MemoryWriteMode.MemoryOnly, mode, reuseScalarSnapshots: reuse);
            var input = Enumerable.Range(0, n).Select(i => (IIndexed)Data.Create<Indexed>(i)).ToArray();
            var expected = Enumerable.Range(0, n).Select(i => Data.Create<Indexed>(i)).ToArray();
            var keys = expected.Select(i => i.Id).ToArray();
            await db.PutMany(input);
            var queries = Targets.Queries(db);
            queries.CheckPlans();
            var series = new Series("Hot" + mode, n) { ScalarSnapshots = reuse };
            int iterations = scenario == "all" ? 16 : 120;
            if (scenario is "all" or "read")
            {
                var hits = new IIndexed?[n];
                async ValueTask Read()
                {
                    for (var i = 0; i < n; i++) hits[i] = await db.Get(keys[i]);
                }
                void Check()
                {
                    for (var i = 0; i < n; i++) Data.Check(hits[i], expected[i]);
                    var previous = hits[0]!;
                    if (previous.Envelope is null || previous.Envelope.RevisionTimestampUtcMicroseconds <= 0)
                        throw new InvalidDataException("Missing identity.");
                    previous.Note = "unsaved";
                }
                await Measure(series, "read-sweep", iterations, n, Read, Check);
                Data.Check(await db.Get(keys[0]), expected[0]);
            }
            if (scenario is "all" or "search")
            {
                foreach (var query in Query.All)
                {
                    if (query.Name == "exact") continue;
                    var matches = expected.Where(query.Filter.Compile()).ToDictionary(x => x.Id, x => x.Values());
                    IIndexed[] result = [];
                    async ValueTask Search() => result = await queries.Search(query);
                    await Measure(series, "warm-" + query.Name, iterations, matches.Count, Search,
                        () => Data.CheckSet(result, matches));
                }
            }
            if (scenario is "all" or "write")
            {
                async ValueTask Update()
                {
                    foreach (var item in input) { item.Version++; await db.Put(item); }
                }
                void Check()
                {
                    for (int i = 0; i < n; i++)
                    {
                        expected[i].Version++;
                        Data.Check(input[i], expected[i]);
                    }
                }
                await Measure(series, "update-sweep", iterations, n, Update, Check);
                for (int i = 0; i < n; i++) Data.Check(await db.Get(keys[i]), expected[i]);
            }
            series.Save(output);
        }
    }

    private static async Task CompareKeyReads(string root, int n, string output)
    {
        foreach (var name in new[] { "Dictionary", "MemoryCache", "ObjectDictionary", "ObjectMemoryCache", "MemoryOnly", "ScalarStrong", "ScalarWeak" })
        {
            var mode = name switch
            {
                "ScalarStrong" => StorageObjectCacheMode.StrongObject,
                "ScalarWeak" => StorageObjectCacheMode.WeakObject,
                _ => StorageObjectCacheMode.MetadataOnly
            };
            bool reuse = mode != StorageObjectCacheMode.MetadataOnly;
            await using ITarget<IItem> db = name switch
            {
                "Dictionary" => new LocalCache(null),
                "MemoryCache" => new LocalCache(new MemoryCache(new MemoryCacheOptions())),
                "ObjectDictionary" => new LocalCache(null, objects: true),
                "ObjectMemoryCache" => new LocalCache(new MemoryCache(new MemoryCacheOptions()), objects: true),
                _ => await Targets.Open<IItem>(root, MemoryWriteMode.MemoryOnly, mode, reuseScalarSnapshots: reuse)
            };
            var items = Enumerable.Range(0, n).Select(i => (IItem)Data.Create<Item>(i)).ToArray();
            var expected = Enumerable.Range(0, n).Select(i => Data.Create<Item>(i)).ToArray();
            var keys = expected.Select(i => i.Id).ToArray();
            var hits = new IItem?[n];
            await db.PutMany(items);
            items[0].Note = "source edited after save";
            var series = new Series("Hot" + name, n) { ScalarSnapshots = reuse };
            async ValueTask Read()
            {
                for (var i = 0; i < n; i++) hits[i] = await db.Get(keys[i]);
            }
            void Check()
            {
                for (var i = 0; i < n; i++) Data.Check(hits[i], expected[i]);
                hits[0]!.Note = "unsaved";
            }
            await Measure(series, "read-sweep", 16, n, Read, Check);
            Data.Check(await db.Get(keys[0]), expected[0]);
            series.Save(output);
        }
    }

    private static async Task Measure(Series series, string operation, int iterations, int count,
        Func<ValueTask> action, Action check)
    {
        await action();
        check();
        await action();
        check();
        var us = new double[iterations];
        long allocated = 0;
        for (var sample = 0; sample < iterations; sample++)
        {
            var bytes = GC.GetTotalAllocatedBytes(precise: true);
            long start = Stopwatch.GetTimestamp();
            await action();
            us[sample] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            allocated += GC.GetTotalAllocatedBytes(precise: true) - bytes;
            check();
            series.Verified += count;
        }
        series.Record(operation, us, count * iterations, us.Sum() / 1000, allocated);
    }
}
