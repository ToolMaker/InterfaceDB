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
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

[TestClass]
public sealed class ConcurrentRecordTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);
    private delegate ValueTask<IRecordSession<T>> Open<T>(string path, PausedRead reader, int limit,
        int pageBytes, int cacheBytes, IDurableFileSystem? fileSystem = null);

    private static readonly Open<BlockRecord> Blocks = async (path, reader, limit, bytes, cache, files) =>
        await new BlockStoreFactory(files, reader).OpenAsync(path, new()
        {
            MaximumParallelReads = limit, BlockSize = bytes, CacheBytes = cache, ScanBatchRecords = 1
        });
    private static readonly Open<OrderedTreeRecord> Tree = async (path, reader, limit, bytes, cache, files) =>
        await new OrderedTreeStoreFactory(files, reader).OpenAsync(path, new()
        {
            MaximumParallelReads = limit, LeafBytes = bytes, CacheBytes = cache, ScanBatchRecords = 1
        });

    [TestMethod]
    [DataRow(false, 4096, 0)] [DataRow(true, 4096, 0)]
    [DataRow(false, 8192, 16384)] [DataRow(true, 8192, 16384)]
    [DataRow(false, 16384, 16384)] [DataRow(true, 16384, 16384)]
    public Task CapturedLocationsSurviveReplaceGrowDeleteAndReuse(bool tree, int bytes, int cache)
        => tree ? VerifySnapshot(Tree, bytes, cache, r => (r.Key, r.Payload))
                : VerifySnapshot(Blocks, bytes, cache, r => (r.Key, r.Payload));

    private static async Task VerifySnapshot<T>(Open<T> open, int bytes, int cache, Func<T, (string Key, byte[] Value)> unpack)
    {
        using var root = new ScratchDirectory();
        var gate = new PausedRead();
        var original = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["a"] = Enumerable.Repeat((byte)11, 2 * bytes + 117).ToArray(),
            ["b"] = [22], ["c"] = [33], ["d"] = [44]
        };
        var current = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["a"] = [55], ["b"] = Enumerable.Repeat((byte)66, 3 * bytes + 5).ToArray(),
            ["d"] = [44], ["e"] = [77]
        };
        string[] keys = ["e", "d", "c", "b", "a", "a"];
        void Check(IReadOnlyList<T> rows, Dictionary<string, byte[]> expected)
        {
            var actual = rows.Select(unpack).ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal);
            Assert.AreEqual(expected.Count, actual.Count);
            foreach (var pair in expected) CollectionAssert.AreEqual(pair.Value, actual[pair.Key]);
        }

        await using (var store = await open(root.Path, gate, 4, bytes, cache))
        {
            await using (var seed = await store.BeginBatchAsync())
            {
                foreach (var pair in original) await seed.SaveAsync(pair.Key, pair.Value);
                await seed.CommitAsync();
            }
            gate.Arm();
            var held = Task.Run(async () => await store.ReadManyAsync(keys));
            try
            {
                await gate.Entered.WaitAsync(Timeout);
                await using var edits = await store.BeginBatchAsync();
                await edits.SaveAsync("a", current["a"]);
                await edits.SaveAsync("b", current["b"]);
                Assert.IsTrue(await edits.DeleteAsync("c"));
                await edits.SaveAsync("e", current["e"]);
                await Task.Run(async () => await edits.CommitAsync()).WaitAsync(Timeout);
                Check(await store.ReadManyAsync(keys), current);
                await store.SaveOwnedAsync("c", [88]);
                current["c"] = [88];
                Assert.IsFalse(held.IsCompleted);
            }
            finally { gate.Resume(); }
            Check(await held.WaitAsync(Timeout), original);
            Check(await store.ReadManyAsync(keys), current);
        }
        await using var reopened = await open(root.Path, gate, 4, bytes, cache);
        Check(await reopened.ReadManyAsync(keys), current);
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public Task DisposalDrainsActiveReadersAndQueuedCancellationReturnsCapacity(bool tree)
        => tree ? VerifyClose(Tree) : VerifyClose(Blocks);

    private static async Task VerifyClose<T>(Open<T> open)
    {
        using var root = new ScratchDirectory();
        var gate = new PausedRead();
        await using var store = await open(root.Path, gate, 1, 4096, 0);
        var value = Enumerable.Repeat((byte)9, 25_000).ToArray();
        await store.SaveOwnedAsync("key", value.ToArray());
        gate.Arm();
        var held = Task.Run(async () => await store.GetAsync("key"));
        Task close;
        Task<byte[]?> waiting;
        try
        {
            await gate.Entered.WaitAsync(Timeout);
            using var cancel = new CancellationTokenSource();
            var cancelled = store.GetAsync("key", cancel.Token).AsTask();
            Assert.IsFalse(cancelled.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled.WaitAsync(Timeout));
            waiting = store.GetAsync("key").AsTask();
            Assert.IsFalse(waiting.IsCompleted);
            close = store.DisposeAsync().AsTask();
            Assert.IsFalse(close.IsCompleted);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => store.GetAsync("key").AsTask().WaitAsync(Timeout));
            await Assert.ThrowsAsync<IOException>(async () =>
            {
                await using var unexpected = await open(root.Path, new(), 2, 4096, 0);
            });
        }
        finally { gate.Resume(); }
        CollectionAssert.AreEqual(value, await held.WaitAsync(Timeout));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting.WaitAsync(Timeout));
        await close.WaitAsync(Timeout);
        await using var reopened = await open(root.Path, gate, 2, 4096, 0);
        CollectionAssert.AreEqual(value, await reopened.GetAsync("key"));
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public Task NoSlotCrossesAVerificationCallbackOrScanYield(bool tree)
        => tree ? VerifyCallback(Tree) : VerifyCallback(Blocks);

    private static async Task VerifyCallback<T>(Open<T> open)
    {
        using var root = new ScratchDirectory();
        await using var store = await open(root.Path, new(), 1, 4096, 0);
        await store.SaveOwnedAsync("a", [1]);
        await store.SaveOwnedAsync("b", [2]);
        using var deadline = new CancellationTokenSource(Timeout);
        int verified = 0;
        async ValueTask<IReadOnlyList<T>> Verify(IReadOnlyList<string> keys, CancellationToken token)
        {
            verified++;
            return await store.ReadManyAsync(keys, token);
        }
        int seen = 0;
        await foreach (var batch in store.StreamBatchesAsync(deadline.Token, Verify))
        {
            Assert.AreEqual(1, batch.Count);
            CollectionAssert.AreEqual(new byte[] { 2 }, await store.GetAsync("b", deadline.Token));
            await store.SaveOwnedAsync("new", [3], deadline.Token);
            seen++;
        }
        Assert.AreEqual(2, seen);
        Assert.AreEqual(2, verified);
        await foreach (var row in store.StreamAllAsync(deadline.Token))
            CollectionAssert.AreEqual(new byte[] { 3 }, await store.GetAsync("new", deadline.Token));
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public Task ReaderInFlightCannotReturnAfterUncertainCommit(bool tree)
        => tree ? VerifyFault(Tree) : VerifyFault(Blocks);

    private static async Task VerifyFault<T>(Open<T> open)
    {
        using var root = new ScratchDirectory();
        var gate = new PausedRead();
        var files = new FailingFlush();
        await using var store = await open(root.Path, gate, 2, 4096, 0, files);
        await store.SaveOwnedAsync("a", [1]);
        gate.Arm();
        var held = Task.Run(async () => await store.GetAsync("a"));
        try
        {
            await gate.Entered.WaitAsync(Timeout);
            files.Fail = true;
            await Assert.ThrowsAsync<IOException>(() => Task.Run(async () => await store.SaveOwnedAsync("b", [2])).WaitAsync(Timeout));
            Assert.IsFalse(held.IsCompleted);
        }
        finally { gate.Resume(); }
        await Assert.ThrowsAsync<IOException>(() => held.WaitAsync(Timeout));
        await Assert.ThrowsAsync<IOException>(() => store.GetAsync("a").AsTask());
    }

    private sealed class FailingFlush : IDurableFileSystem
    {
        public bool Fail;
        public string DirectoryFlushStrategy => DurableFileSystem.Instance.DirectoryFlushStrategy;
        public void FlushFile(SafeFileHandle handle)
        {
            if (Fail) throw new IOException("Test data file barrier failed.");
            DurableFileSystem.Instance.FlushFile(handle);
        }
        public void FlushDirectory(string path) => DurableFileSystem.Instance.FlushDirectory(path);
        public void PublishFile(string temp, string final) => DurableFileSystem.Instance.PublishFile(temp, final);
        public void ReplaceFile(string temp, string final) => DurableFileSystem.Instance.ReplaceFile(temp, final);
    }
}
