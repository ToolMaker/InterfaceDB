// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Titan;

namespace InterfaceDB.Development.Experiments.BlockStorage.Comparison;

internal static class CrashChecks
{
    internal static async Task Worker(string root, string engine, string mode)
    {
        if (mode is "copy" or "ready" or "published")
        {
            await CompactionCrashChecks.Worker(root, engine, mode);
            return;
        }
        if (engine == "tree") await Write(await new OrderedTreeStoreFactory().OpenAsync(root, new()), mode);
        else if (engine == "blocks") await Write(await new BlockStoreFactory().OpenAsync(root, new()), mode);
        else throw new ArgumentException("Unknown crash worker engine.");
    }

    private static async Task Write<TRecord>(IRecordSession<TRecord> session, string mode)
    {
        await using var store = session;
        if (mode == "puts")
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, 10_000), new ParallelOptions { MaxDegreeOfParallelism = 8 },
                async (i, token) =>
                {
                    await store.SaveOwnedAsync(Key(i, 0), Payload(i, 0), token);
                    Console.WriteLine(i);
                });
            return;
        }
        if (mode != "batch") throw new ArgumentException("Unknown crash worker mode.");
        for (var sequence = 0; sequence < 10_000; sequence++)
        {
            await using var batch = await store.BeginBatchAsync();
            for (var i = 0; i < 8; i++) await batch.SaveOwnedAsync(Key(sequence, i), Payload(sequence, i));
            await batch.CommitAsync();
            Console.WriteLine(sequence); // Report acknowledgement only after the durability barrier.
        }
    }

    internal static async Task Run()
    {
        foreach (var engine in new[] { "blocks", "tree" })
        foreach (var mode in new[] { "batch", "puts" })
        foreach (var delay in new[] { 0, 1, 7, 13, 23 })
            await Check(engine, mode, delay);
    }

    internal static async Task<HashSet<int>> InterruptAsync(string directory, string engine, string mode, int signals, int delay)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("crash-worker");
        start.ArgumentList.Add(directory);
        start.ArgumentList.Add(engine);
        start.ArgumentList.Add(mode);
        using var child = Process.Start(start) ?? throw new IOException("Unable to start crash fixture.");
        var errors = child.StandardError.ReadToEndAsync();
        var acknowledgements = new HashSet<int>();
        void Record(string? line)
        {
            if (!int.TryParse(line, out var sequence) || sequence is < 0 or >= 10_000 || !acknowledgements.Add(sequence))
                throw new IOException("Missing or duplicate worker acknowledgement.");
        }
        try
        {
            for (var i = 0; i < signals; i++)
                Record(await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)));
            if (delay != 0) await Task.Delay(delay);
            if (child.HasExited) throw new IOException("Worker exited before the forced termination.");
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        // Include acknowledgements buffered in the pipe during the delay.
        while (await child.StandardOutput.ReadLineAsync() is { } line) Record(line);
        var error = await errors;
        if (!string.IsNullOrWhiteSpace(error)) throw new IOException("Crash fixture error: " + error);
        return acknowledgements;
    }

    private static async Task Check(string engine, string mode, int delay)
    {
        using var owned = new ScratchStoreDirectory(crash: true);
        var acknowledgements = await InterruptAsync(owned.FullName, engine, mode, mode == "batch" ? 3 : 12, delay);
        if (engine == "tree")
        {
            await using var store = await new OrderedTreeStoreFactory().OpenAsync(owned.FullName, new());
            await Verify(store, store.Statistics.TailBytesRemoved);
        }
        else
        {
            await using var store = await new BlockStoreFactory().OpenAsync(owned.FullName, new());
            await Verify(store, store.Statistics.TailBytesRemoved);
        }

        async Task Verify<TRecord>(IRecordSession<TRecord> recovered, long removed)
        {
            var width = mode == "batch" ? 8 : 1;
            var inventory = await recovered.GetKeysSnapshotAsync();
            var count = await recovered.CountAsync();
            if (count != inventory.Count || count % width != 0 || count < acknowledgements.Count * width)
                throw new InvalidDataException("Crash lost an acknowledged record or exposed a partial batch.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in inventory)
            {
                var parts = key.Split('-');
                if (parts.Length != 3 || !int.TryParse(parts[1], out var sequence) ||
                    !int.TryParse(parts[2], out var item) || item < 0 || item >= width || key != Key(sequence, item) ||
                    sequence < 0 || sequence >= (mode == "batch" ? count / width : 10_000) || !seen.Add(key) ||
                    (await recovered.GetAsync(key)) is not { } bytes || !bytes.AsSpan().SequenceEqual(Payload(sequence, item)))
                    throw new InvalidDataException("Crash recovery content mismatch.");
            }
            foreach (var sequence in acknowledgements)
                for (var i = 0; i < width; i++)
                    if (!seen.Contains(Key(sequence, i))) throw new InvalidDataException("Missing acknowledged item.");
            Console.WriteLine($"{engine} {mode} delay={delay}ms: {acknowledgements.Count * width} acknowledged records, {count} exact records recovered, {removed} tail bytes removed.");
        }
    }

    private static string Key(int sequence, int item) => $"c-{sequence:D6}-{item}";
    private static byte[] Payload(int sequence, int item)
    {
        var bytes = new byte[32 * 1024];
        Array.Fill(bytes, (byte)(sequence + item));
        BinaryPrimitives.WriteInt32LittleEndian(bytes, sequence);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), item);
        return bytes;
    }
}
