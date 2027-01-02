// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class CommitBarrierTests
{
    [TestMethod]
    [DataRow(ContractRepositoryType.Blocks, false)]
    [DataRow(ContractRepositoryType.Blocks, true)]
    [DataRow(ContractRepositoryType.OrderedTree, false)]
    [DataRow(ContractRepositoryType.OrderedTree, true)]
    [DataRow(ContractRepositoryType.SegmentCore, false)]
    [DataRow(ContractRepositoryType.AtlasCore, false)]
    [DataRow(ContractRepositoryType.FileSystem, false)]
    public async Task WriteOptions_EmbeddedRepositoryExposesOnlyTheActiveGuarantee(ContractRepositoryType kind, bool resident)
    {
        var config = new TenantConfig(_root, kind);
        ServiceProvider Open(WriteAcknowledgement mode)
        {
            var services = new ServiceCollection();
            var policy = StoragePolicy.Default with
            {
                UsePersistentSearchIndexCatalog = false, WatchStorageChanges = false,
                Writes = new(StorageWritePath.PreferDirect, mode)
            };
            switch (kind)
            {
                case ContractRepositoryType.Blocks when resident:
                    services.AddResidentBlockRepository(config, storagePolicy: policy);
                    break;
                case ContractRepositoryType.Blocks:
                    services.AddBlockRepository(config, storagePolicy: policy);
                    break;
                case ContractRepositoryType.OrderedTree when resident:
                    services.AddResidentOrderedTreeRepository(config, storagePolicy: policy);
                    break;
                case ContractRepositoryType.OrderedTree:
                    services.AddOrderedTreeRepository(config, storagePolicy: policy);
                    break;
                case ContractRepositoryType.SegmentCore:
                    services.AddSegmentCoreRepository(config, storagePolicy: policy);
                    break;
                case ContractRepositoryType.AtlasCore:
                    services.AddAtlasCoreRepository(config, storagePolicy: policy);
                    break;
                case ContractRepositoryType.FileSystem:
                    services.AddFileRepository(config, storagePolicy: policy);
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(kind));
            }
            return services.BuildServiceProvider();
        }

        await using (var first = Open(WriteAcknowledgement.AfterWrite))
        {
            var repository = first.GetRequiredKeyedService<IEnvelopeMetadataRepository<ITenantRecord>>("tenants");
            Assert.AreEqual(StorageDurabilityMode.Performance, repository.CommitDurability);
            await repository.InitializeAsync();
            await repository.SaveAsync(new TenantRecord { TenantId = "one", Text = "saved" });
            if (kind == ContractRepositoryType.FileSystem) Assert.IsNull(repository.CommitBarrier);
            else
            {
                Assert.IsNotNull(repository.CommitBarrier);
                await repository.CommitBarrier.FlushCommitsAsync();
            }
        }
        await using var next = Open(WriteAcknowledgement.AfterFlush);
        var reopened = next.GetRequiredKeyedService<IEnvelopeMetadataRepository<ITenantRecord>>("tenants");
        Assert.AreEqual(StorageDurabilityMode.Durable, reopened.CommitDurability);
        await reopened.InitializeAsync();
        Assert.AreEqual("saved", (await reopened.QuerySingleAsync(_ => true)).Text);
    }

    [TestMethod]
    [DataRow("Atlas")]
    [DataRow("AtlasParticipant")]
    [DataRow("Segment")]
    [DataRow("SegmentParticipant")]
    public async Task WriteOptions_SingleRecordsAndDeletesShareALaterBarrier(string engine)
    {
        var files = new TraceFiles();
        var writes = new StorageWriteOptions(Acknowledgement: WriteAcknowledgement.AfterWrite);

        async Task CheckAsync(IStorageCommitBarrier barrier, Func<byte[], ValueTask> put, Func<ValueTask<bool>> delete)
        {
            // First touch can still publish a new partition and its metadata.
            await put([1]);
            await barrier.FlushCommitsAsync();
            files.Events.Clear();
            await put([2]);
            await put([3]);
            Assert.IsTrue(await delete());
            files.CheckFlush(false);
            await barrier.FlushCommitsAsync();
            Assert.AreEqual(1, files.Events.Count(x => x == "flush"), string.Join(", ", files.Events));
            files.Events.Clear();
            await barrier.FlushCommitsAsync();
            files.CheckFlush(false);
            await put([4]);
            files.CheckFlush(false);
            await barrier.FlushCommitsAsync();
            files.CheckFlush();
        }

        if (engine.StartsWith("Atlas", StringComparison.Ordinal))
        {
            var options = AtlasOptions(engine) with { Writes = writes, DurableFileSystem = files };
            await using (var store = await AtlasCoreStore.OpenAsync(_root, options))
                await CheckAsync(store, bytes => store.SaveAsync("k", bytes), () => store.DeleteAsync("k"));
            await using var next = await AtlasCoreStore.OpenAsync(_root, AtlasOptions(engine));
            CollectionAssert.AreEqual(new byte[] { 4 }, await next.GetAsync("k"));
        }
        else
        {
            var options = SegmentOptions(engine) with { Writes = writes, DurableFileSystem = files };
            await using (var store = await SegmentCoreStore.OpenAsync(_root, options))
                await CheckAsync(store, bytes => store.SaveAsync("k", bytes), () => store.DeleteAsync("k"));
            await using var next = await SegmentCoreStore.OpenAsync(_root, SegmentOptions(engine));
            CollectionAssert.AreEqual(new byte[] { 4 }, await next.GetAsync("k"));
        }
    }

    [TestMethod]
    [DataRow("Titan")]
    [DataRow("Orion")]
    [DataRow("Atlas")]
    [DataRow("AtlasParticipant")]
    [DataRow("Segment")]
    [DataRow("SegmentParticipant")]
    public async Task WriteOptions_ExplicitAcknowledgementAndReopen(string engine)
    {
        var files = new TraceFiles();
        var early = new StorageWriteOptions(StorageWritePath.PreferDirect, WriteAcknowledgement.AfterWrite);
        await using (var writer = await Journal(engine, _root, files, early))
        {
            var info = ((IStorageCommitDiagnostics)writer).CommitInfo!;
            Assert.AreEqual(early, info.Writes);
            Assert.IsFalse(info.ConfirmsDurability);
            Assert.IsFalse(info.DirectWriterOpened, "A file system without direct I/O must stay buffered.");
            Assert.AreEqual(CommitBarrier.AfterWrite, info.Barrier);
            Assert.IsFalse(writer.Capabilities.HasFlag(EncodedStoreCapabilities.DurableCommits));
            Assert.IsTrue(writer.Capabilities.HasFlag(EncodedStoreCapabilities.AfterWriteCommits));
            await writer.PutAsync("keep", [1]);
            await writer.PutAsync("delete", [3]);
            files.Events.Clear();
            await writer.PutAsync("keep", [2]);
            await writer.DeleteAsync("delete");
            if (engine is "Titan" or "Orion") files.CheckFlush(false);
            CollectionAssert.AreEqual(new byte[] { 2 }, await writer.GetAsync("keep"));
            files.Events.Clear();
            var barrier = (IStorageCommitBarrier)writer;
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await barrier.FlushCommitsAsync(new CancellationToken(true)));
            await barrier.FlushCommitsAsync();
            files.CheckFlush();
            if (engine is "Titan" or "Orion")
            {
                await barrier.FlushCommitsAsync();
                files.CheckFlush(false);
            }
        }
        await using var next = await Journal(engine, _root, files,
            new StorageWriteOptions(Acknowledgement: WriteAcknowledgement.AfterFlush));
        Assert.IsTrue(((IStorageCommitDiagnostics)next).CommitInfo!.ConfirmsDurability);
        Assert.IsTrue(next.Capabilities.HasFlag(EncodedStoreCapabilities.DurableCommits));
        Assert.IsFalse(next.Capabilities.HasFlag(EncodedStoreCapabilities.AfterWriteCommits));
        CollectionAssert.AreEqual(new byte[] { 2 }, await next.GetAsync("keep"));
        Assert.IsNull(await next.GetAsync("delete"));
        files.Events.Clear();
        await next.PutAsync("keep", [4]);
        files.CheckFlush();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WriteOptions_FailedBarrierDoesNotConfirmFurtherCommits(bool early)
    {
        var files = new TraceFiles();
        var writes = new StorageWriteOptions(Acknowledgement: early
            ? WriteAcknowledgement.AfterWrite : WriteAcknowledgement.AfterFlush);
        await using var store = await new BlockStoreFactory(files).OpenAsync(_root, new() { Writes = writes });
        var barrier = (IStorageCommitBarrier)store;
        files.FailNextFlush = true;
        if (early)
        {
            await store.SaveOwnedAsync("a", [1]);
            await store.SaveOwnedAsync("b", [2]);
            Assert.IsTrue(files.FailNextFlush);
            await Assert.ThrowsAsync<IOException>(async () => await barrier.FlushCommitsAsync());
        }
        else await Assert.ThrowsAsync<IOException>(async () => await store.SaveOwnedAsync("a", [1]));
        Assert.IsFalse(files.FailNextFlush);
        await Assert.ThrowsAsync<IOException>(async () => await store.SaveOwnedAsync("c", [3]));
        await Assert.ThrowsAsync<IOException>(async () => await barrier.FlushCommitsAsync());
    }

    [TestMethod]
    [DataRow(WriteAcknowledgement.AfterFlush)]
    [DataRow(WriteAcknowledgement.AfterWrite)]
    public async Task WriteOptions_AlignedDirectRoundTripAndBufferedCompaction(WriteAcknowledgement acknowledgement)
    {
        var factory = new BlockStoreFactory();
        var options = new BlockStoreOptions { Writes = new(StorageWritePath.PreferDirect, acknowledgement) };
        var bytes = new byte[73_903];
        new Random(31).NextBytes(bytes);
        using var observations = new Selections();
        await using (var writer = await factory.OpenAsync(_root, options))
        {
            await writer.SaveOwnedAsync("key", [1]);
            await writer.SaveOwnedAsync("key", bytes);
            Assert.AreEqual(acknowledgement == WriteAcknowledgement.AfterFlush, writer.CommitInfo!.ConfirmsDurability);
            await ((IStorageCommitBarrier)writer).FlushCommitsAsync();
            CollectionAssert.AreEqual(bytes, await writer.GetAsync("key"));
            bool direct = writer.CommitInfo.DirectWriterOpened;
            TestContext.WriteLine($"Direct writer opened = {direct}, volume = {writer.CommitInfo.FileSystem}");
            if (direct)
                Assert.IsTrue(observations.Events.Any(e => e.Name == Selections.Storage && e.Id == 3
                    && (int)e.Values[0]! > 0 && (int)e.Values[1]! == 0));
        }
        await factory.CompactAsync(_root, new());
        await using (var ordinary = await factory.OpenAsync(_root, new()))
        {
            Assert.IsFalse(ordinary.CommitInfo!.DirectWriterOpened);
            CollectionAssert.AreEqual(bytes, await ordinary.GetAsync("key"));
            await ordinary.SaveOwnedAsync("next", [5]);
        }
        await using (var reopened = await factory.OpenAsync(_root, options))
            CollectionAssert.AreEqual(new byte[] { 5 }, await reopened.GetAsync("next"));
        var path = JournalPath(_root, "Titan");
        using (var h = File.OpenHandle(path, FileMode.Open, FileAccess.Write)) RandomAccess.Write(h, [1], 81);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await using var invalid = await factory.OpenAsync(_root, options);
        });
    }

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task WriteOptions_ExistingFormatAndBufferedEdgesRemainIntact()
    {
        var factory = new BlockStoreFactory();
        await using (var ordinary = await factory.OpenAsync(_root, new())) await ordinary.SaveOwnedAsync("key", [7]);
        var path = JournalPath(_root, "Titan");
        var header = ReadHeader(path);
        await using (var writer = await factory.OpenAsync(_root, new() { Writes = new(StorageWritePath.PreferDirect) }))
        {
            CollectionAssert.AreEqual(new byte[] { 7 }, await writer.GetAsync("key"));
            await writer.SaveOwnedAsync("more", new byte[10240]);
        }
        CollectionAssert.AreEqual(header, ReadHeader(path));
        using var file = File.OpenHandle(Path.Combine(_root, "split"), FileMode.CreateNew, FileAccess.ReadWrite);
        var direct = new TestWriter(file);
        var body = new byte[12_640];
        new Random(37).NextBytes(body);
        CommitOutput.Write(file, direct, body, 83);
        Assert.AreEqual(8192, direct.DirectBytes);
        var response = new byte[body.Length];
        Assert.AreEqual(response.Length, RandomAccess.Read(file, response, 83));
        CollectionAssert.AreEqual(body, response);
        direct.Fail = true;
        Assert.ThrowsExactly<IOException>(() => CommitOutput.Write(file, direct, body, 0));
        Assert.AreEqual(2, direct.Calls, "A failed direct submission must never be retried.");
    }

    private sealed class TestWriter(SafeFileHandle handle) : IDirectFileWriter
    {
        public SafeFileHandle Handle => handle;
        public int Alignment => 4096;
        public bool Fail;
        public int Calls, DirectBytes;
        public void Write(ReadOnlySpan<byte> bytes, long offset)
        {
            Calls++;
            if (Fail) throw new IOException("Injected direct write failure.");
            Assert.AreEqual(0L, offset % Alignment);
            Assert.AreEqual(0, bytes.Length % Alignment);
            DirectBytes += bytes.Length;
            RandomAccess.Write(Handle, bytes, offset);
        }
        public void Dispose() { }
    }

    [TestMethod]
    public void WriteOptions_RejectAmbiguityAndDoNotDowngradeDurableDefaults()
    {
        Assert.AreEqual(511, (int)EncodedStoreCapabilities.All);
        Assert.ThrowsExactly<ArgumentException>(() => TransportValidation.Capabilities(EncodedStoreCapabilities.Read));
        Assert.ThrowsExactly<ArgumentException>(() => TransportValidation.Capabilities(
            EncodedStoreCapabilities.All | EncodedStoreCapabilities.AfterWriteCommits));
        Assert.ThrowsExactly<ArgumentException>(() => TransportValidation.Capabilities(
            EncodedStoreCapabilities.All | (EncodedStoreCapabilities)1024));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            new StorageWriteOptions(Acknowledgement: WriteAcknowledgement.AfterWrite).Validate(requireDurable: true));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new StorageWriteOptions((StorageWritePath)99).Validate());
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new StorageWriteOptions(Acknowledgement: (WriteAcknowledgement)99).Validate());
    }
}
