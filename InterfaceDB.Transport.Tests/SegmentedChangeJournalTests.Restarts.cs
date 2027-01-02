// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class SegmentedChangeJournalTests
{
    private const string Layout = JournaledEncodedEnvelopeStore<BlockRecord, long>.LayoutKey;

    private static async ValueTask<IEncodedEnvelopeStore> OpenProvider(string provider, string path,
        int maximum = 100_000) => provider switch
    {
        "Titan" => await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(
            new BlockStoreFactory().Journal, path, new BlockStoreOptions(), maximumEnumerationKeys: maximum),
        "Orion" => await JournaledEncodedEnvelopeStore<OrderedTreeRecord, long>.OpenAsync(
            new OrderedTreeStoreFactory().Journal, path, new OrderedTreeStoreOptions(), maximumEnumerationKeys: maximum),
        "Atlas" => await JournaledEncodedEnvelopeStore<AtlasCoreRecord, AtlasCoreCheckpointResult>.OpenAsync(
            new AtlasCoreJournalFactory(), path, new AtlasCoreOptions(), maximumEnumerationKeys: maximum),
        "SegmentCore" => await SegmentCoreEncodedEnvelopeStore.OpenAsync(path, maximumEnumerationKeys: maximum),
        "SegmentCoreWAL" => await SegmentCoreEncodedEnvelopeStore.OpenAsync(path, maximumEnumerationKeys: maximum,
            transactionProtocol: SegmentCoreTransactionProtocol.MutationWriteAheadLog),
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };

    private static async Task<byte[]?> Raw(string provider, string path, string key)
    {
        switch (provider)
        {
            case "Titan":
                await using (var store = await new BlockStoreFactory().Journal.OpenAsync(path, new()))
                    return await store.GetAsync(key);
            case "Orion":
                await using (var store = await new OrderedTreeStoreFactory().Journal.OpenAsync(path, new()))
                    return await store.GetAsync(key);
            case "Atlas":
                await using (var store = await new AtlasCoreJournalFactory().OpenAsync(path, new()))
                    return await store.GetAsync(key);
            case "SegmentCoreWAL":
                await using (var store = await SegmentCoreStore.OpenAsync(path, WalOptions))
                    return await store.GetAsync(key);
            default:
                await using (var store = await SegmentCoreStore.OpenAsync(path))
                    return await store.GetAsync(key);
        }
    }

    private static SegmentCoreOptions WalOptions => new() { TransactionProtocol = SegmentCoreTransactionProtocol.MutationWriteAheadLog };

    private static ChangeJournalSelection Decision(IEncodedEnvelopeStore store) =>
        ((IChangeJournalDiagnostics)store).JournalSelection;

    [TestMethod]
    [DataRow("Titan")]
    [DataRow("Orion")]
    [DataRow("Atlas")]
    [DataRow("SegmentCore")]
    public async Task AutomaticLayoutSurvivesEveryRolloverBoundary(string provider)
    {
        foreach (int n in new[] { 0, 1, 40, 63, 64, 65 })
        {
            string path = Path.Combine(_path, n.ToString());
            await using (var store = await OpenProvider(provider, path))
            {
                Assert.AreEqual(ChangeJournalReason.EmptyStore, Decision(store).Reason);
                if (n != 0) await store.ApplyBatchAsync(Batch(1, Math.Min(64, n)));
                if (n == 65) await store.PutAsync("k-65", [65]);
            }
            Assert.AreEqual(n != 0, await Raw(provider, path, Layout) is not null);
            await using (var reopened = await OpenProvider(provider, path))
            {
                Assert.AreEqual(n == 0 ? ChangeJournalReason.EmptyStore : ChangeJournalReason.Recorded,
                    Decision(reopened).Reason);
                Assert.AreEqual(ChangeJournalLayout.Segmented, Decision(reopened).Effective);
                if (n < 64) await reopened.ApplyBatchAsync(Batch(n + 1, 64 - n));
                var cursor = Encoding.UTF8.GetString((await Changes(reopened, null)).Payload!);
                await reopened.PutAsync("last", [123]);
                var next = await Changes(reopened, cursor);
                Assert.AreEqual("last", next.Records!.Single().Key);
                Assert.IsTrue(((IGenerationStore)reopened).GetChangePartitions().SetEquals([""]));
                await Assert.ThrowsAsync<ArgumentException>(async () => await reopened.GetAsync(Layout));
            }
            Assert.IsNotNull(await Raw(provider, path, Base), $"No stable history after restarting at {n}.");
        }
    }

    [TestMethod]
    [DataRow("Titan")]
    [DataRow("Orion")]
    [DataRow("Atlas")]
    [DataRow("SegmentCore")]
    public async Task PartitionsCreatedAfterOneAndSeveralRestartsShareTheRecordedChoice(string provider)
    {
        await using (var first = await OpenProvider(provider, _path)) await first.PutAsync("first", [1]);
        foreach (var name in new[] { "alice", "bob" })
        {
            var scope = DataAccessScope.Partitioned("test", name);
            await using (var next = await OpenProvider(provider, _path))
            {
                Assert.IsTrue(Decision(next).RecordedOnOpen);
                IEncodedEnvelopeStore view = new ScopedEncodedStore(next, scope);
                await view.ApplyBatchAsync(Batch(1, 64));
            }
            await using (var next = await OpenProvider(provider, _path))
            {
                IEncodedEnvelopeStore view = new ScopedEncodedStore(next, scope);
                await view.PutAsync("last", [1]);
                var page = await view.ExecuteAsync(new() { Command = EncodedStoreCommand.Enumerate, PageSize = 8 });
                Assert.IsTrue(page.Records!.All(item => !item.Key.StartsWith(Root, StringComparison.Ordinal)));
            }
            Assert.IsNotNull(await Raw(provider, _path, Base + scope.Partition));
        }
    }

    [TestMethod]
    [DataRow("Titan")]
    [DataRow("Orion")]
    [DataRow("Atlas")]
    [DataRow("SegmentCore")]
    [DataRow("SegmentCoreWAL")]
    public async Task InsufficientHeadroomOnReopenPreservesTheChoiceAndCursor(string provider)
    {
        // Leave too little capacity for all configured partitions, even for
        // providers with the maximum 32-bit record budget. This is a limit,
        // not a request to allocate that many keys.
        const int largeKeyBudget = int.MaxValue / 3 + 1;
        await using (var initial = await OpenProvider(provider, _path))
            await initial.ApplyBatchAsync(Batch(1, 64));

        string cursor;
        await using (var small = await OpenProvider(provider, _path, largeKeyBudget))
        {
            Assert.AreEqual(ChangeJournalReason.Capacity, Decision(small).Reason);
            Assert.IsTrue(Decision(small).RecordedOnOpen);
            await small.PutAsync("k-65", [65]);
            cursor = Encoding.UTF8.GetString((await Changes(small, null)).Payload!);
        }
        Assert.IsNull(await Raw(provider, _path, Base));
        await using (var normal = await OpenProvider(provider, _path))
        {
            Assert.AreEqual(ChangeJournalReason.Recorded, Decision(normal).Reason);
            await normal.PutAsync("k-66", [66]);
        }
        Assert.IsNotNull(await Raw(provider, _path, Base));
        await using var lowered = await OpenProvider(provider, _path, largeKeyBudget);
        Assert.AreEqual(ChangeJournalLayout.Preserve, Decision(lowered).Effective);
        await lowered.PutAsync("k-67", [67]);
        var delta = await Changes(lowered, cursor);
        CollectionAssert.AreEqual(new[] { "k-66", "k-67" }, delta.Records!.Select(x => x.Key).ToArray());
    }

    [TestMethod]
    public async Task LowerCapacityDefersNewSplitsWithoutLosingChoiceOrHistory()
    {
        await using (var store = await OpenProvider("Titan", _path)) await store.ApplyBatchAsync(Batch(1, 64));
        var factory = new BlockStoreFactory().Journal;
        await using (var small = await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(factory, _path,
            new BlockStoreOptions { MaximumRecords = 128 }))
        {
            Assert.AreEqual(ChangeJournalReason.Capacity, small.JournalSelection.Reason);
            Assert.IsTrue(small.JournalSelection.RecordedOnOpen);
            await small.PutAsync("k-65", [65]);
        }
        Assert.IsNull(await Raw("Titan", _path, Base));
        await using (var larger = await OpenProvider("Titan", _path))
        {
            Assert.AreEqual(ChangeJournalReason.Recorded, Decision(larger).Reason);
            await larger.PutAsync("k-66", [66]);
        }
        Assert.IsNotNull(await Raw("Titan", _path, Base));
        await using var lowered = await OpenProvider("Titan", _path, 400_000);
        Assert.AreEqual(ChangeJournalReason.Capacity, Decision(lowered).Reason);
        var prior = Encoding.UTF8.GetString((await Changes(lowered, null)).Payload!);
        await lowered.PutAsync("k-67", [67]);
        Assert.AreEqual("k-67", (await Changes(lowered, prior)).Records!.Single().Key);
    }

    [TestMethod]
    [DataRow("Titan")]
    [DataRow("Orion")]
    [DataRow("Atlas")]
    [DataRow("SegmentCoreWAL")]
    public async Task CompactionAndRestoredBackupKeepShortStoreDecision(string provider)
    {
        string path = Path.Combine(_path, "source"), backup = Path.Combine(_path, "backup"),
            restored = Path.Combine(_path, "restored");
        string cursor;
        await using (var writer = await OpenProvider(provider, path))
        {
            await writer.ApplyBatchAsync(Batch(1, 40));
            for (int i = 0; i < 4; i++) await writer.PutAsync("k-10", [(byte)i]);
            cursor = Encoding.UTF8.GetString((await Changes(writer, null)).Payload!);
            await writer.ExecuteAsync(new() { Command = EncodedStoreCommand.Checkpoint });
        }
        if (provider == "Atlas")
        {
            await using (var db = await AtlasCoreStore.OpenAsync(path))
            {
                await db.CompactAsync();
                await db.BackupAsync(backup);
            }
            await AtlasCoreStore.RestoreAsync(backup, restored);
        }
        else if (provider == "SegmentCoreWAL")
        {
            await using (var db = await SegmentCoreStore.OpenAsync(path, WalOptions))
            {
                await db.CompactAsync();
                await db.BackupAsync(backup);
            }
            await SegmentCoreStore.RestoreBackupAsync(backup, restored);
        }
        else
        {
            // Both single-file providers require a closed store for an offline copy.
            if (provider == "Titan") await new BlockStoreFactory().CompactAsync(path, new());
            else await new OrderedTreeStoreFactory().CompactAsync(path, new());
            Directory.CreateDirectory(backup);
            Directory.CreateDirectory(restored);
            foreach (var file in Directory.GetFiles(path, "records.*"))
            {
                var saved = Path.Combine(backup, Path.GetFileName(file));
                File.Copy(file, saved);
                File.Copy(saved, Path.Combine(restored, Path.GetFileName(file)));
            }
        }
        await using (var writer = await OpenProvider(provider, restored))
        {
            Assert.AreEqual(ChangeJournalReason.Recorded, Decision(writer).Reason);
            await writer.ApplyBatchAsync(Batch(41, 20));
            await writer.PutAsync("last", [1]);
            var changes = await Changes(writer, cursor);
            Assert.AreEqual("k-41", changes.Records!.First().Key);
        }
        Assert.IsNotNull(await Raw(provider, restored, Base));
    }

    [TestMethod]
    public async Task InvalidLayoutVersionRefusesOpenAndReleasesLease()
    {
        var factory = new BlockStoreFactory();
        await using (var raw = await factory.OpenAsync(_path, new())) await raw.SaveOwnedAsync(Layout, [0]);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await OpenProvider("Titan", _path));
        await using var reopened = await factory.OpenAsync(_path, new());
        CollectionAssert.AreEqual(new byte[] { 0 }, await reopened.GetAsync(Layout));
    }
}
