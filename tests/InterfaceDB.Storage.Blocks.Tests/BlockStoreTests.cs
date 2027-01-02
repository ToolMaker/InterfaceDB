// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Development.Tests.Shared;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Records;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

[TestClass]
public sealed class BlockStoreTests
{
    private sealed class Probe : IPageCacheFactory
    {
        internal readonly List<object> Caches = [];
        public IPageCache<T> Create<T>(int capacityBytes) where T : class
        {
            Assert.AreEqual(16384, capacityBytes);
            var cache = PageCacheFactory.Default.Create<T>(capacityBytes);
            Caches.Add(cache);
            return cache;
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PageCachesAreCreatedPerOpenIncludingReopen(bool ordered)
    {
        using var root = new ScratchDirectory();
        var probe = new Probe();
        for (var n = 0; n < 2; n++)
        {
            await using IAsyncDisposable store = ordered
                ? await new OrderedTreeStoreFactory().OpenAsync(root.Path, new() { CacheFactory = probe, CacheBytes = 16384 })
                : await new BlockStoreFactory().OpenAsync(root.Path, new() { CacheFactory = probe, CacheBytes = 16384 });
        }
        Assert.HasCount(2, probe.Caches);
        Assert.AreNotSame(probe.Caches[0], probe.Caches[1]);
    }

    [TestMethod]
    public async Task StorageSession_CompareVerifiedPayloadWithoutChangingEitherBuffer()
    {
        using var root = new ScratchDirectory();
        await using var session = await new BlockStoreFactory().OpenAsync(root.Path, new() { BlockSize = 4096, CacheBytes = 0 });
        await RecordSessionContract.VerifyComparisonAsync(session);
    }

    [TestMethod]
    [DataRow(4_096)]
    [DataRow(8_192)]
    [DataRow(16_384)]
    public async Task CommonRecordSessionContract(int blockSize)
    {
        using var root = new ScratchDirectory();
        var factory = new BlockStoreFactory();
        await RecordSessionContract.VerifyAsync<BlockRecord>(async () => await factory.OpenAsync(root.Path,
            new() { BlockSize = blockSize }), r => r.Key, r => r.Payload);
    }

    [TestMethod]
    public async Task SpanningPayloadsUnicodeKeysEmptyValuesAndDeletesSurviveReopen()
    {
        using var root = new ScratchDirectory();
        var options = new BlockStoreOptions { BlockSize = 4_096 };
        var large = Enumerable.Range(0, 37_000).Select(i => (byte)(i * 19)).ToArray();
        await using (var store = await new BlockStoreFactory().OpenAsync(root.Path, options))
        {
            await using var batch = await store.BeginBatchAsync();
            await batch.SaveAsync("注文-6", large);
            await batch.SaveAsync("order-5", new byte[] { 5 });
            await batch.SaveAsync("order-6", new byte[] { 6 });
            await batch.SaveAsync("empty", ReadOnlyMemory<byte>.Empty);
            await batch.CommitAsync();
            Assert.IsTrue(await store.DeleteAsync("order-5"));
            Assert.IsFalse(await store.DeleteAsync("absent"));
        }
        await using var reopened = await new BlockStoreFactory().OpenAsync(root.Path, options);
        CollectionAssert.AreEqual(large, await reopened.GetAsync("注文-6"));
        CollectionAssert.AreEqual(new byte[] { 6 }, await reopened.GetAsync("order-6"));
        Assert.AreEqual(0, (await reopened.GetAsync("empty"))!.Length);
        Assert.IsNull(await reopened.GetAsync("order-5"));
        Assert.AreEqual(3, await reopened.CountAsync());
    }

    [TestMethod]
    public async Task CacheIsBoundedAndReturnedBuffersCannotChangeCommittedData()
    {
        using var root = new ScratchDirectory();
        await using var store = await new BlockStoreFactory().OpenAsync(root.Path,
            new() { BlockSize = 4_096, CacheBytes = 8_192 });
        for (var i = 0; i < 4; i++) await store.SaveOwnedAsync($"key-{i}", [(byte)i]);
        var copy = await store.GetAsync("key-0");
        copy![0] = 200;
        Assert.AreEqual((byte)0, (await store.GetAsync("key-0"))![0]);
        Assert.IsTrue(store.Statistics.CacheHits >= 1);
        for (var i = 1; i < 4; i++) await store.GetAsync($"key-{i}");
        Assert.IsTrue(store.Statistics.CachedBytes <= 8_192);
        var before = store.Statistics.PageReads;
        await store.GetAsync("key-0");
        Assert.AreEqual(before + 1, store.Statistics.PageReads);
    }

    [TestMethod]
    public async Task OrderedWindowReadsEachPageOnceEvenWhenPersistentPageCacheIsDisabled()
    {
        using var root = new ScratchDirectory();
        await using var store = await new BlockStoreFactory().OpenAsync(root.Path, new() { CacheBytes = 0 });
        await using (var batch = await store.BeginBatchAsync())
        {
            for (var i = 0; i < 512; i++) await batch.SaveOwnedAsync($"k{i:D4}", new byte[24]);
            await batch.CommitAsync();
        }
        var before = store.Statistics.PageReads;
        var records = await store.ReadManyAsync(Enumerable.Range(0, 512).Reverse().Select(i => $"k{i:D4}").ToArray());
        Assert.AreEqual(512, records.Count);
        Assert.AreEqual(2L, store.Statistics.PageReads - before, "A window should read the two packed pages once.");
        Assert.AreEqual(0, store.Statistics.CachedBytes);
        Assert.IsTrue(store.Statistics.WindowPageHits > 500);
        records[0].Payload[0] = 200;
        Assert.AreEqual((byte)0, (await store.GetAsync(records[0].Key))![0]);
    }

    [TestMethod]
    public async Task ScanWindowsRespectByteBudgetAndMultiReadReturnsEveryRequestedRecord()
    {
        using var root = new ScratchDirectory();
        await using var store = await new BlockStoreFactory().OpenAsync(root.Path,
            new() { MaximumRecordBytes = 2_048, MaximumKeyBytes = 64, MaximumBatchBytes = 4_096 });
        for (var i = 0; i < 8; i++) await store.SaveOwnedAsync($"k{i}", new byte[1_200]);
        var count = 0;
        await foreach (var batch in store.StreamBatchesAsync(CancellationToken.None))
        {
            Assert.IsTrue(batch.Sum(r => r.Payload.Length) <= 4_096);
            count += batch.Count;
        }
        Assert.AreEqual(8, count);
        var requested = await store.ReadManyAsync(Enumerable.Range(0, 8).Select(i => $"k{i}").ToArray());
        Assert.AreEqual(8, requested.Count, "A write-batch byte limit must not silently become a read-result limit.");
        Assert.AreEqual(8, await store.CountAsync());
    }

    [TestMethod]
    public async Task ScansKeepCommittedMembershipAndAllowWritesWhileYielding()
    {
        using var root = new ScratchDirectory();
        await using var store = await new BlockStoreFactory().OpenAsync(root.Path, new() { ScanBatchRecords = 1, MaximumParallelReads = 1 });
        await store.SaveOwnedAsync("a", [1]);
        await store.SaveOwnedAsync("b", [2]);
        var observed = new List<byte>();
        await foreach (var item in store.StreamAllAsync())
        {
            observed.Add(item.Payload[0]);
            await store.SaveOwnedAsync("b", [9]).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            var current = await store.GetAsync("b").AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual((byte)9, current![0]);
        }
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, observed);
        Assert.AreEqual((byte)9, (await store.GetAsync("b"))![0]);
    }

    [TestMethod]
    public async Task AtomicBatchIsInvisibleUntilCommittedAndLastStagedValueWins()
    {
        using var root = new ScratchDirectory();
        await using var store = await new BlockStoreFactory().OpenAsync(root.Path, new());
        await using var batch = await store.BeginBatchAsync();
        await batch.SaveOwnedAsync("a", [1]);
        await batch.SaveOwnedAsync("b", [2]);
        await batch.SaveOwnedAsync("a", [3]);
        Assert.AreEqual(0, await store.CountAsync());
        await batch.CommitAsync();
        Assert.AreEqual(2, await store.CountAsync());
        Assert.AreEqual((byte)3, (await store.GetAsync("a"))![0]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => batch.SaveOwnedAsync("c", [4]).AsTask());
    }

    [TestMethod]
    public async Task CancelledAndOversizedBatchesLeaveNoBytesAndDoNotFaultStore()
    {
        using var root = new ScratchDirectory();
        await using var store = await new BlockStoreFactory().OpenAsync(root.Path,
            new() { MaximumRecordBytes = 100, MaximumBatchBytes = 5_000, MaximumBatchRecords = 2 });
        var bytes = store.Statistics.FileBytes;
        await using (var batch = await store.BeginBatchAsync())
        {
            for (var i = 0; i < 2; i++) await batch.SaveOwnedAsync($"k{i}", [1]);
            await Assert.ThrowsAsync<BlockStoreAdmissionException>(() => batch.SaveOwnedAsync("third", [1]).AsTask());
        }
        await using (var batch = await store.BeginBatchAsync())
        {
            await batch.SaveOwnedAsync("cancelled", [1]);
            await Assert.ThrowsAsync<OperationCanceledException>(() => batch.CommitAsync(new(true)).AsTask());
        }
        Assert.AreEqual(bytes, store.Statistics.FileBytes);
        Assert.AreEqual(0, await store.CountAsync());
        await store.SaveOwnedAsync("healthy", [8]);
        Assert.AreEqual(1, await store.CountAsync());
    }

    [TestMethod]
    public async Task ParallelWritersKeepAllRecordsAcrossReopen()
    {
        using var root = new ScratchDirectory();
        await using (var store = await new BlockStoreFactory().OpenAsync(root.Path, new()))
            await Parallel.ForEachAsync(Enumerable.Range(0, 128), new ParallelOptions { MaxDegreeOfParallelism = 8 },
                (i, token) => store.SaveOwnedAsync($"p{i:D4}", BitConverter.GetBytes(i), token));
        await using var reopened = await new BlockStoreFactory().OpenAsync(root.Path, new());
        Assert.AreEqual(128, await reopened.CountAsync());
        for (var i = 0; i < 128; i++) Assert.AreEqual(i, BitConverter.ToInt32((await reopened.GetAsync($"p{i:D4}"))!));
    }

    [TestMethod]
    public async Task FlushFailureDisablesReadsAndWritesUntilExplicitReopen()
    {
        using var root = new ScratchDirectory();
        var files = new FailingFlush();
        await using (var store = await new BlockStoreFactory(files).OpenAsync(root.Path, new()))
        {
            await store.SaveOwnedAsync("before", [1]);
            files.Fail = true;
            await using var batch = await store.BeginBatchAsync();
            await batch.SaveOwnedAsync("a", [2]);
            await batch.SaveOwnedAsync("b", [3]);
            await Assert.ThrowsAsync<IOException>(() => batch.CommitAsync().AsTask());
            await Assert.ThrowsAsync<IOException>(() => store.GetAsync("before").AsTask());
            await Assert.ThrowsAsync<IOException>(() => store.SaveOwnedAsync("later", [4]).AsTask());
        }
        await using var recovered = await new BlockStoreFactory().OpenAsync(root.Path, new());
        Assert.IsTrue(await recovered.ContainsKeyAsync("before"));
        Assert.AreEqual(await recovered.ContainsKeyAsync("a"), await recovered.ContainsKeyAsync("b"));
        Assert.IsFalse(await recovered.ContainsKeyAsync("later"));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(4_100)]
    public async Task IncompleteFinalGroupIsRemovedWithoutReplayingPartOfBatch(int removed)
    {
        using var root = new ScratchDirectory();
        var options = new BlockStoreOptions { BlockSize = 4_096 };
        await using (var store = await new BlockStoreFactory().OpenAsync(root.Path, options))
        {
            await store.SaveOwnedAsync("before", [1]);
            await using var batch = await store.BeginBatchAsync();
            await batch.SaveOwnedAsync("a", new byte[10_000]);
            await batch.SaveOwnedAsync("b", [3]);
            await batch.CommitAsync();
        }
        using (var file = File.OpenWrite(System.IO.Path.Combine(root.Path, "records.idbblocks")))
            file.SetLength(file.Length - removed);
        await using var recovered = await new BlockStoreFactory().OpenAsync(root.Path, options);
        Assert.AreEqual(1, await recovered.CountAsync());
        Assert.IsTrue(await recovered.ContainsKeyAsync("before"));
        Assert.IsFalse(await recovered.ContainsKeyAsync("a"));
        Assert.IsFalse(await recovered.ContainsKeyAsync("b"));
        Assert.IsTrue(recovered.Statistics.TailBytesRemoved > 0);
        await recovered.SaveOwnedAsync("after", [4]);
    }

    [TestMethod]
    public async Task CompleteCorruptBlockFailsClosedAndIsNotTruncated()
    {
        using var root = new ScratchDirectory();
        await using (var store = await new BlockStoreFactory().OpenAsync(root.Path, new()))
            await store.SaveOwnedAsync("record", [4]);
        var path = System.IO.Path.Combine(root.Path, "records.idbblocks");
        var bytes = File.ReadAllBytes(path);
        bytes[100] ^= 1;
        File.WriteAllBytes(path, bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => new BlockStoreFactory().OpenAsync(root.Path, new()).AsTask());
        Assert.AreEqual(bytes.Length, new FileInfo(path).Length);
    }

    [TestMethod]
    public async Task ExclusiveOwnershipAndPersistedBlockSizeAreEnforced()
    {
        using var root = new ScratchDirectory();
        await using (var first = await new BlockStoreFactory().OpenAsync(root.Path, new() { BlockSize = 4_096 }))
            await Assert.ThrowsAsync<IOException>(() => new BlockStoreFactory().OpenAsync(root.Path, new() { BlockSize = 4_096 }).AsTask());
        await Assert.ThrowsAsync<InvalidDataException>(() => new BlockStoreFactory().OpenAsync(root.Path, new() { BlockSize = 8_192 }).AsTask());
        await using var valid = await new BlockStoreFactory().OpenAsync(root.Path, new() { BlockSize = 4_096 });
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(11)]
    public async Task V1LengthFieldsAndUtf8KeysCanCrossPageBoundaries(int remaining)
    {
        using var root = new ScratchDirectory();
        var options = new BlockStoreOptions { BlockSize = 4_096, CacheBytes = 0 };
        // 4064 bytes of page body, 4 bytes for count and 9 for first metadata.
        var first = Enumerable.Repeat((byte)44, 4_064 - 13 - remaining).ToArray();
        var second = Enumerable.Range(0, 10_000).Select(i => (byte)(i * 37)).ToArray();
        const string key = "🙂-注文-6";
        await using (var store = await new BlockStoreFactory().OpenAsync(root.Path, options))
        {
            await using var batch = await store.BeginBatchAsync();
            await batch.SaveOwnedAsync("a", first);
            await batch.SaveOwnedAsync(key, second);
            await batch.CommitAsync();
        }
        await using var reopened = await new BlockStoreFactory().OpenAsync(root.Path, options);
        var rows = await reopened.ReadManyAsync([key, "a", "a"]);
        Assert.AreEqual(2, rows.Count);
        CollectionAssert.AreEqual(first, rows[0].Payload);
        CollectionAssert.AreEqual(second, rows[1].Payload);
        CollectionAssert.AreEqual(second, await reopened.GetAsync(key));
    }

    [TestMethod]
    public async Task UnexpectedEndOfFileLatchesFaultEvenOnAnUncachedRead()
    {
        using var root = new ScratchDirectory();
        var reader = new WindowProbe();
        await using var store = await new BlockStoreFactory(reader: reader).OpenAsync(root.Path, new() { CacheBytes = 0 });
        await store.SaveOwnedAsync("one", [3]);
        reader.ShortRead = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => store.GetAsync("one").AsTask());
        reader.ShortRead = false;
        await Assert.ThrowsAsync<IOException>(() => store.SaveOwnedAsync("two", [4]).AsTask());
        await Assert.ThrowsAsync<IOException>(() => store.ContainsKeyAsync("one").AsTask());
    }

    private sealed class FailingFlush : IDurableFileSystem
    {
        public bool Fail;
        public string DirectoryFlushStrategy => DurableFileSystem.Instance.DirectoryFlushStrategy;
        public void FlushFile(SafeFileHandle handle)
        {
            if (Fail) throw new IOException("Injected block durability failure.");
            DurableFileSystem.Instance.FlushFile(handle);
        }
        public void FlushDirectory(string directoryPath) => DurableFileSystem.Instance.FlushDirectory(directoryPath);
        public void PublishFile(string temporaryPath, string finalPath) => DurableFileSystem.Instance.PublishFile(temporaryPath, finalPath);
        public void ReplaceFile(string temporaryPath, string finalPath) => DurableFileSystem.Instance.ReplaceFile(temporaryPath, finalPath);
    }
}

internal sealed class ScratchDirectory : IDisposable
{
    private readonly string _parent = System.IO.Path.GetFullPath(OperatingSystem.IsWindows()
        ? @"C:\Temp\InterfaceDB-BlocksTests" : System.IO.Path.Combine(System.IO.Path.GetTempPath(), "InterfaceDB-BlocksTests"));
    public string Path { get; }
    public ScratchDirectory()
    {
        Directory.CreateDirectory(_parent);
        Path = System.IO.Path.Combine(_parent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }
    public void Dispose()
    {
        var owned = new DirectoryInfo(Path);
        if (owned.Parent?.FullName != _parent || owned.LinkTarget is not null
            || owned.Parent.LinkTarget is not null || !Guid.TryParseExact(owned.Name, "N", out _))
            throw new IOException("Unexpected test cleanup target.");
        RejectLinks(owned);
        owned.Delete(true);
    }
    private static void RejectLinks(DirectoryInfo root)
    {
        foreach (var entry in root.EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Unexpected link in test data.");
            if (entry is DirectoryInfo child) RejectLinks(child);
        }
    }
}
