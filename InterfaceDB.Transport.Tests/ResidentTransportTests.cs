// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Resident;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Accounts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    private ValueTask<JournaledEncodedEnvelopeStore<ResidentRecord, long>> OpenResidentJournal(
        bool tree, bool inline, IDurableFileSystem? files = null)
    {
        var layout = inline ? new ResidentOptions { PayloadPolicy = new InlinePayloads(8) } : null;
        var directory = Path.Combine(_root, "resident");
        return tree
            ? JournaledEncodedEnvelopeStore<ResidentRecord, long>.OpenAsync(
                ResidentStorage.ForOrderedTree(layout, files: files).Journal, directory,
                new OrderedTreeStoreOptions { MaximumRecordBytes = 16 * 1024 * 1024 })
            : JournaledEncodedEnvelopeStore<ResidentRecord, long>.OpenAsync(
                ResidentStorage.ForBlocks(layout, files: files).Journal, directory,
                new BlockStoreOptions { MaximumRecordBytes = 16 * 1024 * 1024 });
    }

    [TestMethod]
    [DataRow(false, false)] [DataRow(true, false)]
    [DataRow(false, true)] [DataRow(true, true)]
    public async Task ResidentJournal_TwoAuthenticatedClientsSeeCommittedCopyDuringFlush(bool tree, bool inline)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        using var files = new PauseFlush();
        await using var journal = await OpenResidentJournal(tree, inline, files);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, journal));
        await using var writer = OpenUpdating(fixture.Client(host, "admin"));
        await using var reader = OpenUpdating(fixture.Client(host, "admin"));
        var saved = await writer.SaveAsync(new RemotePerson { Name = "before", Score = 10 }, token);
        var key = saved.Envelope!.EnvelopeCacheKey;
        var revision = saved.Envelope.RevisionTimestampUtcMicroseconds;
        await reader.InitializeAsync(token);
        saved.Name = "after";
        saved.Score = 11;
        files.Armed = true;
        var write = writer.SaveAsync(saved, token).AsTask();
        IRemotePerson? previous;
        try
        {
            await files.Started.Task.WaitAsync(token);
            previous = await reader.GetByRecordIdAsync(key, token);
            Assert.AreEqual("before", previous!.Name);
            Assert.AreEqual(revision, previous.Envelope!.RevisionTimestampUtcMicroseconds);
            Assert.AreEqual(10, (await reader.SearchFirstAsync(p => p.Name == "before", token))!.Score);
            Assert.AreEqual(10, (await reader.QuerySingleAsync(p => p.Name == "before", token))!.Score);
            Assert.IsFalse(write.IsCompleted);
        }
        finally { files.Resume.Set(); }
        var updated = await write.WaitAsync(token);
        var current = await reader.GetByRecordIdAsync(key, token);
        Assert.AreEqual("after", current!.Name);
        Assert.AreEqual(updated.Envelope!.RevisionTimestampUtcMicroseconds, current.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.IsGreaterThan(revision, current.Envelope.RevisionTimestampUtcMicroseconds);
        Assert.IsNull(await reader.SearchFirstAsync(p => p.Name == "before", token));
        await Assert.ThrowsAsync<WriteConflictException<IRemotePerson>>(async () => await reader.SaveAsync(previous, token));
    }

    [TestMethod]
    [DataRow(false, false)] [DataRow(true, false)]
    [DataRow(false, true)] [DataRow(true, true)]
    public async Task ResidentJournal_AccountScopesAndIncrementalChangesSurviveReconnect(bool tree, bool inline)
    {
        await using var fixture = await Fixture.Open(_root, creation: AccountCreationMode.Everyone);
        TcpStoreHostOptions Options(IEncodedEnvelopeStore data) => fixture.Host() with
        {
            DefaultAccessPolicy = null,
            Stores = [TcpStoreRegistration.ForContract<IPrivateNote>("people", TcpRepositoryTests.Manifest(), data)]
        };
        string cursor;
        await using (var journal = await OpenResidentJournal(tree, inline))
        await using (var host = await TcpStoreHost.StartAsync(Options(journal)))
        {
            await TcpAccountClient.CreateAsync(fixture.Client(host, "unused"), "alice", Password);
            await TcpAccountClient.CreateAsync(fixture.Client(host, "unused"), "bob", Password);
            await using var a = await TcpEncodedEnvelopeStore.ConnectAsync(fixture.Client(host, "alice"));
            await using var b = await TcpEncodedEnvelopeStore.ConnectAsync(fixture.Client(host, "bob"));
            Assert.AreNotEqual(a.ScopeIdentity, b.ScopeIdentity);
            await a.PutAsync("same", [1]);
            var start = await a.ExecuteAsync(new() { Command = EncodedStoreCommand.Changes, PageSize = 10 });
            cursor = Encoding.UTF8.GetString(start.Payload!);
            await b.ApplyBatchAsync([new("same", [2]), new("bob", [3])]);
            await a.ApplyBatchAsync([new("same", [4]), new("alice", [5])]);
            Assert.IsNull(await b.GetAsync("alice"));
            Assert.IsNull(await a.GetAsync("bob"));
            // Deleting a missing key still records a tombstone in the caller's own feed.
            Assert.IsFalse(await a.DeleteAsync("never-here"));
        }
        await using var reopened = await OpenResidentJournal(tree, inline);
        await using var again = await TcpStoreHost.StartAsync(Options(reopened));
        await using var alice = await TcpEncodedEnvelopeStore.ConnectAsync(fixture.Client(again, "alice"));
        await using var bob = await TcpEncodedEnvelopeStore.ConnectAsync(fixture.Client(again, "bob"));
        var changes = await alice.ExecuteAsync(new() { Command = EncodedStoreCommand.Changes, PageSize = 10, AfterKey = cursor });
        Assert.IsFalse(changes.Found, "Resuming a valid cursor triggered a reset.");
        CollectionAssert.AreEquivalent(new[] { "same", "alice", "never-here" }, changes.Records!.Select(r => r.Key).ToArray());
        CollectionAssert.AreEqual(new byte[] { 4 }, await alice.GetAsync("same"));
        CollectionAssert.AreEqual(new byte[] { 2 }, await bob.GetAsync("same"));
        var page = await bob.EnumerateAsync(10);
        CollectionAssert.AreEquivalent(new[] { "same", "bob" }, page.Records!.Select(r => r.Key).ToArray());
        var values = await alice.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany, Keys = ["bob", "same", "same"] });
        CollectionAssert.AreEqual(new[] { "same", "same" }, values.Records!.Select(r => r.Key).ToArray());
    }

    [TestMethod]
    [DataRow(false, false)] [DataRow(true, false)]
    [DataRow(false, true)] [DataRow(true, true)]
    public async Task ResidentJournal_LostAcknowledgementRequiresReopenAndPreservesAtomicFeed(bool tree, bool inline)
    {
        var files = new LoseBlockAcknowledgement();
        string cursor;
        await using (var store = await OpenResidentJournal(tree, inline, files))
        {
            await store.PutAsync("data", new byte[4096]);
            var start = await store.ExecuteAsync(new() { Command = EncodedStoreCommand.Changes, PageSize = 10 });
            cursor = Encoding.UTF8.GetString(start.Payload!);
            var reads = (ICommittedReadSource)store;
            await using var pinned = reads.TryOpenCommittedRead()!;
            files.Armed = true;
            await Assert.ThrowsAsync<IOException>(async () =>
                await store.ApplyBatchAsync([new("data", [2]), new("more", [3])]));
            Assert.IsFalse(files.Armed);
            await Assert.ThrowsAsync<IOException>(async () => await store.GetAsync("data"));
            Assert.Throws<IOException>(() => reads.TryOpenCommittedRead());
            await Assert.ThrowsAsync<IOException>(async () => await pinned.GetAsync("data"));
        }
        await using var reopened = await OpenResidentJournal(tree, inline);
        CollectionAssert.AreEqual(new byte[] { 2 }, await reopened.GetAsync("data"));
        CollectionAssert.AreEqual(new byte[] { 3 }, await reopened.GetAsync("more"));
        var changes = await reopened.ExecuteAsync(new()
        {
            Command = EncodedStoreCommand.Changes, PageSize = 10, AfterKey = cursor
        });
        Assert.IsFalse(changes.Found);
        CollectionAssert.AreEqual(new[] { "data", "more" }, changes.Records!.Select(x => x.Key).ToArray());
    }

    [TestMethod]
    [DataRow(false, false)] [DataRow(true, false)]
    [DataRow(false, true)] [DataRow(true, true)]
    public async Task ResidentJournal_SharedWindowBufferAndRefusalContracts(bool tree, bool inline)
    {
        var options = inline ? new ResidentOptions { PayloadPolicy = new InlinePayloads(64) } : null;
        var inventory = Path.Combine(_root, "inventory");
        var limits = Path.Combine(_root, "limits");
        if (tree)
        {
            var factory = ResidentStorage.ForOrderedTree(options).Journal;
            await VerifyWindowAsync(() => factory.OpenAsync(inventory, new()), referenced: inline);
            await VerifyRefusalAsync(async () => await JournaledEncodedEnvelopeStore<ResidentRecord, long>.OpenAsync(
                factory, limits, new OrderedTreeStoreOptions { MaximumBatchRecords = 2 }));
        }
        else
        {
            var factory = ResidentStorage.ForBlocks(options).Journal;
            await VerifyWindowAsync(() => factory.OpenAsync(inventory, new()), referenced: inline);
            await VerifyRefusalAsync(async () => await JournaledEncodedEnvelopeStore<ResidentRecord, long>.OpenAsync(
                factory, limits, new BlockStoreOptions { MaximumBatchRecords = 2 }));
        }
    }

    [TestMethod, DoNotParallelize]
    [DataRow(false, false, false)] [DataRow(true, false, false)]
    [DataRow(false, false, true)] [DataRow(true, false, true)]
    [DataRow(false, true, false)] [DataRow(true, true, false)]
    [DataRow(false, true, true)] [DataRow(true, true, true)]
    public Task ResidentJournal_DurableTypedBatchRevisionsAndReopen(bool tree, bool inline, bool protobuf)
    {
        var options = inline ? new ResidentOptions { PayloadPolicy = new InlinePayloads(64) } : null;
        return VerifyDurableBatchAsync(tree ? "Orion" : "Titan", protobuf, async (path, limits, token) =>
            tree ? await JournaledEncodedEnvelopeStore<ResidentRecord, long>.OpenAsync(
                ResidentStorage.ForOrderedTree(options).Journal, path, new OrderedTreeStoreOptions(), limits,
                cancellationToken: token)
            : await JournaledEncodedEnvelopeStore<ResidentRecord, long>.OpenAsync(
                ResidentStorage.ForBlocks(options).Journal, path, new BlockStoreOptions(), limits,
                cancellationToken: token));
    }
}
