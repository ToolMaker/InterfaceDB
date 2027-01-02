// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Engine.Storage.Transactions;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Development.Experiments.BlockStorage.Comparison;

// Stop only the owned child at a precise maintenance boundary. No exceptions
// or graceful cleanup run in that child before the parent verifies the store.
internal static class CompactionCrashChecks
{
    internal static async Task Run()
    {
        foreach (var stage in new[] { "copy", "ready", "published" })
        {
            await Check("blocks", stage, "records.idbblocks", new BlockStoreFactory(), new BlockStoreOptions());
            await Check("tree", stage, "records.idbtree", new OrderedTreeStoreFactory(), new OrderedTreeStoreOptions());
        }
    }

    internal static async Task Worker(string path, string engine, string stage)
    {
        var files = new SignalAtStage(stage);
        if (engine == "blocks")
            await new BlockStoreFactory(files).CompactAsync(path, new() { MaximumBatchRecords = 8 });
        else if (engine == "tree")
            await new OrderedTreeStoreFactory(files).CompactAsync(path, new() { MaximumBatchRecords = 8 });
        else throw new ArgumentException("Unknown compaction worker engine.");
        throw new InvalidOperationException("The requested compaction boundary was never reached.");
    }

    private static async Task Check<TOptions, TSession>(string engine, string stage, string file,
        IStorageSessionFactory<TOptions, TSession> factory, TOptions options)
        where TSession : class, IRecordReader, IRecordWriter, IKeyInventory, IAtomicBatchSource<IOwnedRecordBatch>, IAsyncDisposable
    {
        using var owned = new ScratchStoreDirectory(crash: true, typed: true);
        var path = Path.Combine(owned.FullName, file);
        static byte[] Value(int i, int revision) => Enumerable.Repeat((byte)(i + revision * 32), 512).ToArray();
        await using (var store = await factory.OpenAsync(owned.FullName, options))
        {
            for (var revision = 0; revision < 3; revision++)
            {
                foreach (var group in Enumerable.Range(0, 24).Chunk(6))
                {
                    await using var batch = await store.BeginBatchAsync();
                    foreach (var id in group) await batch.SaveOwnedAsync($"key-{id:D2}", Value(id, revision));
                    await batch.CommitAsync();
                }
            }
            if (!await store.DeleteAsync("key-08")) throw new InvalidDataException("Fixture deletion failed.");
        }

        var before = File.ReadAllBytes(path);
        var signals = await CrashChecks.InterruptAsync(owned.FullName, engine, stage, 1, 0);
        if (!signals.SetEquals([0])) throw new InvalidDataException("Wrong compaction boundary.");
        var after = File.ReadAllBytes(path);
        if (!after.AsSpan(0, 64).SequenceEqual(before.AsSpan(0, 64)) ||
            (stage == "published" ? after.Length >= before.Length : !after.AsSpan().SequenceEqual(before)))
            throw new InvalidDataException("Unexpected store image after interrupted compaction.");

        var candidates = Directory.GetFiles(owned.FullName, file + ".pack-*");
        if (candidates.Length != (stage == "published" ? 0 : 1))
            throw new InvalidDataException("Unexpected staging file inventory.");
        await using var recovered = await factory.OpenAsync(owned.FullName, options);
        if (await recovered.CountAsync() != 23 || await recovered.GetAsync("key-08") is not null)
            throw new InvalidDataException("Compaction changed the live inventory.");
        for (var i = 0; i < 24; i++)
            if (i != 8 && ((await recovered.GetAsync($"key-{i:D2}")) is not { } bytes ||
                !bytes.AsSpan().SequenceEqual(Value(i, 2))))
                throw new InvalidDataException("Compaction changed a committed value.");
        await recovered.SaveOwnedAsync("after-reopen", [7]);
        if ((await recovered.GetAsync("after-reopen")) is not [7] || candidates.Any(name => !File.Exists(name)))
            throw new InvalidDataException("Recovery lost a new write or cleaned an abandoned file.");
        Console.WriteLine($"{engine} {stage}: 23 exact records, deletion preserved, new write verified, ignored staging files = {candidates.Length}.");
    }

    private sealed class SignalAtStage(string stage) : IDurableFileSystem
    {
        private int _flushes;
        public string DirectoryFlushStrategy => DurableFileSystem.Instance.DirectoryFlushStrategy;
        public void FlushDirectory(string directoryPath) => DurableFileSystem.Instance.FlushDirectory(directoryPath);
        public void PublishFile(string temp, string final) => DurableFileSystem.Instance.PublishFile(temp, final);
        public void FlushFile(SafeFileHandle handle)
        {
            DurableFileSystem.Instance.FlushFile(handle);
            // First flush the private candidate header, then the first eight records.
            if (++_flushes == 2) Signal("copy");
        }
        public void ReplaceFile(string temp, string final)
        {
            Signal("ready");
            DurableFileSystem.Instance.ReplaceFile(temp, final);
            Signal("published");
        }
        private void Signal(string current)
        {
            if (stage != current) return;
            Console.WriteLine(0);
            Console.Out.Flush();
            // Also stop if the harness itself exits unexpectedly.
            Thread.Sleep(TimeSpan.FromSeconds(20));
            throw new TimeoutException("Compaction worker outlived its parent deadline.");
        }
    }
}
