// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Experiments.BlockStorage.Comparison;

// Exercise the public repository with real durable saves. Readers and writers use
// independent object copies. Each writer owns a lane of keys and publishes a value
// whose entire payload can be checked without consulting the writer's state.
internal static partial class ConcurrencyChecks
{
    private sealed record Sample(string Provider, int Round, int Readers, int Writers, int Reads,
        int Saves, int ChangesObserved, double ElapsedMs, double ReadRate, double SaveRate, Latency? SampledRead, Latency? Save);
    private sealed record Latency(int Samples, double MedianUs, double P95Us, double P99Us, double MaxUs)
    {
        public static Latency? From(IEnumerable<long>? ticks)
        {
            var sorted = ticks?.Order().ToArray();
            if (sorted is not { Length: > 0 }) return null;
            double At(int percentile) => sorted[(sorted.Length * percentile - 1) / 100] * (1_000_000d / Stopwatch.Frequency);
            return new(sorted.Length, At(50), At(95), At(99), At(100));
        }
    }

    // An overlapping read may finish before the saving caller returns. Both
    // must still report exactly the same revision for a given key and generation.
    private sealed class RevisionHistory(int writes, int hotKeys)
    {
        private readonly int _stride = writes / hotKeys + 1;
        private readonly long[] _revisions = new long[writes + hotKeys];

        public void Check(int key, int generation, long revision)
        {
            if ((uint)generation >= (uint)_stride) throw new InvalidDataException("Invalid generation.");
            ref var entry = ref _revisions[key * _stride + generation];
            var observed = Volatile.Read(ref entry);
            if (observed == 0) observed = Interlocked.CompareExchange(ref entry, revision, 0);
            if (observed != 0 && observed != revision)
                throw new InvalidDataException("Payload generation and revision disagree.");
        }
    }

    private sealed record Variant(ContractRepositoryType Kind, int KiB, int CacheBytes)
    {
        public string Name => Kind == ContractRepositoryType.FileSystem ? "File" :
            $"{Kind}{KiB}K" + (CacheBytes == 0 ? "-no-cache" : "");
    }

    private const int Cache = 8 * 1024 * 1024;
    private static readonly Variant[] Cases =
    [
        new(ContractRepositoryType.FileSystem, 0, 0),
        new(ContractRepositoryType.Blocks, 4, Cache),
        new(ContractRepositoryType.Blocks, 8, Cache),
        new(ContractRepositoryType.Blocks, 16, Cache),
        new(ContractRepositoryType.OrderedTree, 8, Cache),
        new(ContractRepositoryType.Blocks, 8, 0),
        new(ContractRepositoryType.OrderedTree, 8, 0)
    ];

    internal static async Task Run(string output, string size)
    {
        var (records, rounds, saves) = size switch
        {
            "smoke" => (128, 1, 8),
            "measure" => (512, 5, 32),
            "sustained" => (512, 5, 256),
            "file-stress" => (128, 20, 256),
            _ => throw new ArgumentException("Expected smoke, measure, sustained or file-stress.")
        };
        var path = Path.GetFullPath(output);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) throw new IOException("Use an unused report path.");
        var samples = new List<Sample>();
        var started = DateTimeOffset.UtcNow;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var fileStress = size == "file-stress";
        var hotKeys = fileStress ? 4 : 16;
        (int readers, int writers)[] profiles = fileStress ? [(8, 4), (8, 1), (16, 4)]
            : [(1, 0), (8, 0), (0, 4), (8, 1), (8, 4)];
        foreach (var variant in Cases)
        {
            if (fileStress && variant.Kind != ContractRepositoryType.FileSystem) continue;
            if (size == "sustained" && variant.Kind != ContractRepositoryType.FileSystem
                && (variant.KiB != 8 || variant.CacheBytes == 0)) continue;
            using var root = new ScratchStoreDirectory(typed: true);
            await using (var seed = Open(root.FullName, variant))
            {
                var repository = seed.GetRequiredService<IRepository<IComparisonItem>>();
                await repository.InitializeAsync();
                foreach (var group in Enumerable.Range(0, records).Chunk(128))
                    await repository.SaveManyAsync(group.Select(i => SetValue(ComparisonItem.Create(i), 0)).ToArray());
            }
            var generations = new int[records];
            var latest = new long[records];
            await using (var service = Open(root.FullName, variant))
            {
                var repository = service.GetRequiredService<IRepository<IComparisonItem>>();
                await repository.InitializeAsync();
                var history = size is "sustained" or "file-stress"
                    ? new RevisionHistory((rounds + 1) * profiles.Count(x => x.writers != 0) * saves, hotKeys) : null;
                var hot = new IComparisonItem[hotKeys];
                var keys = Enumerable.Range(0, records).Select(i => $"item-{i:D8}").ToArray();
                foreach (int i in Enumerable.Range(0, records))
                {
                    var item = await repository.QueryFirstByStorageKeyAsync(keys[i]) ?? throw new InvalidDataException();
                    latest[i] = Validate(item, i, keys[i], 0);
                    if (i < hotKeys)
                    {
                        hot[i] = item;
                        history?.Check(i, 0, latest[i]);
                    }
                }

                for (var round = -1; round < rounds; round++)
                for (int j = 0; j < profiles.Length; j++)
                {
                    var (readers, writers) = profiles[(j + round + profiles.Length) % profiles.Length];
                    var sample = await Measure(repository, keys, hot, generations, latest, variant.Name,
                        readers, writers, round, saves, history, deadline.Token);
                    if (round >= 0) samples.Add(sample);
                }
            }
            await using var verify = Open(root.FullName, variant);
            var fresh = verify.GetRequiredService<IRepository<IComparisonItem>>();
            await fresh.InitializeAsync();
            var seen = new HashSet<int>();
            await foreach (var record in fresh.QueryManyAsync(_ => true))
            {
                int i = record.Score;
                if (i < 0 || i >= records || !seen.Add(i) ||
                    Validate(record, i, $"item-{i:D8}", generations[i]) != latest[i])
                    throw new InvalidDataException("Reopen mismatch.");
            }
            if (seen.Count != records) throw new InvalidDataException("Missing records after reopen.");
            Console.WriteLine($"{variant.Name} verified {seen.Count} records after {generations.Sum()} updates.");
        }
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            Started = started, Completed = DateTimeOffset.UtcNow, RuntimeInformation.OSDescription, RuntimeInformation.FrameworkDescription,
            Environment.ProcessorCount, Records = records, HotKeys = hotKeys, Rounds = rounds, SavesPerWritePhase = saves,
            Durability = "Durable", ObjectCache = "MetadataOnly", MaxReadConcurrency = 8, MaxConcurrency = 8,
            Samples = samples
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task<Sample> Measure(IRepository<IComparisonItem> repository, string[] keys, IComparisonItem[] hot,
        int[] generations, long[] latest, string name, int readers, int writers, int round, int saves,
        RevisionHistory? history, CancellationToken token, int? pointReads = null)
    {
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remaining = writers;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starting = readers + writers;
        Task Start()
        {
            if (Interlocked.Decrement(ref starting) == 0) ready.TrySetResult();
            return go.Task;
        }
        var readTicks = history is null ? null : Enumerable.Range(0, readers).Select(_ => new List<long>()).ToArray();
        var saveTicks = history is null || writers == 0 ? null : new long[saves];
        var counts = new int[readers];
        var changes = new int[readers];
        var workers = new List<Task>();
        for (int r = 0; r < readers; r++)
        {
            int lane = r;
            workers.Add(Task.Run(async () =>
            {
                var observed = new long[keys.Length];
                await Start();
                int count = 0, advanced = 0;
                int goal = (pointReads ?? (history is null ? 2048 : 32_768)) / readers;
                while (writers == 0 ? count < goal : Volatile.Read(ref remaining) > 0)
                {
                    int step = (count / 2 * 37 + lane * 7);
                    int key = (count & 1) == 0 ? step % hot.Length : step % keys.Length;
                    long acknowledged = history is null ? 0 : Volatile.Read(ref latest[key]);
                    bool sample = readTicks is not null && count % 31 == 0;
                    long started = sample ? Stopwatch.GetTimestamp() : 0;
                    var value = await repository.QueryFirstByStorageKeyAsync(keys[key], token)
                        ?? throw new InvalidDataException($"{name} missing key {key} in round {round}, {readers} readers and {writers} writers.");
                    if (sample) readTicks![lane].Add(Stopwatch.GetTimestamp() - started);
                    long revision = Validate(value, key, keys[key]);
                    if (history is not null)
                    {
                        if (revision < acknowledged) throw new InvalidDataException("Missed an acknowledged save.");
                        if (key < hot.Length) history.Check(key, int.Parse(value.Name, CultureInfo.InvariantCulture), revision);
                        else if (revision != acknowledged || value.Name != "0") throw new InvalidDataException("Untouched key changed.");
                    }
                    if (revision < observed[key]) throw new InvalidDataException("A completed read went backwards.");
                    if (observed[key] != 0 && revision > observed[key]) advanced++;
                    observed[key] = revision;
                    count++;
                }
                counts[lane] = count;
                changes[lane] = advanced;
            }));
        }
        for (int w = 0; w < writers; w++)
        {
            int lane = w;
            workers.Add(Task.Run(async () =>
            {
                await Start();
                try
                {
                    for (int i = lane; i < saves; i += writers)
                    {
                        int key = i % hot.Length;
                        var next = ++generations[key];
                        var change = SetValue(hot[key], next);
                        long started = saveTicks is null ? 0 : Stopwatch.GetTimestamp();
                        var saved = await repository.SaveAsync(change, token);
                        if (saveTicks is not null) saveTicks[i] = Stopwatch.GetTimestamp() - started;
                        long revision = Validate(saved, key, keys[key], next);
                        if (revision <= latest[key]) throw new InvalidDataException("Writer revision failed to advance.");
                        history?.Check(key, next, revision);
                        Volatile.Write(ref latest[key], revision);
                        hot[key] = saved;
                    }
                }
                finally { Interlocked.Decrement(ref remaining); }
            }));
        }
        await ready.Task.WaitAsync(token);
        long t = Stopwatch.GetTimestamp();
        go.SetResult();
        await Task.WhenAll(workers);
        var elapsed = Stopwatch.GetElapsedTime(t);
        int reads = counts.Sum(), committed = writers == 0 ? 0 : saves;
        if (readers != 0 && reads == 0) throw new InvalidDataException("No reads completed.");
        return new(name, round, readers, writers, reads, committed, changes.Sum(), elapsed.TotalMilliseconds,
            reads / elapsed.TotalSeconds, committed / elapsed.TotalSeconds,
            Latency.From(readTicks?.SelectMany(x => x)), Latency.From(saveTicks));
    }

    private static int Length(int generation) => generation % 4 == 3 ? 20_000 : 128;
    private static IComparisonItem SetValue(IComparisonItem item, int generation)
    {
        item.Name = generation.ToString(CultureInfo.InvariantCulture);
        item.Data = new byte[Length(generation)];
        item.Data.AsSpan().Fill((byte)(item.Score + 13 * generation));
        return item;
    }

    private static long Validate(IComparisonItem item, int key, string id, int? expected = null)
    {
        if (item.Score != key || item.Id != id || item.Envelope?.EnvelopeCacheKey != id ||
            item.Envelope.RevisionTimestampUtcMicroseconds <= 0 ||
            !int.TryParse(item.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var generation) ||
            (expected is not null && expected != generation) || item.Data.Length != Length(generation) ||
            item.Data.AsSpan().ContainsAnyExcept((byte)(key + 13 * generation)))
            throw new InvalidDataException("Wrong key, revision, generation or payload.");
        return item.Envelope.RevisionTimestampUtcMicroseconds;
    }

    private static ServiceProvider Open(string path, Variant v)
    {
        var policy = StoragePolicy.Default with
        {
            DurabilityMode = StorageDurabilityMode.Durable, ObjectCacheMode = StorageObjectCacheMode.MetadataOnly,
            MaxReadConcurrency = 8, MaxConcurrency = 8, WatchStorageChanges = false,
            HydrateOnInitialize = false, UsePersistentSearchIndexCatalog = false, MaximumStoredObjectBytes = 4 * 1024 * 1024
        };
        var config = new ComparisonConfig(path, v.Kind, policy);
        var services = new ServiceCollection();
        if (v.Kind == ContractRepositoryType.FileSystem)
            services.AddFileRepository(config, storagePolicy: policy, storageIdentityFactory: new ComparisonFileIdentity(path),
                runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        else if (v.Kind == ContractRepositoryType.Blocks)
            services.AddBlockRepository(config, new() { BlockSize = v.KiB * 1024, CacheBytes = v.CacheBytes },
                policy, new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        else
            services.AddOrderedTreeRepository(config, new() { LeafBytes = v.KiB * 1024, CacheBytes = v.CacheBytes },
                policy, new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        return services.BuildServiceProvider();
    }
}
