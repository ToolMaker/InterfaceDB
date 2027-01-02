// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics.Tracing;
using System.Text;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using InterfaceDB.Serialization.Protobuf;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    [TestMethod]
    [DataRow(AtlasCoreTransactionProtocol.ParticipantCommitJournal)]
    [DataRow(AtlasCoreTransactionProtocol.MutationWriteAheadLog)]
    public async Task DurableJournal_Atlas(AtlasCoreTransactionProtocol protocol)
    {
        var factory = new AtlasCoreJournalFactory();
        var options = new AtlasCoreOptions { TransactionProtocol = protocol };
        await VerifyWindowAsync(() => factory.OpenAsync(Path.Combine(_root, "inventory"), options));
        await VerifyRefusalAsync(async () =>
            await JournaledEncodedEnvelopeStore<AtlasCoreRecord, AtlasCoreCheckpointResult>.OpenAsync(
                factory, Path.Combine(_root, "limits"), options with { MaximumTransactionMutations = 2 }));
    }

    private static async Task VerifyWindowAsync<TRecord, TCheckpoint>(
        Func<ValueTask<IDurableWindowedJournal<TRecord, TCheckpoint>>> open, bool referenced = false)
    {
        const string key = "α-魚";
        const int length = 16_385;
        var charge = 8 + Encoding.UTF8.GetByteCount(key) + length;
        string[] keys = [key, "absent", key];
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await using (var journal = await open())
        {
            await using (var abandoned = await journal.BeginBatchAsync())
            {
                await abandoned.SaveAsync("abandoned", new byte[12]);
                await Assert.ThrowsAsync<OperationCanceledException>(async () => await abandoned.CommitAsync(cancelled.Token));
            }
            Assert.AreEqual(0, journal.Count);
            Assert.IsNull(await journal.GetAsync("abandoned"));
            var source = new byte[length];
            source[^1] = 67;
            await using (var batch = await journal.BeginBatchAsync())
            {
                await batch.SaveAsync(key, source);
                source[^1] = 68;
                Assert.AreEqual(0, journal.Count);
                await batch.CommitAsync();
            }
            Assert.AreEqual(1, journal.Count);
            Assert.AreEqual((byte)67, (await journal.GetAsync(key))![^1]);
            Assert.IsTrue(journal.FitsReadWindow(keys, charge * 2, default));
            Assert.IsFalse(journal.FitsReadWindow(keys, charge * 2 - 1, default));
            Assert.ThrowsExactly<OperationCanceledException>(() => journal.FitsReadWindow(keys, int.MaxValue, cancelled.Token));
            await using (var abandoned = await journal.BeginBatchAsync())
            {
                Assert.IsTrue(await abandoned.DeleteAsync(key));
            }
            Assert.IsTrue(await journal.ContainsKeyAsync(key));
            Assert.AreEqual(1, journal.Count);
            await journal.CheckpointAsync();
        }
        await using (var reopened = await open())
        {
            CollectionAssert.AreEqual(new[] { key }, reopened.GetKeysSnapshot().ToArray());
            Assert.IsFalse(reopened.FitsReadWindow(keys, charge * 2 - 1, default));
            Assert.IsTrue(reopened.FitsReadWindow(keys, charge * 2 + 128, default));
            var record = reopened.Unpack((await reopened.ReadManyAsync([key])).Single());
            Assert.AreEqual(length, record.Payload.Length);
            Assert.AreEqual((byte)67, record.Payload[^1]);
            using var frozen = ((IJournalSnapshotSource<TRecord>)reopened).OpenReadSnapshot();
            var ordered = (IOrderedJournalWindow<TRecord>)frozen;
            var repeated = new[] { key, key };
            Assert.IsNull(await ordered.TryReadCompleteWindowAsync(repeated, charge * 2 - 1, default));
            Assert.IsNull(await ordered.TryReadCompleteWindowAsync(keys, int.MaxValue, default));
            await using var batch = await reopened.BeginBatchAsync();
            Assert.IsTrue(await batch.DeleteAsync(key));
            await batch.SaveAsync("replacement", new byte[10]);
            await batch.SaveAsync("replacement", new byte[123]);
            await batch.CommitAsync();
            Assert.IsTrue(reopened.FitsReadWindow(keys, 0, default));
            Assert.IsFalse(reopened.FitsReadWindow(["replacement"], 122, default));
            var pair = await ordered.TryReadCompleteWindowAsync(repeated, charge * 2 + 128, default);
            if (referenced)
            {
                // Resident keeps a physical reference above the inline limit.
                // The complete-window fast path must defer to the pinned journal.
                Assert.IsNull(pair);
                var fallback = await frozen.ReadManyAsync([key], default);
                Assert.AreEqual((byte)67, reopened.Unpack(fallback.Single()).Payload[^1]);
            }
            else
            {
                Assert.IsNotNull(pair);
                Assert.HasCount(2, pair);
                reopened.Unpack(pair[0]).Payload[^1] = 0;
                Assert.AreEqual((byte)67, reopened.Unpack(pair[1]).Payload[^1]);
            }
            Assert.IsNull(await ordered.TryReadCompleteWindowAsync(new[] { "replacement" }, int.MaxValue, default));
            frozen.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(
                () => ordered.TryReadCompleteWindowAsync(repeated, int.MaxValue, default).AsTask());
        }
        await using (var last = await open())
        {
            CollectionAssert.AreEqual(new[] { "replacement" }, last.GetKeysSnapshot().ToArray());
            Assert.IsNull(await last.GetAsync(key));
            Assert.HasCount(123, (await last.GetAsync("replacement"))!);
        }
        await VerifyJournalBuffersAsync(open);
    }

    private static async Task VerifyJournalBuffersAsync<TRecord, TCheckpoint>(
        Func<ValueTask<IDurableWindowedJournal<TRecord, TCheckpoint>>> open)
    {
        const string key = "history";
        var rng = new Random(17849);
        byte[] prior = [];
        foreach (int length in new[] { 0, 17, 16_371, 16_385, 65_397, 65_569, 193_871, 1_048_581 })
        {
            byte[] bytes = new byte[length];
            rng.NextBytes(bytes);
            await using var journal = await open();
            var reader = (IVerifiedJournalReader)journal;
            Assert.IsNull(await reader.ReadVerifiedAsync("never-present", bytes, default));
            using var pinned = ((IJournalSnapshotSource<TRecord>)journal).OpenReadSnapshot();
            await using (var batch = await journal.BeginBatchAsync())
            {
                await ((IImmutableJournalBatch)batch).SaveJournalAsync(key, bytes, default);
                await batch.CommitAsync();
            }
            if (length != 0)
                Assert.AreSame(prior, await ((IVerifiedJournalReader)pinned).ReadVerifiedAsync(key, prior, default));

            var equal = (byte[])bytes.Clone();
            Assert.AreSame(equal, await reader.ReadVerifiedAsync(key, equal, default));
            var wrongLength = new byte[length + 1];
            CollectionAssert.AreEqual(bytes, await reader.ReadVerifiedAsync(key, wrongLength, default));
            foreach (var offset in new[] { 0, 4038, 4039, 4095, 16384, 65536, length - 1 }.Where(i => i >= 0 && i < length))
            {
                byte[] stale = (byte[])bytes.Clone();
                stale[offset] ^= 255;
                var result = await reader.ReadVerifiedAsync(key, stale, default);
                Assert.AreNotSame(stale, result);
                Assert.AreEqual((byte)(bytes[offset] ^ 255), stale[offset]);
                CollectionAssert.AreEqual(bytes, result);
            }
            if (length > 0)
            {
                var owned = await journal.GetAsync(key);
                Assert.AreNotSame(bytes, owned);
                owned![0] ^= 255;
                Assert.AreSame(equal, await reader.ReadVerifiedAsync(key, equal, default));
            }
            prior = bytes;
        }
        await using var reopened = await open();
        Assert.AreSame(prior, await ((IVerifiedJournalReader)reopened).ReadVerifiedAsync(key, prior, default));
    }

    private static async Task VerifyRefusalAsync(Func<ValueTask<IEncodedEnvelopeStore>> open)
    {
        var changes = new EncodedStoreRequest { Command = EncodedStoreCommand.Changes, PageSize = 8 };
        await using (var store = await open())
        {
            await store.PutAsync("prior", [1]);
            var initial = await store.ExecuteAsync(changes);
            changes = changes with { AfterKey = Encoding.UTF8.GetString(initial.Payload!) };
            // The data fits alone. The accompanying change record must fit in the same transaction.
            var refusal = await Assert.ThrowsExactlyAsync<EncodedStoreRequestRejectedException>(async () =>
                await store.ApplyBatchAsync([new("prior", null), new("unexpected", [2])]));
            Assert.AreEqual(RemoteErrorCode.LimitExceeded, refusal.Code);
            var unchanged = await store.ExecuteAsync(changes);
            Assert.IsEmpty(unchanged.Records!);
            CollectionAssert.AreEqual(initial.Payload, unchanged.Payload);
            await store.PutAsync("after", [3]);
        }
        await using var reopened = await open();
        CollectionAssert.AreEqual(new byte[] { 1 }, await reopened.GetAsync("prior"));
        Assert.IsNull(await reopened.GetAsync("unexpected"));
        CollectionAssert.AreEqual(new byte[] { 3 }, await reopened.GetAsync("after"));
        var feed = await reopened.ExecuteAsync(changes);
        Assert.IsFalse(feed.Found);
        Assert.AreEqual("after", feed.Records!.Single().Key);
    }

    [TestMethod, DoNotParallelize]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit, false)]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit, true)]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog, false)]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog, true)]
    public Task DurableBatch_SegmentCore(SegmentCoreTransactionProtocol protocol, bool protobuf)
        => VerifyDurableBatchAsync("SegmentCore", protobuf, async (root, limits, ct) =>
            await SegmentCoreEncodedEnvelopeStore.OpenAsync(root, limits,
                transactionProtocol: protocol, cancellationToken: ct));

    [TestMethod, DoNotParallelize]
    [DataRow(AtlasCoreTransactionProtocol.ParticipantCommitJournal, false)]
    [DataRow(AtlasCoreTransactionProtocol.ParticipantCommitJournal, true)]
    [DataRow(AtlasCoreTransactionProtocol.MutationWriteAheadLog, false)]
    [DataRow(AtlasCoreTransactionProtocol.MutationWriteAheadLog, true)]
    public Task DurableBatch_Atlas(AtlasCoreTransactionProtocol protocol, bool protobuf)
        => VerifyDurableBatchAsync("Atlas", protobuf, async (root, limits, ct) =>
            await JournaledEncodedEnvelopeStore<AtlasCoreRecord, AtlasCoreCheckpointResult>.OpenAsync(
                new AtlasCoreJournalFactory(), root, new AtlasCoreOptions { TransactionProtocol = protocol },
                limits, cancellationToken: ct));

    private static IRevisionObjectSerializer<IRemotePerson> BatchSerializer(bool protobuf)
    {
        if (!protobuf)
            return new BinaryObjectSerializer<IRemotePerson>(runtimeTypeAllowlist: new(typeof(RemotePerson)));
        // This mapping has only deterministic, plain scalar getters. General Protobuf mappings stay opt-in.
        return new ProtobufSchema<IRemotePerson>()
            .Map<RemotePerson>("person-v1",
                (1, nameof(RemotePerson.Name)),
                (2, nameof(RemotePerson.Score)))
            .Build(supportsRetainedIndexValues: true);
    }

    private async Task VerifyDurableBatchAsync(string engine, bool protobuf,
        Func<string, TransportLimits, CancellationToken, ValueTask<IEncodedEnvelopeStore>> open)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = stop.Token;
        var limits = new TransportLimits { MaximumBatchItems = 1024, MaximumPageItems = 1024 };
        string root = Path.Combine(_root, "batch");
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var manifest = TcpRepositoryTests.Manifest() with
        {
            StorageEngine = engine,
            EnvelopeFormat = protobuf ? ProtobufObjectSerializer<IRemotePerson>.EnvelopeFormat
                : TcpRepositoryOptions<IRemotePerson>.EnvelopeFormat
        };
        TcpStoreHostOptions Serve(IEncodedEnvelopeStore store) => fixture.Host() with
        {
            AllowConnectionLogin = true, DefaultAccessPolicy = null, Limits = limits,
            Stores = [new TcpStoreRegistration("people", manifest, store) { MaximumConcurrentUpdates = 8 }
                .WithServerSearch(new TcpRepositoryTests.PersonConfig(), BatchSerializer(protobuf), new TcpSearchOptions())]
        };
        TcpRepository<IRemotePerson> Client(TcpStoreHost host, bool pipeline) => new(new()
        {
            Connection = fixture.Client(host, "admin") with
            {
                UseConnectionLogin = true, UseDiscoveryLogin = true, UseInlineReads = true, Manifest = manifest, Limits = limits
            },
            Contract = new TcpRepositoryTests.PersonConfig(), RuntimeTypes = new(typeof(RemotePerson)),
            Serializer = BatchSerializer(protobuf), SerializerEnvelopeFormat = manifest.EnvelopeFormat,
            UseBatchCommitCursors = true, BatchMutationReads = true, UseBatchWritePipeline = pipeline,
            UseConcurrentUpdates = true
        });

        const int count = 200;
        var expected = new Dictionary<string, (string Name, int Score, long Revision)>(StringComparer.Ordinal);
        var changes = new EncodedStoreRequest { Command = EncodedStoreCommand.Changes, PageSize = 32 };
        string[] changedKeys = [];
        byte[]? confirmedCursor = null;
        static bool Grouped(EventWrittenEventArgs e) => e.EventName == "FrameWrite" &&
            (long)e.Payload![0]! == (long)WireMessageKind.Request && (long)e.Payload[1]! == 3;
        using var trace = new PhaseListener();
        await using (var data = await open(root, limits, token))
        await using (var host = await TcpStoreHost.StartAsync(Serve(data)))
        {
            Assert.IsTrue(data is IExactBatchJournal { SupportsCommitCursors: true });
            foreach (bool enabled in new[] { false, true })
            {
                await using var db = Client(host, enabled);
                await db.InitializeAsync(token);
                var input = Enumerable.Range(enabled ? count : 0, count)
                    .Select(i => new RemotePerson { Name = $"person-{i:D3}", Score = i }).ToArray();
                trace.Events.Clear();
                var rows = await db.SaveManyAsync(input, token);
                var events = trace.Events.ToArray();
                Assert.HasCount(count, rows);
                Assert.AreEqual(enabled ? 1 : 0, events.Count(Grouped));
                foreach (var code in new[] { EncodedStoreCommand.Changes, EncodedStoreCommand.Get,
                    EncodedStoreCommand.ReserveRevisions, EncodedStoreCommand.ApplyBatch })
                {
                    Assert.AreEqual(1, events.Count(e => e.EventName == "ReplyWait" && (long)e.Payload![0]! == (long)code));
                }
                Assert.AreEqual((long)count, events.Single(e => e.EventName == "BatchVerification").Payload![0]);
                var history = events.Single(e => e.EventName == "HistoryLayout").Payload!;
                Assert.AreEqual(history[0], events.Single(e => e.EventName == "HistoryCommit").Payload![0]);
                Assert.AreEqual((long)count + 1, history[2]);
                Assert.AreEqual(enabled, (long)history[1]! > 0);
                foreach (var row in rows)
                {
                    var envelope = row.Envelope!;
                    Assert.IsGreaterThan(0L, envelope.RevisionTimestampUtcMicroseconds);
                    expected.Add(envelope.EnvelopeCacheKey, (row.Name!, row.Score, envelope.RevisionTimestampUtcMicroseconds));
                }
                if (!enabled) continue;

                var before = await data.ExecuteAsync(changes, token);
                changes = changes with { AfterKey = Encoding.UTF8.GetString(before.Payload!) };
                await using var peer = Client(host, true);
                var stale = await peer.QuerySingleAsync(person => person.Score == count, token);
                var changed = rows.OrderBy(r => r.Score).Take(5).ToArray();
                foreach (var row in changed) row.Score += 1000;
                trace.Events.Clear();
                var updated = await db.SaveManyAsync(changed, token);
                Assert.IsFalse(trace.Events.Any(Grouped), "Existing edits cannot take the fresh insert path.");
                foreach (var row in updated)
                {
                    string key = row.Envelope!.EnvelopeCacheKey;
                    long revision = row.Envelope.RevisionTimestampUtcMicroseconds;
                    Assert.IsGreaterThan(expected[key].Revision, revision);
                    expected[key] = (row.Name!, row.Score, revision);
                }
                stale.Score = -1;
                await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(async () => await peer.SaveAsync(stale, token));
                var removed = rows.Single(r => r.Score == count + 5);
                changedKeys = updated.Append(removed).Select(r => r.Envelope!.EnvelopeCacheKey).ToArray();
                Assert.IsTrue(await db.DeleteAsync(removed, token));
                Assert.IsTrue(expected.Remove(removed.Envelope!.EnvelopeCacheKey));
                confirmedCursor = (await data.ExecuteAsync(changes, token)).Payload;
            }
        }
        Assert.HasCount(2 * count - 1, expected);
        Assert.AreEqual(expected.Count, expected.Values.Select(v => v.Revision).Distinct().Count());
        for (int pass = 0; pass < 2; pass++)
        {
            await using var reopened = await open(root, limits, token);
            var feed = await reopened.ExecuteAsync(changes, token);
            Assert.IsFalse(feed.Found, "The saved cursor must resume without a reset.");
            CollectionAssert.AreEqual(confirmedCursor, feed.Payload);
            CollectionAssert.IsSubsetOf(changedKeys, feed.Records!.Select(r => r.Key).ToArray());
            await using (var host = await TcpStoreHost.StartAsync(Serve(reopened)))
            await using (var reader = Client(host, true))
            {
                await reader.InitializeAsync(token);
                var actual = await reader.QueryManyAsync(_ => true).ToListAsync(token);
                Assert.HasCount(expected.Count, actual);
                CollectionAssert.AreEquivalent(expected.Keys.ToArray(), actual.Select(r => r.Envelope!.EnvelopeCacheKey).ToArray());
                foreach (var row in actual)
                {
                    var match = expected[row.Envelope!.EnvelopeCacheKey];
                    Assert.AreEqual(match, (row.Name!, row.Score, row.Envelope.RevisionTimestampUtcMicroseconds));
                }
                Assert.IsNull(await reader.SearchFirstAsync(person => person.Score == count + 5, token));
                Assert.AreEqual(5, (await reader.SearchManyAsync(person => person.Score >= 1000, token).ToListAsync(token)).Count);
            }
            if (pass == 0) await reopened.ExecuteAsync(new() { Command = EncodedStoreCommand.Checkpoint }, token);
        }
    }
}
