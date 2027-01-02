// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Text.Json;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Titan;

namespace InterfaceDB.Development.Experiments.BlockStorage.Comparison;

// Count actual application file reads, independent of the OS buffer cache.
// Both engines receive identical known physical keys for both access patterns.
internal static class LocalityChecks
{
    private const int Count = 2_048;
    private sealed record Measurement(string Provider, bool Shuffled, int CacheBytes, long SeedFileBytes,
        long UpdateGrowthBytes, FileReadCounts Contiguous128, FileReadCounts Repeat128, FileReadCounts Scattered128, int Verified, long PackedBytes, double PackMs,
        FileReadCounts PackedContiguous128, int VerifiedAfterPacking, FileReadCounts PackReads, long PackAllocatedBytes);

    internal static async Task Run(string output)
    {
        var results = new List<Measurement>();
        foreach (var shuffled in new[] { false, true })
        foreach (var cache in new[] { 0, 64 * 1024 })
        {
            results.Add(await Measure<BlockRecord>("Blocks8K", shuffled, cache,
                async (path, io) => await new BlockStoreFactory(reader: io).OpenAsync(path,
                    new() { BlockSize = 8_192, CacheBytes = cache }), r => (r.Key, r.Payload),
                (path, io) => new BlockStoreFactory(reader: io).CompactAsync(path, new() { BlockSize = 8_192, CacheBytes = cache })));
            foreach (var bytes in new[] { 8_192, 4_096, 2_048, 1_024 })
                results.Add(await Measure<OrderedTreeRecord>($"OrderedTree{bytes / 1024}K", shuffled, cache,
                    async (path, io) => await new OrderedTreeStoreFactory(reader: io).OpenAsync(path,
                        new() { LeafBytes = bytes, CacheBytes = cache }), r => (r.Key, r.Payload),
                    (path, io) => new OrderedTreeStoreFactory(reader: io).CompactAsync(path, new() { LeafBytes = bytes, CacheBytes = cache })));
        }
        var file = Path.GetFullPath(output);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            Records = Count, PayloadBytes = 256, WriteBatch = 64, ChangedKeys = 128, UpdatesPerBatch = 16,
            Details = "Same key requests over raw opaque payloads. Reader calls and bytes, not physical device IOPS. File size is logical bytes. PackReads counts all source and candidate reads during compaction. PackAllocatedBytes tracks process-wide allocations, not peak memory. Warm OS cache allowed. All final values checked after reopening.",
            Results = results
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Verified {results.Count} locality fixtures.");
    }

    private static async Task<Measurement> Measure<T>(string name, bool shuffled, int budget,
        Func<string, FileReadCounter, ValueTask<IRecordSession<T>>> open, Func<T, (string Key, byte[] Bytes)> unpack,
        Func<string, FileReadCounter, ValueTask<CompactionResult>> compact)
    {
        using var directory = new ScratchStoreDirectory();
        var reader = new FileReadCounter();
        var expected = Enumerable.Range(0, Count).ToDictionary(Key, Value, StringComparer.Ordinal);
        var random = new Random(4321);
        var keys = Enumerable.Range(0, Count).ToArray();
        if (shuffled) random.Shuffle(keys);
        long Size() => directory.FileBytes;
        long seed, growth;
        await using (var store = await open(directory.FullName, reader))
        {
            foreach (var group in keys.Chunk(64))
            {
                await using var batch = await store.BeginBatchAsync();
                foreach (var index in group) await batch.SaveAsync(Key(index), expected[Key(index)]);
                await batch.CommitAsync();
            }
            seed = Size();
            foreach (var group in Enumerable.Range(0, 128).Select(i => i * 997 % Count).Chunk(16))
            {
                await using var batch = await store.BeginBatchAsync();
                foreach (var i in group)
                {
                    expected[Key(i)] = Value(i + Count);
                    await batch.SaveAsync(Key(i), expected[Key(i)]);
                }
                await batch.CommitAsync();
            }
            growth = Size() - seed;
        }
        async Task<FileReadCounts> Read(IRecordSession<T> reopened, int stride)
        {
            var requested = Enumerable.Range(0, 128).Select(i => Key((800 + i * stride) % Count)).ToArray();
            reader.Reset();
            var rows = await reopened.ReadManyAsync(requested);
            var observed = reader.Snapshot;
            var pending = requested.ToHashSet(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var (key, value) = unpack(row);
                if (!pending.Remove(key) || !value.AsSpan().SequenceEqual(expected[key])) throw new InvalidDataException();
            }
            if (pending.Count != 0) throw new InvalidDataException("Missing locality result.");
            return observed;
        }
        async Task<int> Verify(IRecordSession<T> store)
        {
            var pending = expected.Keys.ToHashSet(StringComparer.Ordinal);
            await foreach (var record in store.StreamAllAsync())
            {
                var (key, bytes) = unpack(record);
                if (!pending.Remove(key) || !bytes.AsSpan().SequenceEqual(expected[key]))
                    throw new InvalidDataException("Wrong payload after locality run.");
            }
            if (pending.Count != 0) throw new InvalidDataException("Incomplete locality inventory.");
            return expected.Count;
        }

        FileReadCounts contiguous, repeat, scattered;
        int count;
        await using (var reopened = await open(directory.FullName, reader))
        {
            contiguous = await Read(reopened, 1);
            repeat = await Read(reopened, 1);
            scattered = await Read(reopened, 719);
            count = await Verify(reopened);
        }
        reader.Reset();
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var timer = Stopwatch.StartNew();
        var result = await compact(directory.FullName, reader);
        timer.Stop();
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        var packReads = reader.Snapshot;
        if (result.Records != Count || result.OriginalBytes != seed + growth || result.FinalBytes != Size())
            throw new InvalidDataException("Inconsistent compaction results.");
        await using var packed = await open(directory.FullName, reader);
        return new(name, shuffled, budget, seed, growth, contiguous, repeat, scattered, count,
            result.FinalBytes, timer.Elapsed.TotalMilliseconds, await Read(packed, 1), await Verify(packed), packReads, allocated);
    }

    private static string Key(int i) => $"store/room/records/{i:D8}";
    private static byte[] Value(int i)
    {
        var value = new byte[256];
        new Random(i).NextBytes(value);
        return value;
    }
}
