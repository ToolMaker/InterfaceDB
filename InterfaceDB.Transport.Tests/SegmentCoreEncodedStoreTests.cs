// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.Transactions;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

[TestClass]
public sealed class SegmentCoreEncodedStoreTests
{
    private string _path = null!;

    [TestInitialize]
    public void Initialize() => _path = Path.Combine(Path.GetTempPath(), "InterfaceDB.Transport.Tests", Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_path)) Directory.Delete(_path, recursive: true);
    }

    [TestMethod]
    [DataRow("", true)]
    [DataRow("  ", true)]
    [DataRow(" \t\r\n", true)]
    [DataRow("extra", false)]
    [DataRow("{}", false)]
    [DataRow(null, false)]
    public async Task ChangeJournalRequiresOneCompleteDocumentBeforeReadingOrCommitting(string? suffix, bool valid)
    {
        foreach (var scope in new[] { DataAccessScope.Unrestricted, DataAccessScope.Partitioned("authority", "alice") })
        {
            var path = Path.Combine(_path, scope.Partition.Length == 0 ? "shared" : "scoped");
            var journalKey = ScopedEncodedStore.ChangeJournalPrefix + scope.Partition;
            var recordKey = scope.Partition + "k-0001";
            var epoch = Guid.Parse("11111111-1111-1111-1111-111111111111");
            var json = JsonSerializer.Serialize(new { Epoch = epoch, Sequence = 1, Entries = new[] { new { Sequence = 1, Key = recordKey } } });
            var bytes = Encoding.UTF8.GetBytes(suffix is null ? json[..^1] : json + suffix);
            await using (var raw = await SegmentCoreStore.OpenAsync(path))
            {
                await raw.SaveAsync(recordKey, new byte[] { 1 });
                await raw.SaveAsync(journalKey, bytes);
            }

            await using (var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(path))
            {
                IEncodedEnvelopeStore view = new ScopedEncodedStore(store, scope);
                var changes = new EncodedStoreRequest { Command = EncodedStoreCommand.Changes, PageSize = 2, AfterKey = $"{epoch:N}:0" };
                if (valid)
                {
                    var before = await view.ExecuteAsync(changes);
                    Assert.AreEqual("k-0001", before.Records!.Single().Key);
                    await view.PutAsync("k-0002", [2]);
                }
                else
                {
                    await Assert.ThrowsAsync<JsonException>(async () => await view.ExecuteAsync(changes));
                    // A rejected read must never seed the cache or allow a later commit to overwrite the journal.
                    await Assert.ThrowsAsync<JsonException>(async () => await view.PutAsync("k-0002", [2]));
                }
            }

            await using var check = await SegmentCoreStore.OpenAsync(path);
            CollectionAssert.AreEqual(new byte[] { 1 }, await check.GetAsync(recordKey));
            var added = await check.GetAsync(scope.Partition + "k-0002");
            var persisted = await check.GetAsync(journalKey);
            if (valid)
            {
                CollectionAssert.AreEqual(new byte[] { 2 }, added);
                using var updated = JsonDocument.Parse(persisted!);
                Assert.AreEqual(2, updated.RootElement.GetProperty("Sequence").GetInt32());
                Assert.AreEqual(scope.Partition + "k-0002", updated.RootElement.GetProperty("Entries")[1].GetProperty("Key").GetString());
            }
            else
            {
                Assert.IsNull(added);
                CollectionAssert.AreEqual(bytes, persisted);
            }
        }
    }

    [TestMethod]
    public async Task JournalFallbackUsesCopyingContractsAndReadsCurrentBytes()
    {
        await using var provider = new CopyingJournalProvider();
        byte[] cached = [1, 2, 3], replacement = [1, 2, 4];
        const string key = "history";
        Assert.IsNull(await SegmentCoreEncodedEnvelopeStore.ReadJournalBytesAsync(provider, key, cached, default));
        await SegmentCoreEncodedEnvelopeStore.StageJournalAsync(provider, key, replacement, default);
        Array.Clear(replacement);
        var result = await SegmentCoreEncodedEnvelopeStore.ReadJournalBytesAsync(provider, key, cached, default);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 4 }, result);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, cached);
        Assert.AreEqual(2, provider.Reads);
        Assert.AreEqual(1, provider.Saves);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            SegmentCoreEncodedEnvelopeStore.StageJournalAsync(provider, key, cached, stop.Token).AsTask());
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            SegmentCoreEncodedEnvelopeStore.ReadJournalBytesAsync(provider, key, cached, stop.Token).AsTask());
    }

    [TestMethod]
    public async Task MutationWal_RejectsInvalidSelectionAndCannotChangeAnExistingProtocol()
    {
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () =>
        {
            await using var invalid = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path,
                transactionProtocol: (SegmentCoreTransactionProtocol)int.MaxValue);
        });
        Assert.IsFalse(Directory.Exists(_path));
        await using (var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path))
            await store.PutAsync("original", [1]);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
        {
            await using var wrong = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path,
                transactionProtocol: SegmentCoreTransactionProtocol.MutationWriteAheadLog);
        });
        await using var reopened = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path);
        CollectionAssert.AreEqual(new byte[] { 1 }, await reopened.GetAsync("original"));
    }

    [TestMethod]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog, false)]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog, true)]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit, false)]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit, true)]
    public async Task CheckpointAfterReopen_PreservesRecordsAndChangesSinceCursor(
        SegmentCoreTransactionProtocol protocol, bool laterWrite)
    {
        var checkpoint = new EncodedStoreRequest { Command = EncodedStoreCommand.Checkpoint };
        var changes = new EncodedStoreRequest { Command = EncodedStoreCommand.Changes, PageSize = 10 };
        await using (var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path, transactionProtocol: protocol))
        {
            await store.ApplyBatchAsync([new("edited", [1]), new("deleted", [2])]);
            await store.ExecuteAsync(checkpoint);
            await store.PutAsync("stable", [3]);
            await store.ExecuteAsync(checkpoint);
            var high = (await store.ExecuteAsync(changes)).Payload!;
            changes = changes with { AfterKey = Encoding.UTF8.GetString(high) };
            await store.ApplyBatchAsync([new("edited", [4]), new("deleted", null), new("added", [5])]);
        }

        byte[] expectedCursor;
        await using (var first = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path, transactionProtocol: protocol))
        {
            // A later write replaces the journal snapshot. Without it, the journal
            // itself must survive solely through the replayed checkpoint changes.
            if (laterWrite) await first.PutAsync("later", [6]);
            expectedCursor = (await first.ExecuteAsync(changes)).Payload!;
            await first.ExecuteAsync(checkpoint);
        }

        await using var second = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path, transactionProtocol: protocol);
        var feed = await second.ExecuteAsync(changes);
        Assert.IsFalse(feed.Found, "The original change cursor should remain valid.");
        string[] expected = laterWrite ? ["edited", "deleted", "added", "later"] : ["edited", "deleted", "added"];
        CollectionAssert.AreEqual(expected, feed.Records!.Select(row => row.Key).ToArray());
        CollectionAssert.AreEqual(expectedCursor, feed.Payload);
        CollectionAssert.AreEqual(new byte[] { 4 }, await second.GetAsync("edited"));
        Assert.IsNull(await second.GetAsync("deleted"));
        CollectionAssert.AreEqual(new byte[] { 3 }, await second.GetAsync("stable"));
        CollectionAssert.AreEqual(new byte[] { 5 }, await second.GetAsync("added"));
        if (laterWrite) CollectionAssert.AreEqual(new byte[] { 6 }, await second.GetAsync("later"));
    }

    [TestMethod]
    public async Task JournalReopenAndEvictionPreserveScopedHistoryBytesAndCursorExpiry()
    {
        var scopes = Enumerable.Range(0, 10).Select(i => DataAccessScope.Partitioned("issuer", $"user-{i}")).ToArray();
        var epochs = new Guid[scopes.Length];
        string[] keys = ["initial", "A\"B\\C", "München", "東京", "🎵", "line\nbreak", "last"];
        await using (var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path, retainedChangeCount: 4))
        {
            IEncodedEnvelopeStore[] views = scopes.Select(s => new ScopedEncodedStore(store, s)).ToArray();
            for (int i = 0; i < views.Length; i++)
            {
                await views[i].PutAsync(keys[0], [(byte)i]);
                var first = await views[i].ExecuteAsync(new() { Command = EncodedStoreCommand.Changes, PageSize = 2 });
                var high = Encoding.UTF8.GetString(first.Payload!);
                epochs[i] = Guid.ParseExact(high.Split(':')[0], "N");
            }

            // Cycle more scopes than the cache holds, then alternate two hot scopes.
            foreach (var i in Enumerable.Range(0, views.Length))
                await views[i].ApplyBatchAsync([new(keys[1], [(byte)i]), new(keys[2], [(byte)i])]);
            for (int k = 3; k < keys.Length; k++)
                for (int i = 0; i < 2; i++) await views[i].PutAsync(keys[k], [(byte)i, (byte)k]);
            for (int i = 2; i < views.Length; i++)
                await views[i].ApplyBatchAsync(keys[3..].Select(k => new EncodedMutation(k, [(byte)i])).ToArray());
        }

        await using (var raw = await SegmentCoreStore.OpenAsync(_path))
        {
            for (var i = 0; i < scopes.Length; i++)
            {
                var prefix = scopes[i].Partition;
                var expected = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    Epoch = epochs[i], Sequence = 7,
                    Entries = keys[3..].Select((key, j) => new { Sequence = j + 4, Key = prefix + key })
                });
                CollectionAssert.AreEqual(expected, await raw.GetAsync(ScopedEncodedStore.ChangeJournalPrefix + prefix));
            }
        }

        await using var reopened = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path, retainedChangeCount: 4);
        for (int i = 0; i < scopes.Length; i++)
        {
            IEncodedEnvelopeStore view = new ScopedEncodedStore(reopened, scopes[i]);
            var request = new EncodedStoreRequest { Command = EncodedStoreCommand.Changes, PageSize = 2,
                AfterKey = $"{epochs[i]:N}:2" };
            Assert.IsTrue((await view.ExecuteAsync(request)).Found);
            var page = await view.ExecuteAsync(request with { AfterKey = $"{epochs[i]:N}:3" });
            Assert.IsFalse(page.Found);
            CollectionAssert.AreEqual(keys[3..5], page.Records!.Select(r => r.Key).ToArray());
            Assert.AreEqual($"{epochs[i]:N}:5", page.NextAfterKey);
            var last = await view.ExecuteAsync(request with { AfterKey = page.NextAfterKey });
            CollectionAssert.AreEqual(keys[5..], last.Records!.Select(r => r.Key).ToArray());
            Assert.IsNull(last.NextAfterKey);
            Assert.AreEqual($"{epochs[i]:N}:7", Encoding.UTF8.GetString(last.Payload!));
            Assert.AreEqual((byte)i, (await view.GetAsync("last"))![0]);
        }
    }

    [TestMethod]
    public async Task JournalSurvivesCallerEditsAndInjectedIndexFailureAfterCommit()
    {
        var index = new MutatingIndex();
        await using (var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path, keyIndexFactory: index))
        {
            await store.PutAsync("seed", [0]);
            var start = await store.ExecuteAsync(new() { Command = EncodedStoreCommand.Changes, PageSize = 4 });
            index.Fail = true;
            byte[] caller = [1, 2, 3];
            EncodedMutation[] batch = [new("first", caller), new("second", [4])];
            var pending = store.ApplyBatchAsync(batch).AsTask();
            Array.Clear(caller);
            batch[0] = new("replaced", [8]);
            await Assert.ThrowsExactlyAsync<IOException>(() => pending);
            Assert.AreEqual(1, index.Invalidations);
            Assert.AreEqual(2, index.Calls);
            await store.PutAsync("after", [5]);
            var changes = await store.ExecuteAsync(new()
            {
                Command = EncodedStoreCommand.Changes, PageSize = 4, AfterKey = Encoding.UTF8.GetString(start.Payload!)
            });
            CollectionAssert.AreEqual(new[] { "first", "second", "after" }, changes.Records!.Select(x => x.Key).ToArray());
        }
        await using var reopened = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await reopened.GetAsync("first"));
        CollectionAssert.AreEqual(new byte[] { 4 }, await reopened.GetAsync("second"));
        CollectionAssert.AreEqual(new byte[] { 5 }, await reopened.GetAsync("after"));
        Assert.IsNull(await reopened.GetAsync("replaced"));
    }

    private sealed class CopyingJournalProvider : IAtomicRecordBatch, IRecordReader
    {
        private byte[]? _payload;
        public int Reads, Saves;
        public ValueTask SaveAsync(string key, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.AreEqual("history", key);
            _payload = payload.ToArray();
            Saves++;
            return ValueTask.CompletedTask;
        }

        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.AreEqual("history", key);
            Reads++;
            return ValueTask.FromResult(_payload?.ToArray());
        }

        public ValueTask<bool> ContainsKeyAsync(string key, CancellationToken token) => throw new NotSupportedException();
        public ValueTask<bool> DeleteAsync(string key, CancellationToken token) => throw new NotSupportedException();
        public ValueTask CommitAsync(CancellationToken token) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MutatingIndex : IPartitionKeyIndexFactory, IPartitionKeyIndex
    {
        public int Invalidations, Calls;
        public bool Fail;
        public IPartitionKeyIndex Create() => this;
        public PartitionIndexStatistics Statistics => new(0, 0, 0, 0, 0, 0, 0);
        public void Initialize(Func<IReadOnlyList<string>> keys, CancellationToken token) { }
        public PartitionKeyPage? Select(string partition, string? after, int take,
            Func<IReadOnlyList<string>> keys, CancellationToken token) => null;
        public void Invalidate() => Invalidations++;
        public void ApplyCommitted(IReadOnlyList<EncodedMutation> changes)
        {
            Calls++;
            foreach (var change in changes)
            {
                Assert.IsFalse(change.Key.StartsWith(ScopedEncodedStore.ChangeJournalPrefix, StringComparison.Ordinal));
                if (change.Payload is { } payload) Array.Clear(payload);
            }
            if (!Fail) return;
            Fail = false;
            throw new IOException("Injected index failure after commit.");
        }
    }

    [TestMethod]
    public async Task OpaqueRoundtripDistinguishesEmptyMissingAndOwnsPayload()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path);
        byte[] source = [0xc1, 0xff, 0x00, 0x83]; // Deliberately not a valid domain envelope.
        await store.PutAsync("opaque", source);
        source[0] = 0;
        var first = await store.GetAsync("opaque");
        CollectionAssert.AreEqual(new byte[] { 0xc1, 0xff, 0x00, 0x83 }, first);
        first![0] = 0;
        CollectionAssert.AreEqual(new byte[] { 0xc1, 0xff, 0x00, 0x83 }, await store.GetAsync("opaque"));
        await store.PutAsync("empty", []);
        var empty = await store.ExecuteAsync(new() { Command = EncodedStoreCommand.Get, Key = "empty" });
        Assert.IsTrue(empty.Found);
        Assert.HasCount(0, empty.Payload!);
        var missing = await store.ExecuteAsync(new() { Command = EncodedStoreCommand.Get, Key = "missing" });
        Assert.IsFalse(missing.Found);
        Assert.IsNull(missing.Payload);
    }

    [TestMethod]
    public async Task AcknowledgedPutDeleteAndAtomicBatchSurviveReopen()
    {
        await using (var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path))
        {
            await store.PutAsync("deleted", [1]);
            await store.PutAsync("survives", [2]);
            Assert.IsTrue(await store.DeleteAsync("deleted"));
            Assert.IsFalse(await store.DeleteAsync("missing"));
            var batch = await store.ApplyBatchAsync([new("survives", [3]), new("new", [4]), new("absent", null)]);
            Assert.AreEqual(2, batch.AffectedCount);
        }
        await using (var reopened = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path))
        {
            Assert.IsNull(await reopened.GetAsync("deleted"));
            Assert.IsNull(await reopened.GetAsync("absent"));
            CollectionAssert.AreEqual(new byte[] { 3 }, await reopened.GetAsync("survives"));
            CollectionAssert.AreEqual(new byte[] { 4 }, await reopened.GetAsync("new"));
            await reopened.ApplyBatchAsync([new("new", null), new("final", [5])]);
            await reopened.ExecuteAsync(new() { Command = EncodedStoreCommand.Checkpoint });
        }
        await using var final = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path);
        Assert.IsNull(await final.GetAsync("new"));
        CollectionAssert.AreEqual(new byte[] { 5 }, await final.GetAsync("final"));
    }

    [TestMethod]
    public async Task InvalidBatchHasNoPartialMutation()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path);
        await store.PutAsync("existing", [7]);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await store.ApplyBatchAsync([new("existing", [8]), new(" ", [9])]));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await store.ApplyBatchAsync([new("existing", [8]), new("existing", null)]));
        CollectionAssert.AreEqual(new byte[] { 7 }, await store.GetAsync("existing"));
        Assert.HasCount(1, (await store.EnumerateAsync(10)).Records!);
    }

    [TestMethod]
    public async Task EnumerationUsesOrdinalKeysAndContinuationWithoutSkipping()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path);
        foreach (var key in new[] { "z", "B", "b", "a", "A" }) await store.PutAsync(key, [1]);
        var page1 = await store.EnumerateAsync(2);
        CollectionAssert.AreEqual(new[] { "A", "B" }, page1.Records!.Select(r => r.Key).ToArray());
        Assert.AreEqual("B", page1.NextAfterKey);
        var page2 = await store.EnumerateAsync(2, page1.NextAfterKey);
        CollectionAssert.AreEqual(new[] { "a", "b" }, page2.Records!.Select(r => r.Key).ToArray());
        var page3 = await store.EnumerateAsync(2, page2.NextAfterKey);
        CollectionAssert.AreEqual(new[] { "z" }, page3.Records!.Select(r => r.Key).ToArray());
        Assert.IsNull(page3.NextAfterKey);
        Assert.HasCount(0, (await store.EnumerateAsync(2, "zz")).Records!);
        CollectionAssert.AreEqual(new[] { "b", "z" }, (await store.EnumerateAsync(2, "az")).Records!.Select(r => r.Key).ToArray());
        var many = await store.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany, Keys = ["z", "missing", "A", "z"] });
        CollectionAssert.AreEqual(new[] { "z", "A", "z" }, many.Records!.Select(r => r.Key).ToArray());
    }

    [TestMethod]
    public async Task BulkWindows_PreserveWireOrderMissesAndRepeatedKeyOwnership()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path);
        var keys = Enumerable.Range(0, 51).Select(i => $"row-{i:D3}").ToArray();
        await store.ApplyBatchAsync(keys.Reverse().Select(key => new EncodedMutation(key,
            System.Text.Encoding.UTF8.GetBytes(key))).ToArray());
        var first = await store.EnumerateAsync(32);
        var second = await store.EnumerateAsync(32, first.NextAfterKey);
        Assert.AreEqual(keys[31], first.NextAfterKey);
        Assert.IsNull(second.NextAfterKey);
        CollectionAssert.AreEqual(keys, first.Records!.Concat(second.Records!).Select(r => r.Key).ToArray());

        var request = keys.OrderBy(k => k[6]).ToArray();
        var page = await store.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany,
            Keys = ["missing", .. request, "also-missing"] });
        CollectionAssert.AreEqual(request, page.Records!.Select(r => r.Key).ToArray());
        foreach (var record in page.Records!)
            Assert.AreEqual(record.Key, System.Text.Encoding.UTF8.GetString(record.Payload));
        var repeated = await store.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany,
            Keys = [keys[0], .. keys] });
        Assert.HasCount(52, repeated.Records!);
        Assert.AreNotSame(repeated.Records![0].Payload, repeated.Records[1].Payload);
        repeated.Records[0].Payload[0] ^= 1;
        Assert.AreEqual(keys[0], System.Text.Encoding.UTF8.GetString(repeated.Records[1].Payload));
        var missing = await store.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany,
            Keys = keys.Select(key => "absent-" + key).ToArray() });
        Assert.HasCount(0, missing.Records!);
        await store.DeleteAsync(keys[10]);
        var mixed = await store.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany, Keys = keys });
        CollectionAssert.AreEqual(keys.Where(k => k != keys[10]).ToArray(), mixed.Records!.Select(r => r.Key).ToArray());
        Assert.AreEqual(keys[0], System.Text.Encoding.UTF8.GetString(mixed.Records![0].Payload));
    }

    [TestMethod]
    public async Task BulkWindows_FrameBudgetStillPaginatesAndRejectsOversizedBatches()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path, SmallLimits());
        var keys = Enumerable.Range(0, 32).Select(i => $"row-{i:D3}").ToArray();
        foreach (var key in keys) await store.PutAsync(key, new byte[1024]);
        var actual = new List<string>();
        string? cursor = null;
        do
        {
            var page = await store.EnumerateAsync(32, cursor);
            Assert.IsTrue(page.Records!.Length is > 0 and < 16);
            actual.AddRange(page.Records.Select(r => r.Key));
            cursor = page.NextAfterKey;
        } while (cursor is not null);
        CollectionAssert.AreEqual(keys, actual);
        var error = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () =>
            await store.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany, Keys = keys }));
        Assert.AreEqual(RemoteErrorCode.LimitExceeded, error.Code);
    }

    [TestMethod]
    public async Task FrameBudgetShortensPagesAndRejectsOversizedReadAndWriteBatches()
    {
        var limits = SmallLimits();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path, limits);
        foreach (var key in new[] { "a", "b", "c" }) await store.PutAsync(key, new byte[6500]);
        var first = await store.EnumerateAsync(10);
        CollectionAssert.AreEqual(new[] { "a", "b" }, first.Records!.Select(r => r.Key).ToArray());
        Assert.AreEqual("b", first.NextAfterKey);
        Assert.HasCount(1, (await store.EnumerateAsync(10, first.NextAfterKey)).Records!);
        var readError = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () =>
            await store.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany, Keys = ["a", "b", "c"] }));
        Assert.AreEqual(RemoteErrorCode.LimitExceeded, readError.Code);
        var writeError = await Assert.ThrowsExactlyAsync<EncodedStoreRequestRejectedException>(async () =>
            await store.ApplyBatchAsync([new("a", new byte[6500]), new("b", new byte[6500]), new("new", new byte[6500])]));
        Assert.AreEqual(RemoteErrorCode.LimitExceeded, writeError.Code);
        Assert.IsNull(await store.GetAsync("new"));
    }

    [TestMethod]
    public async Task KeyCapacityRejectsGrowthBeforeStateBecomesUnenumerable()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path, maximumEnumerationKeys: 2);
        await store.PutAsync("a", [1]);
        await store.PutAsync("b", [2]);
        Assert.HasCount(2, (await store.EnumerateAsync(10)).Records!);
        var error = await Assert.ThrowsExactlyAsync<EncodedStoreRequestRejectedException>(async () => await store.PutAsync("c", [3]));
        Assert.AreEqual(RemoteErrorCode.LimitExceeded, error.Code);
        Assert.IsNull(await store.GetAsync("c"));
        await store.PutAsync("a", [4]);
        Assert.IsTrue(await store.DeleteAsync("b"));
        await store.PutAsync("c", [3]);
        CollectionAssert.AreEqual(new[] { "a", "c" },
            (await store.EnumerateAsync(10)).Records!.Select(record => record.Key).ToArray());
    }

    [TestMethod]
    public async Task NetNeutralBatchesKeepTenantAndPhysicalCapacityAfterReopenAndRejection()
    {
        var first = DataAccessScope.Partitioned("test", "one");
        var second = DataAccessScope.Partitioned("test", "two");
        await using (var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path, maximumEnumerationKeys: 3, maximumPartitionKeys: 2))
        {
            IEncodedEnvelopeStore a = new ScopedEncodedStore(store, first);
            IEncodedEnvelopeStore b = new ScopedEncodedStore(store, second);
            await a.ApplyBatchAsync([new("one", [1]), new("two", [2])]);
            await b.PutAsync("other", [3]);
            await a.ApplyBatchAsync([new("three", [3]), new("one", null), new("two", [4])]);
            var error = await Assert.ThrowsExactlyAsync<EncodedStoreRequestRejectedException>(async () =>
                await a.ApplyBatchAsync([new("missing", null), new("four", [4]), new("two", [5])]));
            Assert.AreEqual(RemoteErrorCode.LimitExceeded, error.Code);
            CollectionAssert.AreEqual(new byte[] { 4 }, await a.GetAsync("two"));
            Assert.IsNull(await a.GetAsync("four"));
        }
        // Lower the limits below the previous population. Updates and replacements
        // can still proceed. Growth remains denied, even with a nonexistent delete.
        await using var reopened = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path, maximumEnumerationKeys: 2, maximumPartitionKeys: 1);
        IEncodedEnvelopeStore owner = new ScopedEncodedStore(reopened, first);
        await owner.PutAsync("two", [8]);
        await owner.ApplyBatchAsync([new("three", null), new("five", [5])]);
        await Assert.ThrowsExactlyAsync<EncodedStoreRequestRejectedException>(async () => await owner.PutAsync("six", [6]));
        Assert.IsTrue(await owner.DeleteAsync("two"));
        CollectionAssert.AreEqual(new byte[] { 5 }, await owner.GetAsync("five"));
        Assert.IsNull(await owner.GetAsync("three"));
        Assert.IsNull(await owner.GetAsync("six"));
    }

    [TestMethod]
    [DataRow(PartitionIndexMode.Lazy)]
    [DataRow(PartitionIndexMode.Eager)]
    [DataRow(PartitionIndexMode.Disabled)]
    public async Task SharedPageIndexTracksCommittedMutationsAndSeparatesPhysicalEnumeration(PartitionIndexMode mode)
    {
        var scope = DataAccessScope.Partitioned("testing", "one");
        var factory = new BoundedPartitionKeyIndexFactory(new() { Mode = mode, MaximumKeys = 3, MaximumPartitions = 1 });
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path,
            maximumEnumerationKeys: 4, keyIndexFactory: factory);
        IEncodedEnvelopeStore shared = new ScopedEncodedStore(store, DataAccessScope.Unrestricted);
        IEncodedEnvelopeStore tenant = new ScopedEncodedStore(store, scope);
        await tenant.PutAsync("one", [8]);
        await shared.ApplyBatchAsync([new("a", [1]), new("c", [3])]);
        var first = await shared.EnumerateAsync(1);
        Assert.AreEqual("a", first.NextAfterKey);
        var stats = store.PartitionIndexStatistics;
        await shared.ApplyBatchAsync([new("c", null), new("b", [2]), new("d", [4])]);
        await Assert.ThrowsExactlyAsync<EncodedStoreRequestRejectedException>(async () => await shared.PutAsync("e", [5]));
        var second = await shared.EnumerateAsync(4, first.NextAfterKey);
        CollectionAssert.AreEqual(new[] { "b", "d" }, second.Records!.Select(r => r.Key).ToArray());
        Assert.IsNull(second.NextAfterKey);
        if (mode == PartitionIndexMode.Disabled)
            Assert.AreEqual(0L, store.PartitionIndexStatistics.Hits);
        else
            Assert.AreEqual(stats.Hits + 1, store.PartitionIndexStatistics.Hits);
        Assert.HasCount(4, (await store.EnumerateAsync(10)).Records!);
        CollectionAssert.AreEqual(new[] { "one" }, (await tenant.EnumerateAsync(10)).Records!.Select(r => r.Key).ToArray());
        CollectionAssert.AreEqual(new[] { "a", "b", "d" }, (await shared.EnumerateAsync(10)).Records!.Select(r => r.Key).ToArray());
        Assert.IsTrue(store.PartitionIndexStatistics.CachedKeys <= 3);
        Assert.IsTrue(store.PartitionIndexStatistics.CachedPartitions <= 1);
    }

    [TestMethod]
    public async Task PartitionCapacityCannotConsumeAnotherPartitionsBudget()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path,
            maximumEnumerationKeys: 4, maximumPartitionKeys: 2);
        static EncodedStoreRequest Put(string partition, string key, byte value) => new()
            { Command = EncodedStoreCommand.Put, Partition = partition, Key = partition + key, Payload = [value] };
        await store.ExecuteAsync(Put("a.", "one", 1));
        await store.ExecuteAsync(Put("a.", "two", 2));

        var rejected = await Assert.ThrowsExactlyAsync<EncodedStoreRequestRejectedException>(async () =>
            await store.ExecuteAsync(Put("a.", "three", 3)));

        Assert.AreEqual(RemoteErrorCode.LimitExceeded, rejected.Code);
        await store.ExecuteAsync(Put("b.", "one", 4));
        await store.ExecuteAsync(Put("b.", "two", 5));
        var a = await store.ExecuteAsync(new()
            { Command = EncodedStoreCommand.Enumerate, Partition = "a.", AfterKey = "a.", PageSize = 10 });
        var b = await store.ExecuteAsync(new()
            { Command = EncodedStoreCommand.Enumerate, Partition = "b.", AfterKey = "b.", PageSize = 10 });
        CollectionAssert.AreEqual(new[] { "a.one", "a.two" }, a.Records!.Select(record => record.Key).ToArray());
        CollectionAssert.AreEqual(new[] { "b.one", "b.two" }, b.Records!.Select(record => record.Key).ToArray());
        Assert.HasCount(4, (await store.EnumerateAsync(10)).Records!);
    }

    [TestMethod]
    public async Task EmptyDeletesCannotCreateUnboundedChangePartitions()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path, maximumEnumerationKeys: 2);
        static EncodedStoreRequest Delete(string partition) => new()
            { Command = EncodedStoreCommand.Delete, Partition = partition, Key = partition + "missing" };
        await store.ExecuteAsync(Delete("a."));
        await store.ExecuteAsync(Delete("b."));

        var rejected = await Assert.ThrowsExactlyAsync<EncodedStoreRequestRejectedException>(async () =>
            await store.ExecuteAsync(Delete("c.")));

        Assert.AreEqual(RemoteErrorCode.LimitExceeded, rejected.Code);
    }

    [TestMethod]
    public async Task ReopenedStoreRejectsValuesAboveNewResponseLimits()
    {
        await using (var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path))
            await store.PutAsync("large", new byte[9000]);
        await using var restricted = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path, SmallLimits());
        var error = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await restricted.GetAsync("large"));
        Assert.AreEqual(RemoteErrorCode.LimitExceeded, error.Code);
        await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await restricted.EnumerateAsync(1));
    }

    [TestMethod]
    public async Task CancellationBeforeMutationPreservesExistingState()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path);
        await store.PutAsync("a", [1]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await store.PutAsync("a", [2], cancellation.Token));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await store.ApplyBatchAsync([new("a", null)], cancellation.Token));
        CollectionAssert.AreEqual(new byte[] { 1 }, await store.GetAsync("a"));
    }

    [TestMethod]
    public async Task ExclusiveOwnershipAndIdempotentDisposalReleaseTheStore()
    {
        var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path);
        try
        {
            await Assert.ThrowsAsync<IOException>(async () => await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path));
            await store.ExecuteAsync(new() { Command = EncodedStoreCommand.Ping });
            await Task.WhenAll(store.DisposeAsync().AsTask(), store.DisposeAsync().AsTask());
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await store.PutAsync("a", [1]));
        }
        finally { await store.DisposeAsync(); }
        await using var reopened = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path);
        await reopened.PutAsync("a", [2]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CanonicalSerializerPreservesEnvelopeBytesRevisionAndExplicitEncryptionContext(bool encrypted)
    {
        var binary = new BinaryObjectSerializer<SampleRecord>();
        IObjectSerializer<SampleRecord> serializer = encrypted
            ? new EncryptingObjectSerializer<SampleRecord>(binary, new AesGcmEncryptor(new SampleKeyProvider()))
            : binary;
        var bridge = new EncodedEnvelopeSerializer<SampleRecord>(serializer);
        byte[] context = "caller-selected-stable-storage-context"u8.ToArray();
        var envelope = new FileObjectEnvelope<SampleRecord>
        {
            EnvelopeCacheKey = "record", VersionTag = "1.0", RevisionTimestampUtcMicroseconds = 12345,
            ObjectInstance = new() { Name = "sample", Number = 42 }, ExtensionMetadata = [9, 8]
        };
        var payload = bridge.Serialize("record", envelope, context);
        Assert.IsTrue(payload.AsSpan(0, 4).SequenceEqual(encrypted ? "IDBE"u8 : "IDB6"u8));
        if (encrypted) Assert.AreEqual(3, payload[4]);
        await using (var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path)) await store.PutAsync("record", payload);
        await using var reopened = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_path);
        var stored = await reopened.GetAsync("record");
        CollectionAssert.AreEqual(payload, stored);
        var expectedKey = new string("record".ToCharArray());
        var restored = bridge.Deserialize(expectedKey, stored!, context);
        if (!encrypted) Assert.AreSame(expectedKey, restored.EnvelopeCacheKey);
        Assert.AreEqual(12345, restored.RevisionTimestampUtcMicroseconds);
        Assert.AreEqual("sample", restored.ObjectInstance!.Name);
        Assert.AreEqual(42, restored.ObjectInstance.Number);
        CollectionAssert.AreEqual(new byte[] { 9, 8 }, restored.ExtensionMetadata);
        Assert.ThrowsExactly<ArgumentException>(() => bridge.Serialize("other", envelope, context));
        Assert.ThrowsExactly<InvalidDataException>(() => bridge.Deserialize("other", stored!, context));
        if (encrypted) Assert.ThrowsExactly<CryptographicException>(() => bridge.Deserialize("record", stored!, "wrong"u8));
    }

    private static TransportLimits SmallLimits() => new()
    {
        MaximumFrameBytes = 16 * 1024, MaximumPayloadBytes = 8 * 1024, MaximumKeyBytes = 32
    };

    public sealed class SampleRecord : IStoredContract<SampleRecord>
    {
        public string Name { get; set; } = "";
        public int Number { get; set; }
        [IgnoreDataMember] public IObjectEnvelope<SampleRecord>? Envelope { get; set; }
    }

    private sealed class SampleKeyProvider : IKeyProvider
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        public ReadOnlyMemory<byte> GetCurrentKey() => _key;
    }
}
