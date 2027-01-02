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
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Embedded;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32.SafeHandles;
using DurableFileSystem = InterfaceDB.Engine.Storage.Files.DurableFileSystem;
using IDurableFileSystem = InterfaceDB.Engine.Storage.Files.Contracts.IDurableFileSystem;

namespace InterfaceDB.Development.Experiments.BlockStorage.Comparison;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        if (args is ["crash-worker", var crashRoot, var engine, var mode]) { await CrashChecks.Worker(crashRoot, engine, mode); return; }
        if (args is ["titan", var report, var duration, var pageKiB, ..] && args.Length <= 5 && int.TryParse(pageKiB, out var kib))
        {
            if (args.Length == 5 && args[4] != "control")
                throw new ArgumentException("The Titan command compares two independent stores. Use titan <output> <size> <KiB> [control].");
            await ConcurrencyChecks.RunTitanPair(report, duration, kib);
            return;
        }
        if (args is ["concurrency", var outputPath, var size]) { await ConcurrencyChecks.Run(outputPath, size); return; }
        if (args is ["read-windows", var windowsOutput]) { await ReadWindowChecks.Run(windowsOutput); return; }
        if (args is ["overflow", var overflowOutput]) { await LargeValueChecks.Run(overflowOutput, boundaries: true); return; }
        if (args is ["large-values", var allocationOutput]) { await LargeValueChecks.Run(allocationOutput); return; }
        if (args is ["locality", var localityOutput]) { await LocalityChecks.Run(localityOutput); return; }
        if (args is ["crash-check"]) { await CrashChecks.Run(); return; }
        if (args is ["compaction-crash"]) { await CompactionCrashChecks.Run(); return; }
        if (args.Length is < 2 or > 4 || !int.TryParse(args[0], out var records) || records is < 128 or > 10_000)
            throw new ArgumentException("Usage: <128..10000> <output.json> [label] [all|blocks|tree]");
        var output = Path.GetFullPath(args[1]);
        var label = args.Length >= 3 ? args[2] : "baseline";
        var selection = args.Length == 4 ? args[3] : "all";
        if (selection is not ("all" or "blocks" or "tree")) throw new ArgumentException("Unknown provider selection.");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        using var owned = new ScratchStoreDirectory(typed: true);
        var cases = new[]
        {
            new Variant("SegmentCore", StorageObjectCacheMode.MetadataOnly, 0, 0, 0, 0),
            new Variant("Atlas", StorageObjectCacheMode.MetadataOnly, 0, 0, 0, 0),
            new Variant("Blocks16K-single-256", StorageObjectCacheMode.MetadataOnly, 16_384, 8 * 1024 * 1024, 1, 256),
            new Variant("Blocks16K-shared-256", StorageObjectCacheMode.MetadataOnly, 16_384, 8 * 1024 * 1024, 32, 256),
            new Variant("Blocks16K-no-cache", StorageObjectCacheMode.MetadataOnly, 16_384, 0),
            new Variant("Blocks16K", StorageObjectCacheMode.MetadataOnly, 16_384, 8 * 1024 * 1024),
            new Variant("Blocks4K", StorageObjectCacheMode.MetadataOnly, 4_096, 8 * 1024 * 1024),
            new Variant("OrderedTree8K", StorageObjectCacheMode.MetadataOnly, 8_192, 8 * 1024 * 1024),
            new Variant("OrderedTree4K", StorageObjectCacheMode.MetadataOnly, 4_096, 8 * 1024 * 1024),
            new Variant("OrderedTree8K-no-cache", StorageObjectCacheMode.MetadataOnly, 8_192, 0),
            new Variant("SegmentCore", StorageObjectCacheMode.StrongObject, 0, 0, 0, 0),
            new Variant("Atlas", StorageObjectCacheMode.StrongObject, 0, 0, 0, 0),
            new Variant("Blocks16K-shared-256", StorageObjectCacheMode.StrongObject, 16_384, 8 * 1024 * 1024, 32, 256),
            new Variant("Blocks16K", StorageObjectCacheMode.StrongObject, 16_384, 8 * 1024 * 1024),
            new Variant("OrderedTree8K", StorageObjectCacheMode.StrongObject, 8_192, 8 * 1024 * 1024),
            new Variant("SegmentCore", StorageObjectCacheMode.WeakObject, 0, 0, 0, 0),
            new Variant("Atlas", StorageObjectCacheMode.WeakObject, 0, 0, 0, 0),
            new Variant("Blocks16K", StorageObjectCacheMode.WeakObject, 16_384, 8 * 1024 * 1024),
            new Variant("OrderedTree8K", StorageObjectCacheMode.WeakObject, 8_192, 8 * 1024 * 1024)
        }.Where(v => selection == "all" || (selection == "tree" ? v.Tree : v.BlockSize != 0 && !v.Tree)).ToArray();
        var results = new List<RunResult>();
        foreach (var variant in cases)
        {
            var tag = variant.Name + "-" + variant.Mode;
            Console.WriteLine($"Warmup: {tag}");
            await Benchmark.Run(Path.Combine(owned.FullName, tag + "-warmup"), variant, 128, measured: false);
            Console.WriteLine($"Measure: {tag} ({records:N0} records)");
            results.Add(await Benchmark.Run(Path.Combine(owned.FullName, tag), variant, records, measured: true));
            WriteResults(); // Preserve bounded usable evidence if a later case fails.
        }
        Console.WriteLine($"Verified {results.Count} variants. Results: {output}");

        void WriteResults() => File.WriteAllText(output, JsonSerializer.Serialize(new
        {
            Label = label, CapturedUtc = DateTimeOffset.UtcNow, Runtime = RuntimeInformation.FrameworkDescription,
            OS = RuntimeInformation.OSDescription, Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            LogicalProcessors = Environment.ProcessorCount, Records = records,
            Configuration = "In-process typed repository; identical MessagePack envelopes; no auth/transport; durable ExplicitFlush on every engine; 256-record batches; live indexes enabled; persistent search catalogs/background maintenance disabled. OS cache is not cleared. Blocks and OrderedTree have configurable bounded caches. Flush counters cover only these experimental data files. Not a SQL or network comparison.",
            Results = results
        }, new JsonSerializerOptions { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }));
    }
}

internal sealed record Variant(string Name, StorageObjectCacheMode Mode, int BlockSize, int CacheBytes,
    int MaximumPutsPerFlush = 32, int IndexedReadKeys = 2_048)
{
    internal bool Tree => Name.StartsWith("OrderedTree", StringComparison.Ordinal);
}
internal sealed record Measurement(string Operation, double MedianMs, double MinimumMs, double MaximumMs,
    long MedianAllocatedBytes, int ItemsPerSample, double[] SamplesMs);
internal sealed record RunResult(Variant Variant, int Records, double SeedMs, long SeedAllocatedBytes,
    double ReopenMs, double SingleInsertMsPerItem, double UpdateMsPerItem, double DeleteMsPerItem,
    double ConcurrentInsertMsPerItem, long DiskBytesAfterMutations, int VerifiedFinalRecords, List<Measurement> Reads,
    int? ConcurrentDataFileFlushes, long ConcurrentFileGrowthBytes);

internal sealed class FlushCounter : IDurableFileSystem
{
    private int _count;
    internal int Count => Volatile.Read(ref _count);
    public string DirectoryFlushStrategy => DurableFileSystem.Instance.DirectoryFlushStrategy;
    public void FlushFile(SafeFileHandle handle)
    {
        DurableFileSystem.Instance.FlushFile(handle);
        Interlocked.Increment(ref _count);
    }
    public void FlushDirectory(string path) => DurableFileSystem.Instance.FlushDirectory(path);
    public void PublishFile(string temporaryPath, string finalPath) => DurableFileSystem.Instance.PublishFile(temporaryPath, finalPath);
    public void ReplaceFile(string temporaryPath, string finalPath) => DurableFileSystem.Instance.ReplaceFile(temporaryPath, finalPath);
}

internal static class Benchmark
{
    private static StoragePolicy Policy(Variant variant) => StoragePolicy.Default with
    {
        DurabilityMode = StorageDurabilityMode.Durable, ObjectCacheMode = variant.Mode,
        UsePersistentSearchIndexCatalog = false, WatchStorageChanges = false, HydrateOnInitialize = false,
        BulkWriteBatchSize = 256, MaximumStoredObjectBytes = 4 * 1024 * 1024,
        MaxReadConcurrency = 8, MaxConcurrency = 8, RaiseNotifications = true
    };

    internal static ServiceProvider Open(string root, Variant variant, FlushCounter? counter = null)
    {
        var policy = Policy(variant);
        var kind = variant.Name switch { "SegmentCore" => ContractRepositoryType.SegmentCore,
            "Atlas" => ContractRepositoryType.AtlasCore, _ => ContractRepositoryType.None };
        var config = new ComparisonConfig(root, kind, policy);
        var services = new ServiceCollection();
        if (counter is not null) services.AddKeyedSingleton<IDurableFileSystem>(config.EnvelopeDICacheKey, counter);
        if (kind == ContractRepositoryType.SegmentCore)
            services.AddSegmentCoreRepository(config, new SegmentCoreRepositoryOptions
            {
                EnableBackgroundMaintenance = false, CheckpointOnDispose = false,
                StoreOptions = new SegmentCoreOptions
                {
                    TransactionProtocol = SegmentCoreTransactionProtocol.MutationWriteAheadLog,
                    LogOptions = new StripedObjectLogProbeOptions { StripeCount = 8,
                        DurabilityStrategy = ObjectLogDurabilityStrategy.ExplicitFlush }
                }
            }, policy, new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        else if (kind == ContractRepositoryType.AtlasCore)
            services.AddAtlasCoreRepository(config, new AtlasCoreRepositoryOptions
            {
                EnableBackgroundMaintenance = false, CheckpointOnDispose = false,
                StoreOptions = new AtlasCoreOptions
                {
                    DurabilityStrategy = AtlasCoreDurabilityStrategy.ExplicitFlush,
                    TransactionProtocol = AtlasCoreTransactionProtocol.MutationWriteAheadLog
                }
            }, policy, new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        else if (variant.Tree)
            services.AddOrderedTreeRepository(config, new OrderedTreeStoreOptions
            {
                LeafBytes = variant.BlockSize, CacheBytes = variant.CacheBytes,
                MaximumPutsPerFlush = variant.MaximumPutsPerFlush, IndexedReadKeys = variant.IndexedReadKeys
            }, policy, new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        else
            services.AddBlockRepository(config, new BlockStoreOptions
            {
                BlockSize = variant.BlockSize, CacheBytes = variant.CacheBytes,
                MaximumPutsPerFlush = variant.MaximumPutsPerFlush, IndexedReadKeys = variant.IndexedReadKeys
            },
                policy, new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        return services.BuildServiceProvider();
    }

    internal static async Task<RunResult> Run(string root, Variant variant, int n, bool measured)
    {
        var expected = Enumerable.Range(0, n).Select(ComparisonItem.Create).ToDictionary(r => r.Id, StringComparer.Ordinal);
        double seed = 0;
        long allocated = 0;
        await using (var provider = Open(root, variant))
        {
            var repository = provider.GetRequiredService<IRepository<IComparisonItem>>();
            await repository.InitializeAsync();
            for (var start = 0; start < n; start += 256)
            {
                var items = Enumerable.Range(start, Math.Min(256, n - start)).Select(ComparisonItem.Create).ToArray();
                var memory = GC.GetTotalAllocatedBytes(precise: true);
                var timer = Stopwatch.StartNew();
                var saved = await repository.SaveManyAsync(items);
                timer.Stop();
                allocated += GC.GetTotalAllocatedBytes(precise: true) - memory;
                seed += timer.Elapsed.TotalMilliseconds;
                Validate(saved, expected);
                if (saved.Count != items.Length) throw new InvalidDataException("Seed lost records.");
            }
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var opening = Stopwatch.StartNew();
        var counter = variant.BlockSize == 0 ? null : new FlushCounter();
        var reopened = Open(root, variant, counter);
        try
        {
            var repository = reopened.GetRequiredService<IRepository<IComparisonItem>>();
            await repository.InitializeAsync();
            opening.Stop();
            var reads = new List<Measurement>();
            var rangeStart = n / 3;
            var rangeEnd = rangeStart + Math.Max(1, n / 10);
            var points = Enumerable.Range(0, 256).Select(i => (i * 7919) % n).ToArray();
            var repeats = measured ? 5 : 1;
            reads.Add(await Read("PointReads256", async () =>
            {
                var list = new List<IComparisonItem>(points.Length);
                foreach (var index in points)
                    list.Add(await repository.QueryFirstByStorageKeyAsync($"item-{index:D8}")
                        ?? throw new InvalidDataException("Missing point read."));
                return list;
            }, points.Length, expected, repeats, pointKeys: points));
            reads.Add(await Read("IndexedRange", () => Collect(repository.SearchManyAsync(r => r.Score >= rangeStart && r.Score < rangeEnd)),
                rangeEnd - rangeStart, expected, repeats, r => r.Score >= rangeStart && r.Score < rangeEnd));
            var prefixCount = expected.Values.Count(r => r.Name.StartsWith("Name-00", StringComparison.Ordinal));
            reads.Add(await Read("IndexedPrefix", () => Collect(repository.SearchManyAsync(r => r.Name.StartsWith("Name-00", StringComparison.Ordinal))),
                prefixCount, expected, repeats, r => r.Name.StartsWith("Name-00", StringComparison.Ordinal)));
            reads.Add(await Read("FullScan", () => Collect(repository.QueryManyAsync(_ => true)), n, expected, repeats));

            var mutations = Math.Min(64, n / 8);
            var insertTimer = Stopwatch.StartNew();
            var inserted = new List<IComparisonItem>();
            for (var i = 0; i < mutations; i++) inserted.Add(await repository.SaveAsync(ComparisonItem.Create(n + i)));
            insertTimer.Stop();
            foreach (var item in inserted) expected.Add(item.Id, ComparisonItem.Create(item.Score));
            Validate(inserted, expected);
            var updates = new List<IComparisonItem>();
            for (var i = 0; i < mutations; i++)
                updates.Add(await repository.QueryFirstByStorageKeyAsync($"item-{n / 2 + i:D8}") ?? throw new InvalidDataException());
            var updateTimer = Stopwatch.StartNew();
            foreach (var item in updates) { item.Name = "Updated"; await repository.SaveAsync(item); }
            updateTimer.Stop();
            foreach (var item in updates) expected[item.Id].Name = "Updated";
            var deletes = new List<IComparisonItem>();
            for (var i = 0; i < mutations; i++)
                deletes.Add(await repository.QueryFirstByStorageKeyAsync($"item-{i:D8}") ?? throw new InvalidDataException());
            var deleteTimer = Stopwatch.StartNew();
            foreach (var item in deletes)
                if (!await repository.DeleteAsync(item)) throw new InvalidDataException("Delete was lost.");
            deleteTimer.Stop();
            foreach (var item in deletes) expected.Remove(item.Id);
            long DiskBytes() => new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
            var priorDisk = DiskBytes();
            var priorFlush = counter?.Count;
            var concurrentTimer = Stopwatch.StartNew();
            await Parallel.ForEachAsync(Enumerable.Range(0, mutations), new ParallelOptions { MaxDegreeOfParallelism = 8 },
                async (i, token) => { await repository.SaveAsync(ComparisonItem.Create(n + 1_000 + i), token); });
            concurrentTimer.Stop();
            var flushes = counter?.Count - priorFlush;
            var growth = DiskBytes() - priorDisk;
            if (flushes is <= 0 || flushes > mutations || (variant.BlockSize != 0 && variant.MaximumPutsPerFlush == 1 && flushes != mutations))
                throw new InvalidDataException("Unexpected data flush count.");
            for (var i = 0; i < mutations; i++) { var item = ComparisonItem.Create(n + 1_000 + i); expected.Add(item.Id, item); }
            var current = await Collect(repository.QueryManyAsync(_ => true));
            Validate(current, expected);
            if (current.Count != expected.Count || current.Select(r => r.Id).Distinct().Count() != current.Count)
                throw new InvalidDataException("Mutation inventory mismatch.");
            // No plan introspection in a timed region. Catch a silent fallback
            // before accepting indexed-query measurements for this fixture.
            var manager = reopened.GetRequiredKeyedService<IIndexManager<IComparisonItem>>("block-comparison");
            if (!manager.ExplainSearch(r => r.Score >= rangeStart && r.Score < rangeEnd).UsesIndexes ||
                !manager.ExplainSearch(r => r.Name.StartsWith("Name-00", StringComparison.Ordinal)).UsesIndexes)
                throw new InvalidDataException("The benchmark needs both range and ordinal prefix indexes.");
            var disk = DiskBytes();
            await reopened.DisposeAsync();
            // Full-object verification after a second reopen, independent of warm caches.
            await using var verifyProvider = Open(root, variant);
            var verify = verifyProvider.GetRequiredService<IRepository<IComparisonItem>>();
            await verify.InitializeAsync();
            var final = await Collect(verify.QueryManyAsync(_ => true));
            Validate(final, expected);
            if (final.Count != expected.Count || final.Select(r => r.Id).Distinct().Count() != expected.Count)
                throw new InvalidDataException("Reopen inventory mismatch.");
            return new(variant, n, seed, allocated, opening.Elapsed.TotalMilliseconds,
                insertTimer.Elapsed.TotalMilliseconds / mutations, updateTimer.Elapsed.TotalMilliseconds / mutations,
                deleteTimer.Elapsed.TotalMilliseconds / mutations, concurrentTimer.Elapsed.TotalMilliseconds / mutations,
                disk, final.Count, reads, flushes, growth);
        }
        finally { await reopened.DisposeAsync(); }
    }

    private static async Task<Measurement> Read(string name, Func<Task<List<IComparisonItem>>> action,
        int count, Dictionary<string, ComparisonItem> expected, int repetitions, Func<IComparisonItem, bool>? predicate = null, int[]? pointKeys = null)
    {
        // JIT and fill each provider's ordinary caches before steady-state samples.
        Validate(await action(), expected);
        var times = new List<double>();
        var allocations = new List<long>();
        for (var i = 0; i < repetitions; i++)
        {
            var bytes = GC.GetTotalAllocatedBytes(precise: true);
            var timer = Stopwatch.StartNew();
            var items = await action();
            timer.Stop();
            times.Add(timer.Elapsed.TotalMilliseconds);
            allocations.Add(GC.GetTotalAllocatedBytes(precise: true) - bytes);
            Validate(items, expected);
            if (items.Count != count || predicate is not null && items.Any(i => !predicate(i)))
                throw new InvalidDataException("Query membership mismatch.");
            if (pointKeys is not null && !items.Select(i => i.Score).SequenceEqual(pointKeys))
                throw new InvalidDataException("Point query returned the wrong key.");
            if (name != "PointReads256" && items.Select(i => i.Id).Distinct().Count() != count)
                throw new InvalidDataException("Duplicate query results.");
        }
        return new(name, times.Order().ElementAt(times.Count / 2), times.Min(), times.Max(),
            allocations.Order().ElementAt(allocations.Count / 2), count, times.ToArray());
    }

    private static async Task<List<IComparisonItem>> Collect(IAsyncEnumerable<IComparisonItem> source)
    {
        var result = new List<IComparisonItem>();
        await foreach (var item in source) result.Add(item);
        return result;
    }

    internal static void Validate(IEnumerable<IComparisonItem> items, IReadOnlyDictionary<string, ComparisonItem> expected)
    {
        foreach (var item in items)
            if (!expected.TryGetValue(item.Id, out var value) || item.Name != value.Name || item.Score != value.Score
                || !item.Data.AsSpan().SequenceEqual(value.Data) || item.Envelope is null || item.Envelope.RevisionTimestampUtcMicroseconds <= 0)
                throw new InvalidDataException("Full-object verification failed.");
    }
}
