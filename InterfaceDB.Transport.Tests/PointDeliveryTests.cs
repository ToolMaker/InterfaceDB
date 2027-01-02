// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    [TestMethod]
    [DoNotParallelize]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PointDelivery_BoundsWritesAndReleasesAdmissionBeforeWaitingForStorage(bool pause)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var journal = new UpdateJournal(fixture.Data);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, journal));
        await using var db = OpenUpdating(fixture.Client(host, "admin"));
        var row = await db.SaveAsync(new RemotePerson { Name = "saved", Score = 15 });
        var key = row.Envelope!.EnvelopeCacheKey;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new PhaseListener();
        if (pause)
            journal.BeforeRead = (request, token) =>
            {
                if (request.Command != EncodedStoreCommand.GetMany) return Task.CompletedTask;
                entered.TrySetResult();
                return finish.Task.WaitAsync(token);
            };
        var read = db.GetByRecordIdAsync(key, timeout.Token).AsTask();
        try
        {
            if (pause)
            {
                await entered.Task.WaitAsync(timeout.Token);
                while (!listener.Events.Any(e => e.EventName == "ReplyWait" &&
                    (long)e.Payload![0]! == TcpPhaseTrace.Admission)) await Task.Delay(5, timeout.Token);
                Assert.IsFalse(read.IsCompleted);
            }
        }
        finally { finish.TrySetResult(); }
        Assert.AreEqual(15, (await read)!.Score);
        var groups = listener.Events.Where(e => e.EventName == "FrameWrite" &&
            (long)e.Payload![1]! > 1).ToArray();
        Assert.HasCount(1, groups);
        var group = groups[0].Payload!;
        Assert.IsTrue((long)group[2]! <= 16 * 1024);
        if (pause)
        {
            Assert.AreEqual((long)WireMessageKind.Response, (long)group[0]!);
            Assert.AreEqual(2L, (long)group[1]!);
        }
        else Assert.IsTrue((long)group[1]! is 2 or 3);
        Assert.IsNull(await db.GetByRecordIdAsync("missing", timeout.Token));
        Assert.AreEqual("saved", (await db.GetByRecordIdAsync(key, timeout.Token))!.Name);
    }

    [TestMethod]
    public async Task PointDelivery_AQuietSubscriptionReceivesAnotherClientsSaveWithoutAnyFollowupCommand()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, fixture.Data));
        await using var writer = OpenUpdating(fixture.Client(host, "admin"));
        await using var observer = OpenUpdating(fixture.Client(host, "admin"));
        var saved = await writer.SaveAsync(new RemotePerson { Name = "before", Score = 5 });
        var key = saved.Envelope!.EnvelopeCacheKey;
        Assert.AreEqual("before", (await writer.GetByRecordIdAsync(key))!.Name);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        await using var sub = observer.SubscribeChanges(() =>
        {
            if (Interlocked.Increment(ref count) == 1) ready.TrySetResult();
            else changed.TrySetResult();
            return ValueTask.CompletedTask;
        });
        await ready.Task.WaitAsync(timeout.Token);
        saved.Name = "after";
        await writer.SaveAsync(saved, timeout.Token);
        await changed.Task.WaitAsync(timeout.Token);
        Assert.AreEqual("after", (await observer.GetByRecordIdAsync(key))!.Name);
    }
}
