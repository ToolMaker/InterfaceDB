// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Files.Segments;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Engine.Storage.Transactions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

[TestClass]
public sealed class CompactionTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task ClosedStoreRepacksOnlyLiveValuesPreservingIdentityAndExclusiveAccess(bool tree)
        => tree ? Exercise(new OrderedTreeStoreFactory(), new OrderedTreeStoreOptions(), "records.idbtree")
                : Exercise(new BlockStoreFactory(), new BlockStoreOptions(), "records.idbblocks");

    private static async Task Exercise<TOptions, TSession>(IStorageSessionFactory<TOptions, TSession> factory,
        TOptions options, string name)
        where TSession : class, IRecordWriter, IRecordReader, IKeyInventory, IAsyncDisposable
    {
        using var root = new ScratchDirectory();
        var path = Path.Combine(root.Path, name);
        var pack = (IOfflineCompactor<TOptions>)factory;
        await Assert.ThrowsAsync<FileNotFoundException>(() => pack.CompactAsync(root.Path, options).AsTask());
        Assert.IsFalse(File.Exists(path));
        await using (var store = await factory.OpenAsync(root.Path, options))
        {
            await Assert.ThrowsAsync<IOException>(() => pack.CompactAsync(root.Path, options).AsTask());
            await store.SaveOwnedAsync("empty", []);
            await store.SaveOwnedAsync("old", [3]);
            for (var i = 0; i < 16; i++) await store.SaveOwnedAsync("large", Enumerable.Repeat((byte)i, 30_000).ToArray());
            await store.SaveOwnedAsync("注文/6", [8, 6]);
            Assert.IsTrue(await store.DeleteAsync("old"));
        }
        var original = File.ReadAllBytes(path);
        var unowned = path + ".pack-unrelated";
        File.WriteAllText(unowned, "owned by a different operation");
        var result = await pack.CompactAsync(root.Path, options);
        Assert.IsTrue(result.Replaced);
        Assert.AreEqual(3, result.Records);
        Assert.AreEqual((long)original.Length, result.OriginalBytes);
        Assert.IsTrue(result.FinalBytes < result.OriginalBytes / 2);
        Assert.AreEqual(result.FinalBytes, new FileInfo(path).Length);
        CollectionAssert.AreEqual(original[..64], File.ReadAllBytes(path)[..64]);
        Assert.IsFalse((await pack.CompactAsync(root.Path, options)).Replaced);
        Assert.AreEqual("owned by a different operation", File.ReadAllText(unowned));
        Assert.AreEqual(1, Directory.GetFiles(root.Path, "*.pack-*").Length);
        await using var reopened = await factory.OpenAsync(root.Path, options);
        Assert.IsNull(await reopened.GetAsync("old"));
        CollectionAssert.AreEqual(new byte[] { 8, 6 }, await reopened.GetAsync("注文/6"));
        CollectionAssert.AreEqual(Enumerable.Repeat((byte)15, 30_000).ToArray(), await reopened.GetAsync("large"));
        Assert.AreEqual(0, (await reopened.GetAsync("empty"))!.Length);
        await reopened.SaveOwnedAsync("after", [1]);
        Assert.AreEqual(4, await reopened.CountAsync());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RepackVerifiesShuffledKeysInWindowsWithoutRetainingPages(bool tree)
    {
        using var root = new ScratchDirectory();
        using var cancel = new CancellationTokenSource();
        var counter = new Faults("count", cancel);
        if (tree) await Check(new OrderedTreeStoreFactory(reader: counter), new OrderedTreeStoreOptions { CacheBytes = 0 });
        else await Check(new BlockStoreFactory(reader: counter), new BlockStoreOptions { CacheBytes = 0 });

        async Task Check<TOptions, TSession>(IStorageSessionFactory<TOptions, TSession> factory, TOptions options)
            where TSession : class, IRecordReader, IRecordWriter, IAtomicBatchSource<IOwnedRecordBatch>, IAsyncDisposable
        {
            var ids = Enumerable.Range(0, 512).ToArray();
            new Random(4321).Shuffle(ids);
            await using (var store = await factory.OpenAsync(root.Path, options))
            {
                foreach (var group in ids.Chunk(64))
                {
                    await using var batch = await store.BeginBatchAsync();
                    foreach (var i in group) await batch.SaveOwnedAsync($"row-{i:D4}", BitConverter.GetBytes(i));
                    await batch.CommitAsync();
                }
            }

            var start = counter.ReadCalls;
            var result = await ((IOfflineCompactor<TOptions>)factory).CompactAsync(root.Path, options);
            var reads = counter.ReadCalls - start;
            Assert.IsTrue(result.Replaced);
            // Counts application reads, independent of disk cache or scheduling.
            Assert.IsTrue(reads > 0 && reads < ids.Length / 2, $"Expected shared page reads, observed {reads}.");
            await using var reopened = await factory.OpenAsync(root.Path, options);
            foreach (var i in ids)
                CollectionAssert.AreEqual(BitConverter.GetBytes(i), await reopened.GetAsync($"row-{i:D4}"));
        }
    }

    [TestMethod]
    [DataRow(false, "flush")]
    [DataRow(false, "verify")]
    [DataRow(false, "cancel")]
    [DataRow(false, "before")]
    [DataRow(false, "after")]
    [DataRow(true, "flush")]
    [DataRow(true, "verify")]
    [DataRow(true, "cancel")]
    [DataRow(true, "before")]
    [DataRow(true, "after")]
    public async Task FailedCandidateNeverDestroysCommittedData(bool tree, string fault)
    {
        using var root = new ScratchDirectory();
        using var cancel = new CancellationTokenSource();
        var injected = new Faults(fault, cancel);
        if (tree) await Check(new OrderedTreeStoreFactory(), new OrderedTreeStoreFactory(injected, injected),
            new OrderedTreeStoreOptions(), "records.idbtree");
        else await Check(new BlockStoreFactory(), new BlockStoreFactory(injected, injected), new BlockStoreOptions(), "records.idbblocks");

        async Task Check<TOptions, TSession>(IStorageSessionFactory<TOptions, TSession> factory, IOfflineCompactor<TOptions> pack,
            TOptions options, string name) where TSession : class, IRecordReader, IRecordWriter, IAsyncDisposable
        {
            await using (var store = await factory.OpenAsync(root.Path, options))
            {
                for (var i = 0; i < 5; i++) await store.SaveOwnedAsync("key", new byte[16_384]);
                await store.SaveOwnedAsync("key", [6]);
            }
            var path = Path.Combine(root.Path, name);
            var before = File.ReadAllBytes(path);
            Task Act() => pack.CompactAsync(root.Path, options, cancel.Token).AsTask();
            if (fault == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(Act);
            else if (fault == "verify") await Assert.ThrowsAsync<InvalidDataException>(Act);
            else await Assert.ThrowsAsync<IOException>(Act);
            if (fault != "after") CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
            else Assert.IsTrue(new FileInfo(path).Length < before.Length);
            Assert.AreEqual(0, Directory.GetFiles(root.Path, "*.pack-*").Length);
            await using var valid = await factory.OpenAsync(root.Path, options);
            CollectionAssert.AreEqual(new byte[] { 6 }, await valid.GetAsync("key"));
            await valid.SaveOwnedAsync("new", [42]);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RejectsUnrecoveredTailWithoutChangingSource(bool tree)
    {
        using var root = new ScratchDirectory();
        if (tree) await (await new OrderedTreeStoreFactory().OpenAsync(root.Path, new())).DisposeAsync();
        else await (await new BlockStoreFactory().OpenAsync(root.Path, new())).DisposeAsync();
        var file = Path.Combine(root.Path, tree ? "records.idbtree" : "records.idbblocks");
        using (var stream = new FileStream(file, FileMode.Append)) stream.Write([1, 2, 3]);
        var before = File.ReadAllBytes(file);
        if (tree)
            await Assert.ThrowsAsync<InvalidDataException>(() => new OrderedTreeStoreFactory().CompactAsync(root.Path, new()).AsTask());
        else await Assert.ThrowsAsync<InvalidDataException>(() => new BlockStoreFactory().CompactAsync(root.Path, new()).AsTask());
        CollectionAssert.AreEqual(before, File.ReadAllBytes(file));
    }

    private sealed class Faults(string fault, CancellationTokenSource cancel) : IDurableFileSystem, ISegmentWindowReader
    {
        private int _flushes;
        internal int ReadCalls { get; private set; }
        public string DirectoryFlushStrategy => DurableFileSystem.Instance.DirectoryFlushStrategy;
        public void FlushFile(SafeFileHandle handle)
        {
            _flushes++;
            if (fault == "flush") throw new IOException("Refuse candidate flush.");
            DurableFileSystem.Instance.FlushFile(handle);
            if (fault == "cancel" && _flushes == 2) cancel.Cancel();
        }
        public int Read(SafeFileHandle file, Span<byte> destination, long offset, CancellationToken token)
        {
            ReadCalls++;
            var size = SegmentWindowReader.Instance.Read(file, destination, offset, token);
            if (fault == "verify" && _flushes >= 2 && offset == 0 && size > 0) destination[0] ^= 1;
            return size;
        }
        public ValueTask<int> ReadAsync(SafeFileHandle file, Memory<byte> destination, long offset, CancellationToken token)
            => ValueTask.FromResult(Read(file, destination.Span, offset, token));
        public void FlushDirectory(string path) => DurableFileSystem.Instance.FlushDirectory(path);
        public void PublishFile(string temp, string final) => DurableFileSystem.Instance.PublishFile(temp, final);
        public void ReplaceFile(string temp, string final)
        {
            if (fault == "before") throw new IOException("Rename refused.");
            DurableFileSystem.Instance.ReplaceFile(temp, final);
            if (fault == "after") throw new IOException("Directory barrier failed.");
        }
    }
}
