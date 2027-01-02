// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WriteQueue_TcpKeepsConditionalSnapshotsAndNeverRetriesLostReplies(bool loseReply)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var journal = new UpdateJournal(fixture.Data);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, journal));
        var client = fixture.Client(host, "admin");
        await using var db = OpenUpdating(client);
        await using var reader = OpenUpdating(client);
        await using var queue = new RepositoryWriteQueue<IRemotePerson>(db, new ScalarWriteSnapshotter<IRemotePerson>(), new());
        var original = new RemotePerson { Name = "first", Score = 1 };
        Assert.IsTrue(queue.TrySubmit(original, out var creation, token));
        original.Name = "uncommitted";
        var edit = await creation.WaitAsync(token);
        Assert.AreEqual("first", edit.Name);
        Assert.IsNull(original.Envelope);
        var key = edit.Envelope!.EnvelopeCacheKey;
        var prior = edit.Envelope.RevisionTimestampUtcMicroseconds;
        edit.Name = "accepted";
        journal.Attempts.Clear();
        journal.LoseAcknowledgement = loseReply;
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        journal.BeforeCommit = ct =>
        {
            blocked.TrySetResult();
            return resume.Task.WaitAsync(ct);
        };
        Assert.IsTrue(queue.TrySubmit(edit, out var completion, token));
        try
        {
            await blocked.Task.WaitAsync(token);
            edit.Name = "later";
            Assert.IsFalse(completion.IsCompleted);
            Assert.IsFalse(queue.DrainAsync(token).IsCompleted);
        }
        finally { resume.TrySetResult(); }
        if (loseReply)
            await Assert.ThrowsExactlyAsync<RemoteRepositoryCommitOutcomeUnknownException>(() => completion);
        else
            Assert.AreEqual("accepted", (await completion.WaitAsync(token)).Name);
        await queue.DrainAsync(token);
        Assert.AreEqual(loseReply ? 1L : 0L, queue.Status.Failed);
        Assert.AreEqual(prior, edit.Envelope.RevisionTimestampUtcMicroseconds);
        Assert.HasCount(1, journal.Attempts);
        journal.LoseAcknowledgement = false;
        var actual = await reader.GetByRecordIdAsync(key, token);
        Assert.AreEqual("accepted", actual!.Name);
        Assert.IsTrue(actual.Envelope!.RevisionTimestampUtcMicroseconds > prior);
    }
}
