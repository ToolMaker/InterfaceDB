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
    [DataRow("community")]
    [DataRow("full")]
    [DataRow("tree")]
    public async Task DurableJournal_PostFlushFailureCannotBeRetriedAsRefusal(string provider)
    {
        var fault = new LoseBlockAcknowledgement();
        async ValueTask<IEncodedEnvelopeStore> Open()
        {
            if (provider == "tree")
                return await JournaledEncodedEnvelopeStore<OrderedTreeRecord, long>.OpenAsync(
                    new OrderedTreeStoreFactory(fault).Journal, _root, new OrderedTreeStoreOptions());
            var edition = provider == "community" ? TitanEdition.Community : TitanEdition.Full;
            return await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(
                new BlockStoreFactory(fault).Journal, _root, new BlockStoreOptions().ForEdition(edition));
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
    [DataRow(TitanEdition.Community)]
    [DataRow(TitanEdition.Full)]
    public async Task DurableJournal_Titan(TitanEdition edition)
    {
        var factory = new BlockStoreFactory().Journal;
        var options = new BlockStoreOptions().ForEdition(edition);
        await VerifyWindowAsync(() => factory.OpenAsync(Path.Combine(_root, "inventory"), options));
        await VerifyRefusalAsync(async () =>
            await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(factory, Path.Combine(_root, "limits"),
                options with { MaximumBatchRecords = 2 }));
    }

    [TestMethod, DoNotParallelize]
    [DataRow(TitanEdition.Full, 4096, false)]
    [DataRow(TitanEdition.Full, 4096, true)]
    [DataRow(TitanEdition.Full, 8192, false)]
    [DataRow(TitanEdition.Full, 8192, true)]
    [DataRow(TitanEdition.Full, 16384, false)]
    [DataRow(TitanEdition.Full, 16384, true)]
    [DataRow(TitanEdition.Community, 4096, false)]
    [DataRow(TitanEdition.Community, 4096, true)]
    [DataRow(TitanEdition.Community, 8192, false)]
    [DataRow(TitanEdition.Community, 8192, true)]
    [DataRow(TitanEdition.Community, 16384, false)]
    [DataRow(TitanEdition.Community, 16384, true)]
    public Task DurableBatch_Titan(TitanEdition edition, int bytes, bool protobuf)
        => VerifyDurableBatchAsync("Titan", protobuf, async (root, limits, ct) =>
            await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(new BlockStoreFactory().Journal,
                root, new BlockStoreOptions { BlockSize = bytes, MaximumRecordBytes = 16 * 1024 * 1024 }.ForEdition(edition),
                limits, cancellationToken: ct));

    [TestMethod, DoNotParallelize]
    [DataRow(false)]
    [DataRow(true)]
    public Task DurableBatch_Orion(bool protobuf)
        => VerifyDurableBatchAsync("Orion", protobuf, async (root, limits, ct) =>
            await JournaledEncodedEnvelopeStore<OrderedTreeRecord, long>.OpenAsync(
                new OrderedTreeStoreFactory().Journal, root, new OrderedTreeStoreOptions(), limits, cancellationToken: ct));
}
