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

// Allocation check on a working set larger than an individual read or write
// window. Payload creation and byte-by-byte verification are outside the counters.
internal static class LargeValueChecks
{
    private const int Bytes = 128 * 1024, Count = 64;
    private sealed record Sample(long AllocatedBytes, double ElapsedMs, FileReadCounts Io);
    private sealed record Result(string Engine, int PayloadBytes, Sample Write, Sample Recovery, Sample Read, int Verified);

    internal static async Task Run(string output, bool boundaries = false)
    {
        var results = new List<Result>();
        // The 8 KiB tree stores values above 2 KiB in separate nodes.
        // Include either side of that threshold and the 64 KiB verification buffer.
        int[] sizes = boundaries ? [2_048, 2_049, 4_096, 16_384, 16_385, 32_768, 65_524, 65_525, Bytes] : [Bytes];
        foreach (var size in sizes)
        for (var i = 0; i < 4; i++)
        {
            var io = new FileReadCounter();
            var blocks = await Check<BlockRecord>("Blocks", size, io,
                async root => await new BlockStoreFactory(reader: io).OpenAsync(root, new() { BlockSize = 8_192, CacheBytes = 0 }),
                r => (r.Key, r.Payload));
            var tree = await Check<OrderedTreeRecord>("OrderedTree", size, io,
                async root => await new OrderedTreeStoreFactory(reader: io).OpenAsync(root, new() { LeafBytes = 8_192, CacheBytes = 0 }),
                r => (r.Key, r.Payload));
            if (i > 0) { results.Add(blocks); results.Add(tree); }
        }
        var file = Path.GetFullPath(output);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            Count, Sizes = sizes, CacheBytes = 0, PageOrLeafBytes = 8_192,
            Method = "One untimed warmup and three runs. Process-wide allocated bytes, not peak memory. Four durable batches of 16, reopen, then one complete multi-read. Input allocation and verification excluded.",
            Results = results
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task<Result> Check<T>(string name, int size, FileReadCounter io, Func<string, ValueTask<IRecordSession<T>>> open,
        Func<T, (string Key, byte[] Value)> unpack)
    {
        using var directory = new ScratchStoreDirectory();
        var random = new Random(74);
        var expected = Enumerable.Range(0, Count).ToDictionary(i => $"large-{i:D4}", _ =>
        {
            var bytes = new byte[size];
            random.NextBytes(bytes);
            return bytes;
        });
        var inputs = expected.Select(p => (p.Key, Bytes: p.Value.ToArray())).Chunk(16).ToArray();
        var keys = expected.Keys.ToArray();
        var timer = new Stopwatch();
        long start = 0;
        void Begin()
        {
            io.Reset();
            start = GC.GetTotalAllocatedBytes(precise: true);
            timer.Restart();
        }
        Sample End()
        {
            timer.Stop();
            return new(GC.GetTotalAllocatedBytes(precise: true) - start, timer.Elapsed.TotalMilliseconds, io.Snapshot);
        }
        Sample writes;
        await using (var store = await open(directory.FullName))
        {
            Begin();
            foreach (var group in inputs)
            {
                await using var batch = await store.BeginBatchAsync();
                foreach (var pair in group) await batch.SaveOwnedAsync(pair.Key, pair.Bytes);
                await batch.CommitAsync();
            }
            writes = End();
        }
        Begin();
        await using var restored = await open(directory.FullName);
        var recovery = End();
        Begin();
        var records = await restored.ReadManyAsync(keys);
        var reads = End();
        foreach (var item in records)
        {
            var (key, value) = unpack(item);
            if (!expected.Remove(key, out var original) || !value.AsSpan().SequenceEqual(original))
                throw new InvalidDataException("Wrong large value.");
        }
        if (expected.Count != 0 || records.Count != Count) throw new InvalidDataException("Missing large value.");
        return new(name, size, writes, recovery, reads, records.Count);
    }
}
