// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Development.Tests.Shared;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Resident;
using InterfaceDB.Engine.Storage.Titan;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ControlledFlush = InterfaceDB.Development.Tests.Storage.Blocks.SharedFlushTests.ControlledFlush;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

[TestClass]
public sealed partial class ResidentSessionTests
{
    [TestMethod]
    public void CommonSessionDoesNotRequireLogCataloguesOrHistoricalLeases()
    {
        var common = typeof(IEmbeddedStorageSession<ResidentRecord>);
        Assert.IsTrue(typeof(IRecordSession<ResidentRecord>).IsAssignableFrom(common));
        Assert.IsFalse(typeof(IEmbeddedSessionState).IsAssignableFrom(common));
        Assert.IsFalse(typeof(IRetainedPayloadSource).IsAssignableFrom(common));
    }

    private static ValueTask<IResidentStore> Open(bool tree, string directory, ResidentOptions? resident = null,
        IDurableFileSystem? files = null, ISegmentWindowReader? reader = null, int records = 1000, int scan = 3)
        => tree
            ? ResidentStorage.ForOrderedTree(resident, files, reader).OpenAsync(directory,
                new() { MaximumRecords = records, ScanBatchRecords = scan, CacheBytes = 0 })
            : ResidentStorage.ForBlocks(resident, files, reader).OpenAsync(directory,
                new() { MaximumRecords = records, ScanBatchRecords = scan, CacheBytes = 0 });

    private static ValueTask<IDurableWindowedJournal<ResidentRecord, long>> Journal(bool tree,
        string directory, IDurableFileSystem? files = null)
        => tree ? ResidentStorage.ForOrderedTree(files: files).Journal.OpenAsync(directory, new())
                : ResidentStorage.ForBlocks(files: files).Journal.OpenAsync(directory, new());

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task SharedRecordContract(bool tree)
    {
        using var path = new ScratchDirectory();
        await RecordSessionContract.VerifyAsync<ResidentRecord>(async () => await Open(tree, path.Path),
            r => r.Key, r => r.Payload);
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task SnapshotsBeforeAndDuringDurableFlush(bool tree)
    {
        using var path = new ScratchDirectory();
        using var files = new ControlledFlush();
        await using var journal = await Journal(tree, path.Path, files);
        await RecordSessionContract.VerifyJournalDuringFlushAsync(journal, () => files.Arm(),
            files.InFlight.Task, files.Release);
        Assert.IsGreaterThan(0L, await journal.CheckpointAsync());
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task PreexistingStoreResidentReadsAndOfflineCompactionRoundTrip(bool tree)
    {
        using var path = new ScratchDirectory();
        var probe = new WindowProbe();
        await using (var native = await Native(tree, path.Path))
        {
            await native.SaveOwnedAsync("α", [1, 2, 3]);
            await native.SaveOwnedAsync("large", new byte[100_000]);
            await native.SaveOwnedAsync("empty", []);
        }
        await using (var store = await Open(tree, path.Path, reader: probe))
        {
            Assert.IsGreaterThan(0, probe.Calls);
            var afterOpen = probe.Calls;
            Assert.AreEqual(100_039L, store.Statistics.EncodedBytes);
            Assert.AreEqual(100_000, (await store.GetKeyInventoryAsync()).MaximumFrameBytes);
            var a = await store.GetAsync("α");
            a![0] = 99;
            for (var i = 0; i < 20; i++)
            {
                Assert.AreEqual((byte)1, (await store.GetAsync("α"))![0]);
                var values = await store.ReadManyAsync(["large", "absent", "empty", "large"]);
                Assert.HasCount(2, values);
                Assert.HasCount(100_000, values.Single(r => r.Key == "large").Payload);
                Assert.HasCount(0, values.Single(r => r.Key == "empty").Payload);
            }
            Assert.AreEqual(afterOpen, probe.Calls, "Committed reads accessed the physical window reader.");
            await store.SaveOwnedAsync("α", [5]);
            Assert.IsTrue(await store.DeleteAsync("large"));
            Assert.IsFalse(await store.DeleteAsync("large"));
        }
        var compacted = tree
            ? await ResidentStorage.ForOrderedTree().CompactAsync(path.Path, new())
            : await ResidentStorage.ForBlocks().CompactAsync(path.Path, new());
        Assert.AreEqual(2, compacted.Records);
        await using var after = await Native(tree, path.Path);
        CollectionAssert.AreEqual(new byte[] { 5 }, await after.GetAsync("α"));
        Assert.IsNull(await after.GetAsync("large"));
        Assert.HasCount(0, (await after.GetAsync("empty"))!);
    }

    private interface IAtomicTestStore : IRecordReader, IRecordWriter, IAsyncDisposable { }

    private static async ValueTask<IAtomicTestStore> Native(bool tree, string path)
        => tree ? new NativeView<OrderedTreeRecord>(await new OrderedTreeStoreFactory().OpenAsync(path, new()))
                : new NativeView<BlockRecord>(await new BlockStoreFactory().OpenAsync(path, new()));

    private sealed class NativeView<T>(IRecordSession<T> session) : IAtomicTestStore
    {
        public ValueTask<byte[]?> GetAsync(string key, CancellationToken token = default) => session.GetAsync(key, token);
        public ValueTask<bool> ContainsKeyAsync(string key, CancellationToken token = default) => session.ContainsKeyAsync(key, token);
        public ValueTask SaveOwnedAsync(string key, byte[] payload, CancellationToken token = default)
            => session.SaveOwnedAsync(key, payload, token);
        public ValueTask<bool> DeleteAsync(string key, CancellationToken token = default) => session.DeleteAsync(key, token);
        public ValueTask DisposeAsync() => session.DisposeAsync();
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task WindowsChargeDuplicatesAndKeepPayloadsIndependent(bool tree)
    {
        using var path = new ScratchDirectory();
        await using var journal = await Journal(tree, path.Path);
        await using (var batch = await journal.BeginBatchAsync())
        {
            await batch.SaveAsync("α", new byte[] { 1, 2 });
            await batch.SaveAsync("z", new byte[] { 3 });
            await batch.CommitAsync();
        }
        using var pinned = ((IJournalSnapshotSource<ResidentRecord>)journal).OpenReadSnapshot();
        foreach (var window in new IJournalReadWindow<ResidentRecord>[] { journal, pinned })
        {
            string[] keys = ["α", "z", "α"];
            Assert.IsTrue(window.FitsReadWindow(keys, 34, default));
            Assert.IsFalse(window.FitsReadWindow(keys, 33, default));
            var ordered = (IOrderedJournalWindow<ResidentRecord>)window;
            Assert.IsNull(await ordered.TryReadCompleteWindowAsync(keys, 33, default));
            Assert.IsNull(await ordered.TryReadCompleteWindowAsync(new[] { "missing" }, 100, default));
            var hits = await ordered.TryReadCompleteWindowAsync(keys, 34, default);
            Assert.IsNotNull(hits);
            CollectionAssert.AreEqual(keys, hits.Select(r => r.Key).ToArray());
            hits[0].Payload[0] = 10;
            Assert.AreEqual((byte)1, hits[2].Payload[0]);
            Assert.AreEqual((byte)1, (await window.GetAsync("α"))![0]);
        }
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task RefusedOpenReleasesLeaseAndAllRefusalsPreserveOriginalBytes(bool tree)
    {
        using var path = new ScratchDirectory();
        var options = new ResidentOptions { MaximumResidentBytes = 12 };
        await using (var store = await Open(tree, path.Path, options))
        {
            await store.SaveOwnedAsync("α", [1, 2]);
            Assert.AreEqual(12L, store.Statistics.EncodedBytes);
            await using var batch = await store.BeginBatchAsync();
            await batch.SaveOwnedAsync("α", [3]);
            await batch.SaveOwnedAsync("extra", [4]);
            await Assert.ThrowsAsync<ResidentAdmissionException>(() => batch.CommitAsync().AsTask());
            CollectionAssert.AreEqual(new byte[] { 1, 2 }, await store.GetAsync("α"));
            Assert.IsNull(await store.GetAsync("extra"));
            Assert.AreEqual(1L, store.Statistics.Publications);
        }
        await Assert.ThrowsAsync<ResidentAdmissionException>(async () =>
        {
            await using var rejected = await Open(tree, path.Path, options with { MaximumResidentBytes = 11 });
        });
        await using var reopened = await Open(tree, path.Path, options);
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, await reopened.GetAsync("α"));
        Assert.IsTrue(await reopened.DeleteAsync("α"));
        await reopened.SaveOwnedAsync("new", []);
        Assert.AreEqual(11L, reopened.Statistics.EncodedBytes);
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task ScanKeepsCommittedContentsAndReleasesPins(bool tree)
    {
        using var path = new ScratchDirectory();
        await using var store = await Open(tree, path.Path, new() { MaximumPinnedSnapshots = 1 }, scan: 1);
        await store.SaveOwnedAsync("a", [1]);
        await store.SaveOwnedAsync("b", [2]);
        await using (var scan = store.StreamAllAsync().GetAsyncEnumerator())
        {
            Assert.IsTrue(await scan.MoveNextAsync());
            var other = scan.Current.Key == "a" ? "b" : "a";
            Assert.Throws<InvalidOperationException>(() => store.OpenReadSnapshot());
            await store.DeleteAsync(other);
            await store.SaveOwnedAsync(other, [99]);
            await store.SaveOwnedAsync("new", [4]);
            Assert.IsTrue(await scan.MoveNextAsync());
            Assert.AreEqual(other, scan.Current.Key);
            Assert.AreEqual((byte)(other == "a" ? 1 : 2), scan.Current.Payload[0]);
            Assert.IsFalse(await scan.MoveNextAsync());
        }
        var view = store.OpenReadSnapshot();
        view.Dispose();
        view.Dispose();
        Assert.Throws<ObjectDisposedException>(() => view.GetKeysSnapshot());
        Assert.AreEqual(0, store.Statistics.PinnedSnapshots);
    }

    [TestMethod]
    public async Task InvalidOptionsCannotOpenAStore()
    {
        using var path = new ScratchDirectory();
        Assert.Throws<ArgumentOutOfRangeException>(() => ResidentStorage.ForBlocks(new() { MaximumPinnedSnapshots = 0 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await using var invalid = await ResidentStorage.ForBlocks().OpenAsync(path.Path,
                new() { MaximumParallelReads = 0 });
        });
        Assert.IsFalse(Directory.EnumerateFileSystemEntries(path.Path).Any());
    }
}
