// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Repositories;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    [TestMethod]
    [DataRow("titan")]
    [DataRow("tree")]
    public async Task DurableJournal_PostFlushFailureCannotBeRetriedAsRefusal(string provider)
    {
        var fault = new LoseBlockAcknowledgement();
        async ValueTask<IEncodedEnvelopeStore> Open()
        {
            if (provider == "tree")
                return await JournaledEncodedEnvelopeStore<OrderedTreeRecord, long>.OpenAsync(
                    new OrderedTreeStoreFactory(fault).Journal, _root, new OrderedTreeStoreOptions());
            return await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(
                new BlockStoreFactory(fault).Journal, _root, new BlockStoreOptions());
        }
        var changes = new EncodedStoreRequest { Command = EncodedStoreCommand.Changes, PageSize = 10 };
        await using (var store = await Open())
        {
            await store.PutAsync("data", [1]);
            changes = changes with { AfterKey = System.Text.Encoding.UTF8.GetString((await store.ExecuteAsync(changes)).Payload!) };
            var snapshots = (ICommittedReadSource)store;
            await using var pinned = snapshots.TryOpenCommittedRead()!;
            fault.Armed = true;
            await Assert.ThrowsAsync<IOException>(async () => await store.ApplyBatchAsync([new("data", [2]), new("more", [3])]));
            Assert.IsFalse(fault.Armed);
            await Assert.ThrowsAsync<IOException>(async () => await store.GetAsync("data"));
            Assert.Throws<IOException>(() => snapshots.TryOpenCommittedRead());
            await Assert.ThrowsAsync<IOException>(async () => await pinned.GetAsync("data"));
        }
        await using var recovered = await Open();
        CollectionAssert.AreEqual(new byte[] { 2 }, await recovered.GetAsync("data"));
        CollectionAssert.AreEqual(new byte[] { 3 }, await recovered.GetAsync("more"));
        var feed = await recovered.ExecuteAsync(changes);
        Assert.IsFalse(feed.Found);
        CollectionAssert.AreEqual(new[] { "data", "more" }, feed.Records!.Select(r => r.Key).ToArray());
    }

    private sealed class LoseBlockAcknowledgement : IDurableFileSystem
    {
        public bool Armed;
        public void FlushFile(SafeFileHandle handle)
        {
            DurableFileSystem.Instance.FlushFile(handle);
            if (!Armed) return;
            Armed = false;
            throw new BlockStoreAdmissionException("A submitted flush is never a pre-commit rejection.");
        }
        public string DirectoryFlushStrategy => DurableFileSystem.Instance.DirectoryFlushStrategy;
        public void FlushDirectory(string path) => DurableFileSystem.Instance.FlushDirectory(path);
        public void PublishFile(string source, string target) => DurableFileSystem.Instance.PublishFile(source, target);
        public void ReplaceFile(string source, string target) => DurableFileSystem.Instance.ReplaceFile(source, target);
    }

    [TestMethod]
    public async Task DurableJournal_Orion()
    {
        var factory = new OrderedTreeStoreFactory().Journal;
        await VerifyWindowAsync(() => factory.OpenAsync(Path.Combine(_root, "inventory"), new()));
        await VerifyRefusalAsync(async () =>
            await JournaledEncodedEnvelopeStore<OrderedTreeRecord, long>.OpenAsync(factory, Path.Combine(_root, "limits"),
                new OrderedTreeStoreOptions { MaximumBatchRecords = 2 }));
    }

    [TestMethod]
    public async Task DurableJournal_Titan()
    {
        var factory = new BlockStoreFactory().Journal;
        var options = new BlockStoreOptions();
        await VerifyWindowAsync(() => factory.OpenAsync(Path.Combine(_root, "inventory"), options));
        await VerifyRefusalAsync(async () =>
            await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(factory, Path.Combine(_root, "limits"),
                options with { MaximumBatchRecords = 2 }));
    }

    [TestMethod, DoNotParallelize]
    [DataRow(4096, false)]
    [DataRow(4096, true)]
    [DataRow(8192, false)]
    [DataRow(8192, true)]
    [DataRow(16384, false)]
    [DataRow(16384, true)]
    public Task DurableBatch_Titan(int bytes, bool protobuf)
        => VerifyDurableBatchAsync("Titan", protobuf, async (root, limits, ct) =>
            await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(new BlockStoreFactory().Journal,
                root, new BlockStoreOptions { BlockSize = bytes, MaximumRecordBytes = 16 * 1024 * 1024 },
                limits, cancellationToken: ct));

    [TestMethod, DoNotParallelize]
    [DataRow(false)]
    [DataRow(true)]
    public Task DurableBatch_Orion(bool protobuf)
        => VerifyDurableBatchAsync("Orion", protobuf, async (root, limits, ct) =>
            await JournaledEncodedEnvelopeStore<OrderedTreeRecord, long>.OpenAsync(
                new OrderedTreeStoreFactory().Journal, root, new OrderedTreeStoreOptions(), limits, cancellationToken: ct));
}
