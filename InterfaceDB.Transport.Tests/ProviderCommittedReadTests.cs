// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    private async ValueTask<IEncodedEnvelopeStore> OpenReadProviderAsync(string engine)
    {
        var path = Path.Combine(_root, engine);
        return engine switch
        {
            "SegmentCore" or "SegmentCore-WAL" => await SegmentCoreEncodedEnvelopeStore.OpenAsync(path,
                transactionProtocol: engine == "SegmentCore" ? SegmentCoreTransactionProtocol.ParticipantCommit
                    : SegmentCoreTransactionProtocol.MutationWriteAheadLog),
            "Atlas" or "Atlas-WAL" => await JournaledEncodedEnvelopeStore<AtlasCoreRecord, AtlasCoreCheckpointResult>
                .OpenAsync(new AtlasCoreJournalFactory(), path, new AtlasCoreOptions
                {
                    TransactionProtocol = engine == "Atlas" ? AtlasCoreTransactionProtocol.ParticipantCommitJournal
                        : AtlasCoreTransactionProtocol.MutationWriteAheadLog
                }),
            "Orion" => await JournaledEncodedEnvelopeStore<OrderedTreeRecord, long>.OpenAsync(
                new OrderedTreeStoreFactory().Journal, path, new OrderedTreeStoreOptions()),
            "Titan" => await OpenTitanAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(engine))
        };
    }

    [TestMethod]
    [DataRow("SegmentCore")]
    [DataRow("SegmentCore-WAL")]
    [DataRow("Atlas")]
    [DataRow("Atlas-WAL")]
    [DataRow("Orion")]
    [DataRow("Titan")]
    public async Task ProviderCommittedRead_PagesBytesAndHistoryShareOneGeneration(string engine)
    {
        await using var store = await OpenReadProviderAsync(engine);
        var source = store as ICommittedReadSource;
        Assert.IsNotNull(source);
        await using var empty = source.TryOpenCommittedRead();
        Assert.IsNotNull(empty);
        await store.ApplyBatchAsync([new("a", [1]), new("b", [2]), new("d", [4])]);
        await using var first = source.TryOpenCommittedRead()!;
        await using var same = source.TryOpenCommittedRead()!;
        var changes = new EncodedStoreRequest { Command = EncodedStoreCommand.Changes, PageSize = 10 };
        var initial = await first.ExecuteAsync(changes);
        var page = await first.EnumerateAsync(1);
        Assert.AreEqual("a", page.Records!.Single().Key);
        Assert.IsNotNull(page.NextAfterKey);

        await store.ApplyBatchAsync([new("a", [11]), new("b", null), new("c", [13])]);
        await using var second = source.TryOpenCommittedRead()!;
        await store.ApplyBatchAsync([new("a", [21]), new("b", [22]), new("c", null)]);
        await store.ExecuteAsync(new() { Command = EncodedStoreCommand.Checkpoint });
        await same.DisposeAsync();

        Assert.IsEmpty((await empty.EnumerateAsync(10)).Records!);
        Assert.IsNull(await empty.GetAsync("a"));
        var rest = await first.EnumerateAsync(8, page.NextAfterKey);
        CollectionAssert.AreEqual(new[] { "b", "d" }, rest.Records!.Select(r => r.Key).ToArray());
        CollectionAssert.AreEqual(new byte[] { 2 }, rest.Records![0].Payload);
        var many = await first.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany, Keys = ["a", "b", "c"] });
        CollectionAssert.AreEquivalent(new[] { "a", "b" }, many.Records!.Select(r => r.Key).ToArray());
        CollectionAssert.AreEqual(new byte[] { 1 }, await first.GetAsync("a"));
        Assert.IsNull(await first.GetAsync("c"));
        CollectionAssert.AreEqual(initial.Payload, (await first.ExecuteAsync(changes)).Payload);
        CollectionAssert.AreEqual(new byte[] { 11 }, await second.GetAsync("a"));
        Assert.IsNull(await second.GetAsync("b"));
        CollectionAssert.AreEqual(new byte[] { 13 }, await second.GetAsync("c"));
        CollectionAssert.AreEqual(new byte[] { 21 }, await store.GetAsync("a"));
        CollectionAssert.AreEqual(new byte[] { 22 }, await store.GetAsync("b"));
        Assert.IsNull(await store.GetAsync("c"));
        await Assert.ThrowsExactlyAsync<EncodedStoreRequestRejectedException>(async () => await first.PutAsync("x", [42]));
        await first.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await first.GetAsync("a"));
    }

    [TestMethod]
    [DataRow("SegmentCore", true)]
    [DataRow("SegmentCore-WAL", false)]
    [DataRow("Atlas", false)]
    [DataRow("Atlas-WAL", true)]
    [DataRow("Orion", true)]
    public async Task ProviderCommittedRead_SecondTcpClientCanReadWhileWriterOwnsTheScope(string engine, bool inline)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        await using var journal = await OpenReadProviderAsync(engine);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, journal, width: 1));
        var options = fixture.Client(host, "admin");
        await using var writer = OpenUpdating(options, false);
        var row = await writer.SaveAsync(new RemotePerson { Name = "before", Score = 10 }, ct);
        var key = row.Envelope!.EnvelopeCacheKey;
        var revision = row.Envelope.RevisionTimestampUtcMicroseconds;
        await using var reader = inline ? OpenUpdating(options, false) : new TcpRepository<IRemotePerson>(new()
        {
            Connection = options with { ReuseRepositoryConnections = false },
            Contract = new TcpRepositoryTests.PersonConfig(), RuntimeTypes = new(typeof(RemotePerson))
        });
        if (inline) await reader.InitializeAsync(ct);
        IRemotePerson stale;
        // A raw lease owns the same scope for this entire block. A queued read would time out.
        await using (var exclusive = await TcpEncodedEnvelopeStore.ConnectAsync(options, ct))
        {
            stale = (await reader.GetByRecordIdAsync(key, ct))!;
            Assert.AreEqual(revision, stale.Envelope!.RevisionTimestampUtcMicroseconds);
            Assert.AreEqual("before", stale.Name);
            Assert.AreEqual(10, (await reader.SearchFirstAsync(p => p.Name == "before", ct))!.Score);
            Assert.AreEqual(10, (await reader.QueryFirstByStorageKeyAsync(key, ct))!.Score);
            Assert.AreEqual(10, (await reader.QuerySingleAsync(p => p.Name == "before", ct))!.Score);
            Assert.IsNotNull(await exclusive.GetAsync(key, ct));
        }
        row.Name = "after";
        var saved = await writer.SaveAsync(row, ct);
        var current = await reader.GetByRecordIdAsync(key, ct);
        Assert.AreEqual("after", current!.Name);
        Assert.AreEqual(saved.Envelope!.RevisionTimestampUtcMicroseconds, current.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.IsNull(await reader.SearchFirstAsync(p => p.Name == "before", ct));
        await Assert.ThrowsAsync<WriteConflictException<IRemotePerson>>(async () => await reader.SaveAsync(stale, ct));
    }

    [TestMethod]
    [DataRow("Titan")]
    [DataRow("Orion")]
    public async Task ProviderCommittedRead_DirectPagesAndChangesDoNotQueueBehindAFlush(string engine)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var disk = new PauseFlush();
        await using IEncodedEnvelopeStore journal = engine == "Orion"
            ? await JournaledEncodedEnvelopeStore<OrderedTreeRecord, long>.OpenAsync(
                new OrderedTreeStoreFactory(disk).Journal, Path.Combine(_root, engine), new OrderedTreeStoreOptions())
            : await OpenTitanAsync(disk);
        await journal.ApplyBatchAsync([new("one", [1]), new("two", [2])], token);
        var changes = new EncodedStoreRequest { Command = EncodedStoreCommand.Changes, PageSize = 8 };
        var initial = await journal.ExecuteAsync(changes, token);
        changes = changes with { AfterKey = System.Text.Encoding.UTF8.GetString(initial.Payload!) };
        disk.Armed = true;
        var write = Task.Run(async () => await journal.ApplyBatchAsync(
            [new("one", [11]), new("two", null), new("three", [13])]));
        try
        {
            await disk.Started.Task.WaitAsync(token);
            var page = await journal.EnumerateAsync(8, cancellationToken: token);
            CollectionAssert.AreEqual(new[] { "one", "two" }, page.Records!.Select(r => r.Key).ToArray());
            CollectionAssert.AreEqual(new byte[] { 1 }, page.Records![0].Payload);
            var same = await journal.ExecuteAsync(changes, token);
            Assert.IsEmpty(same.Records!);
            CollectionAssert.AreEqual(initial.Payload, same.Payload);
            Assert.IsFalse(write.IsCompleted);
        }
        finally
        {
            disk.Resume.Set();
            await write.WaitAsync(TimeSpan.FromSeconds(10));
        }
        CollectionAssert.AreEqual(new byte[] { 11 }, await journal.GetAsync("one"));
        Assert.IsNull(await journal.GetAsync("two"));
        Assert.HasCount(3, (await journal.ExecuteAsync(changes)).Records!);
    }
}
