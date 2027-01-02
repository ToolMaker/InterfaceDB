// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics.Tracing;
using System.Text;
using System.Text.Json;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

[TestClass]
public sealed partial class SegmentedChangeJournalTests
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "InterfaceDB.Transport.Tests", Guid.NewGuid().ToString("N"));
    private const string Root = ScopedEncodedStore.ChangeJournalPrefix;
    private const string Base = Root + "base:";

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_path)) Directory.Delete(_path, recursive: true);
    }

    private static EncodedMutation[] Batch(int first, int count) =>
        Enumerable.Range(first, count).Select(i => new EncodedMutation($"k-{i}", [(byte)i])).ToArray();

    private static ValueTask<EncodedStoreResponse> Changes(IEncodedEnvelopeStore store, string? after, int size = 8)
        => store.ExecuteAsync(new() { Command = EncodedStoreCommand.Changes, PageSize = size, AfterKey = after });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UpgradeRolloverAndDowngradePreserveCursorsAndSnapshots(bool titan)
    {
        async ValueTask<IEncodedEnvelopeStore> Open(ChangeJournalLayout layout) => titan
            ? await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenWithJournalLayoutAsync(
                new BlockStoreFactory().Journal, _path, new BlockStoreOptions { MaximumRecordBytes = 16 * 1024 * 1024 },
                layout, retainedChangeCount: 96)
            : await SegmentCoreEncodedEnvelopeStore.OpenWithJournalLayoutAsync(_path, layout, retainedChangeCount: 96);

        string epoch;
        await using (var legacy = await Open(ChangeJournalLayout.Preserve))
        {
            await legacy.ApplyBatchAsync(Batch(1, 64));
            epoch = Encoding.UTF8.GetString((await Changes(legacy, null)).Payload!).Split(':')[0];
        }

        await using (var writer = await Open(ChangeJournalLayout.Segmented))
        {
            var commit = await writer.ExecuteAsync(new()
            {
                Command = EncodedStoreCommand.ApplyBatch, Mutations = Batch(65, 1), CaptureCommitCursors = true
            });
            Assert.AreEqual($"{epoch}:64", commit.CommitCursors!.Before);
            Assert.AreEqual($"{epoch}:65", commit.CommitCursors.After);
            await using var pinned = ((ICommittedReadSource)writer).TryOpenCommittedRead();
            Assert.IsNotNull(pinned);
            await writer.ApplyBatchAsync(Batch(66, 32));
            await writer.ApplyBatchAsync(Batch(98, 32));
            await writer.PutAsync("k-130", [130]);
            var old = await Changes(pinned, $"{epoch}:63");
            CollectionAssert.AreEqual(new[] { "k-64", "k-65" }, old.Records!.Select(x => x.Key).ToArray());
            Assert.AreEqual($"{epoch}:65", Encoding.UTF8.GetString(old.Payload!));
            Assert.IsTrue((await Changes(writer, $"{epoch}:33")).Found);
            var first = await Changes(writer, $"{epoch}:34", 2);
            Assert.IsFalse(first.Found);
            Assert.AreEqual($"{epoch}:36", first.NextAfterKey);
            Assert.AreEqual("k-35", first.Records![0].Key);
        }

        if (!titan)
        {
            await using var raw = await SegmentCoreStore.OpenAsync(_path);
            var root = await raw.GetAsync(Root);
            Assert.Throws<JsonException>(() => JsonDocument.Parse(root!));
            Assert.IsNotNull(await raw.GetAsync(Base));
        }

        await using (var reopened = await Open(ChangeJournalLayout.Preserve))
        {
            await reopened.ApplyBatchAsync([new("k-129", null), new("k-130", [1])]);
            var across = await Changes(reopened, $"{epoch}:128", 3);
            CollectionAssert.AreEqual(new[] { "k-129", "k-130", "k-129" }, across.Records!.Select(x => x.Key).ToArray());
            Assert.AreEqual($"{epoch}:131", across.NextAfterKey);
            var end = await Changes(reopened, across.NextAfterKey);
            Assert.AreEqual("k-130", end.Records!.Single().Key);
            Assert.IsNull(end.NextAfterKey);
            await reopened.ExecuteAsync(new() { Command = EncodedStoreCommand.Checkpoint });
        }

        await using (var rollback = await Open(ChangeJournalLayout.SingleRecord))
        {
            await rollback.PutAsync("final", [1]);
            Assert.AreEqual("final", (await Changes(rollback, $"{epoch}:132")).Records!.Single().Key);
        }
        if (!titan)
        {
            await using var raw = await SegmentCoreStore.OpenAsync(_path);
            Assert.IsNull(await raw.GetAsync(Base));
            using var root = JsonDocument.Parse((await raw.GetAsync(Root))!);
            Assert.AreEqual(133, root.RootElement.GetProperty("Sequence").GetInt32());
            Assert.AreEqual(96, root.RootElement.GetProperty("Entries").GetArrayLength());
        }
        await using var final = await Open(ChangeJournalLayout.Preserve);
        Assert.AreEqual("k-38", (await Changes(final, $"{epoch}:37")).Records![0].Key);
    }

    [TestMethod]
    [DataRow("Titan")]
    [DataRow("Orion")]
    [DataRow("Atlas")]
    [DataRow("SegmentCore")]
    public async Task DefaultPromotesLongHistoriesOnEmptyCompatibleStoresAndKeepsTheCursor(string provider)
    {
        ValueTask<IEncodedEnvelopeStore> Open() => OpenProvider(provider, _path);
        string cursor;
        await using (var store = await Open())
        {
            await store.ApplyBatchAsync(Batch(1, 64));
            cursor = Encoding.UTF8.GetString((await Changes(store, null)).Payload!);
            await store.PutAsync("first", [1]);
            await store.ExecuteAsync(new() { Command = EncodedStoreCommand.Checkpoint });
        }
        await using (var reopened = await Open())
        {
            await reopened.PutAsync("second", [2]);
            var keys = (await Changes(reopened, cursor)).Records!.Select(row => row.Key).ToArray();
            CollectionAssert.AreEqual(new[] { "first", "second" }, keys);
        }
        switch (provider)
        {
            case "Titan":
                await using (var store = await new BlockStoreFactory().Journal.OpenAsync(_path, new()))
                    Assert.IsTrue(await store.ContainsKeyAsync(Base));
                break;
            case "Orion":
                await using (var store = await new OrderedTreeStoreFactory().Journal.OpenAsync(_path, new()))
                    Assert.IsTrue(await store.ContainsKeyAsync(Base));
                break;
            case "Atlas":
                await using (var store = await new AtlasCoreJournalFactory().OpenAsync(_path, new()))
                    Assert.IsTrue(await store.ContainsKeyAsync(Base));
                break;
            default:
                await using (var store = await SegmentCoreStore.OpenAsync(_path))
                    Assert.IsNotNull(await store.GetAsync(Base));
                break;
        }
    }

    [TestMethod]
    public async Task NewVersionedGenerationKeepsTheCompatibleHistoryFormat()
    {
        var factory = new SegmentCoreGenerationStoreFactory(null, 100_000, null, null, null,
            SegmentCoreTransactionProtocol.ParticipantCommit);
        await using (var store = await factory.OpenAsync(_path, CancellationToken.None))
        {
            await store.ApplyBatchAsync(Batch(1, 64));
            await store.PutAsync("next", [1]);
        }
        await using var raw = await SegmentCoreStore.OpenAsync(_path);
        Assert.IsNull(await raw.GetAsync(Base));
        using var json = JsonDocument.Parse((await raw.GetAsync(Root))!);
        Assert.AreEqual(65, json.RootElement.GetProperty("Sequence").GetInt32());
    }

    [TestMethod]
    public async Task DefaultSegmentedHistorySurvivesBackupRestoreAndConversionForOlderServers()
    {
        var source = Path.Combine(_path, "source");
        var backup = Path.Combine(_path, "backup");
        var restored = Path.Combine(_path, "restored");
        string cursor;
        await using (var writer = await SegmentCoreEncodedEnvelopeStore.OpenAsync(source))
        {
            await writer.ApplyBatchAsync(Batch(1, 63));
            cursor = Encoding.UTF8.GetString((await Changes(writer, null)).Payload!);
            await writer.PutAsync("before-split", [1]);
            await writer.PutAsync("after-split", [2]);
        }
        await using (var raw = await SegmentCoreStore.OpenAsync(source))
        {
            Assert.IsNotNull(await raw.GetAsync(Base));
            Assert.IsNotNull(await raw.GetAsync(Layout));
            await raw.BackupAsync(backup);
        }
        await SegmentCoreStore.RestoreBackupAsync(backup, restored);
        await using (var reopened = await SegmentCoreEncodedEnvelopeStore.OpenAsync(restored))
        {
            await reopened.PutAsync("restored", [3]);
            var replay = await Changes(reopened, cursor);
            CollectionAssert.AreEqual(new[] { "before-split", "after-split", "restored" },
                replay.Records!.Select(record => record.Key).ToArray());
            CollectionAssert.AreEqual(new byte[] { 2 }, await reopened.GetAsync("after-split"));
        }
        await using (var rollback = await SegmentCoreEncodedEnvelopeStore.OpenWithJournalLayoutAsync(
            restored, ChangeJournalLayout.SingleRecord))
            await rollback.PutAsync("converted", [4]);
        await using var legacy = await SegmentCoreStore.OpenAsync(restored);
        Assert.IsNull(await legacy.GetAsync(Base));
        Assert.IsNull(await legacy.GetAsync(Layout));
        using var json = JsonDocument.Parse((await legacy.GetAsync(Root))!);
        Assert.AreEqual(67, json.RootElement.GetProperty("Sequence").GetInt32());
    }

    [TestMethod]
    [DataRow(ChangeJournalLayout.Preserve)]
    [DataRow(ChangeJournalLayout.SingleRecord)]
    public async Task ReopeningAnUnmarkedDocumentWithTheDefaultNeverUpgradesIt(ChangeJournalLayout initial)
    {
        await using (var store = await SegmentCoreEncodedEnvelopeStore.OpenWithJournalLayoutAsync(_path, initial))
        {
            await store.ApplyBatchAsync(Batch(1, 64));
            await store.PutAsync("explicit", [1]);
        }
        await using (var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path))
            await store.PutAsync("next", [2]);
        await using var raw = await SegmentCoreStore.OpenAsync(_path);
        Assert.IsNull(await raw.GetAsync(Base));
        using var json = JsonDocument.Parse((await raw.GetAsync(Root))!);
        Assert.AreEqual(66, json.RootElement.GetProperty("Sequence").GetInt32());
    }

    [TestMethod]
    [DataRow("keys")]
    [DataRow("batch")]
    [DataRow("bytes")]
    [DataRow("keyLength")]
    public async Task DefaultDoesNotConsumeUnbudgetedProviderCapacity(string constraint)
    {
        var factory = new BlockStoreFactory().Journal;
        var options = constraint switch
        {
            "keys" => new BlockStoreOptions { MaximumRecords = 2 },
            "batch" => new BlockStoreOptions { MaximumBatchRecords = 2 },
            "bytes" => new BlockStoreOptions { MaximumBatchBytes = 5 * 1024 * 1024 },
            _ => new BlockStoreOptions { MaximumKeyBytes = 128 }
        };
        await using (var store = await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(factory, _path, options))
        {
            for (byte i = 1; i <= 65; i++) await store.PutAsync("kept", [i]);
            CollectionAssert.AreEqual(new byte[] { 65 }, await store.GetAsync("kept"));
        }
        await using var raw = await factory.OpenAsync(_path, options);
        Assert.IsFalse(await raw.ContainsKeyAsync(Base));
        using var json = JsonDocument.Parse((await raw.GetAsync(Root))!);
        Assert.AreEqual(65, json.RootElement.GetProperty("Sequence").GetInt32());
    }

    [TestMethod]
    [DataRow("orphan")]
    [DataRow("missing")]
    [DataRow("mismatch")]
    [DataRow("truncated")]
    public async Task IncompleteOrMismatchedHistoryBlocksReadsAndCommits(string damage)
    {
        await using (var store = await SegmentCoreEncodedEnvelopeStore.OpenWithJournalLayoutAsync(_path, ChangeJournalLayout.Segmented))
        {
            await store.ApplyBatchAsync(Batch(1, 64));
            await store.PutAsync("k-65", [65]);
        }
        await using (var raw = await SegmentCoreStore.OpenAsync(_path))
        {
            if (damage == "orphan") await raw.DeleteAsync(Root);
            else if (damage == "missing") await raw.DeleteAsync(Base);
            else if (damage == "truncated") await raw.SaveAsync(Root, (await raw.GetAsync(Root))![..12]);
            else await raw.SaveAsync(Base, JsonSerializer.SerializeToUtf8Bytes(new
            {
                Epoch = Guid.NewGuid(), Sequence = 64, Entries = new[] { new { Sequence = 64, Key = "k-64" } }
            }));
        }
        await using (var writer = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path))
        {
            await Assert.ThrowsAsync<InvalidDataException>(async () => await Changes(writer, null));
            await Assert.ThrowsAsync<InvalidDataException>(async () => await writer.PutAsync("blocked", [1]));
        }
        await using var check = await SegmentCoreStore.OpenAsync(_path);
        Assert.IsNull(await check.GetAsync("blocked"));
    }

    private sealed class JournalReads : EventListener
    {
        private int _reads;
        public int Take() => Interlocked.Exchange(ref _reads, 0);
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "InterfaceDB-Transport-Phases") EnableEvents(source, EventLevel.Verbose);
        }
        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventId == 11) Interlocked.Increment(ref _reads);
        }
    }

    [TestMethod, DoNotParallelize]
    [DataRow(ChangeJournalLayout.Segmented, 1024 * 1024, 1)]
    [DataRow(ChangeJournalLayout.Segmented, 0, 2)]
    [DataRow(ChangeJournalLayout.Preserve, 1024 * 1024, 1)]
    public async Task OnlyTheResidentStableSegmentCanSkipARepeatedByteRead(
        ChangeJournalLayout layout, int cacheBytes, int warmReads)
    {
        using var reads = new JournalReads();
        await using var writer = await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenWithJournalLayoutAsync(
            new BlockStoreFactory().Journal, _path, new BlockStoreOptions { CacheBytes = cacheBytes },
            layout, retainedChangeCount: 128);
        var fullReads = layout == ChangeJournalLayout.Segmented ? 2 : 1;
        await writer.ApplyBatchAsync(Batch(1, 64));
        reads.Take();
        await writer.PutAsync("k-65", [65]);
        Assert.AreEqual(1, reads.Take()); // Only a single document prior to activation.
        await writer.PutAsync("k-66", [66]);
        Assert.AreEqual(fullReads, reads.Take()); // First verification of the committed base.
        await writer.PutAsync("k-67", [67]);
        Assert.AreEqual(warmReads, reads.Take());
        await using var pinned = writer.TryOpenCommittedRead();
        Assert.IsNotNull(pinned);
        var epoch = Encoding.UTF8.GetString((await Changes(pinned, null)).Payload!).Split(':')[0];
        Assert.AreEqual(warmReads, reads.Take());
        await writer.ApplyBatchAsync(Batch(68, 61));
        await writer.PutAsync("k-129", [129]); // Rotate the base, keeping the old snapshot alive.
        reads.Take();
        var latest = await Changes(writer, $"{epoch}:128");
        Assert.AreEqual("k-129", latest.Records!.Single().Key);
        Assert.AreEqual(fullReads, reads.Take());
        Assert.AreEqual("k-67", (await Changes(pinned, $"{epoch}:66")).Records!.Single().Key);
        Assert.AreEqual(fullReads, reads.Take()); // Old location cannot borrow a newer proof.
        var current = await Changes(writer, $"{epoch}:127");
        Assert.AreEqual(warmReads, reads.Take()); // The current tail is always verified.
        CollectionAssert.AreEqual(new[] { "k-128", "k-129" }, current.Records!.Select(x => x.Key).ToArray());
    }

    [TestMethod]
    public async Task FailedPromotionCommitsNeitherThePayloadNorTheJournal()
    {
        var factory = new BlockStoreFactory().Journal;
        var options = new BlockStoreOptions { MaximumRecords = 2 };
        string cursor;
        await using (var writer = await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenWithJournalLayoutAsync(
            factory, _path, options, ChangeJournalLayout.Segmented))
        {
            for (byte i = 1; i <= 64; i++) await writer.PutAsync("kept", [i]);
            cursor = Encoding.UTF8.GetString((await Changes(writer, null)).Payload!);
            var rejection = await Assert.ThrowsAsync<EncodedStoreRequestRejectedException>(async () =>
                await writer.PutAsync("kept", [65]));
            Assert.AreEqual(RemoteErrorCode.LimitExceeded, rejection.Code);
            CollectionAssert.AreEqual(new byte[] { 64 }, await writer.GetAsync("kept"));
            Assert.AreEqual(cursor, Encoding.UTF8.GetString((await Changes(writer, null)).Payload!));
        }
        await using var reopened = await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(factory, _path, options);
        CollectionAssert.AreEqual(new byte[] { 64 }, await reopened.GetAsync("kept"));
        await reopened.PutAsync("kept", [66]);
        Assert.AreEqual("kept", (await Changes(reopened, cursor)).Records!.Single().Key);
    }

    [TestMethod]
    [DataRow(ChangeJournalLayout.Segmented)]
    [DataRow(ChangeJournalLayout.Automatic)]
    public async Task HiddenRecordsDoNotCountAsPartitionsOrUserKeys(ChangeJournalLayout layout)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenWithJournalLayoutAsync(
            _path, layout, maximumEnumerationKeys: 2, maximumPartitionKeys: 1);
        var scopes = new[] { DataAccessScope.Partitioned("auth", "alice"), DataAccessScope.Partitioned("auth", "bob") };
        foreach (var scope in scopes)
        {
            IEncodedEnvelopeStore view = new ScopedEncodedStore(store, scope);
            await view.ApplyBatchAsync(Enumerable.Range(1, 64).Select(i => new EncodedMutation($"k-{i}", null)).ToArray());
            await view.PutAsync("k-65", [1]);
            var epoch = Encoding.UTF8.GetString((await Changes(view, null)).Payload!).Split(':')[0];
            var changes = await Changes(view, $"{epoch}:63");
            CollectionAssert.AreEqual(new[] { "k-64", "k-65" }, changes.Records!.Select(x => x.Key).ToArray());
            var page = await view.ExecuteAsync(new() { Command = EncodedStoreCommand.Enumerate, PageSize = 4 });
            Assert.AreEqual("k-65", page.Records!.Single().Key);
            await Assert.ThrowsAsync<EncodedStoreRequestRejectedException>(async () => await view.PutAsync("extra", [2]));
        }
        Assert.IsTrue(((IGenerationStore)store).GetChangePartitions().SetEquals(scopes.Select(s => s.Partition)));
    }
}
