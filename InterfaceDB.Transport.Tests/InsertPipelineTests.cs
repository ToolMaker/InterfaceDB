// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    private sealed class TraceInput(byte[] frame, int width) : MemoryStream(frame)
    {
        public int Reads { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            Reads++;
            return base.ReadAsync(buffer[..Math.Min(width, buffer.Length)], token);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(13)]
    [DataRow(32_768)]
    public async Task FramePhase_ReportsOneVerifiedFrameWithoutExtraReads(int width)
    {
        var limits = new TransportLimits();
        var frame = TransportFrameCodec.Encode(new WireMessage
        {
            Kind = WireMessageKind.Request, CorrelationId = 1, TimeoutMilliseconds = 10_000,
            Request = new() { Command = EncodedStoreCommand.Put, Key = "private", Payload = new byte[439] }
        }, limits);
        const int header = TransportFrameCodec.HeaderBytes;
        int body = frame.Length - header, bodyReads = (body + width - 1) / width;
        using var trace = new PhaseListener();
        await using var good = new TraceInput(frame, width);
        var received = await TransportFrameCodec.ReadAsync(good, limits);
        Assert.AreEqual(EncodedStoreCommand.Put, received?.Request?.Command);
        Assert.AreEqual((header + width - 1) / width + bodyReads, good.Reads);
        Assert.IsNull(await TransportFrameCodec.ReadAsync(good, limits));

        var damaged = frame.ToArray();
        damaged[^1] ^= 1;
        foreach (var bytes in new[] { frame[..^1], damaged })
        {
            await using var bad = new TraceInput(bytes, width);
            await Assert.ThrowsExactlyAsync<RemoteStoreException>(
                async () => await TransportFrameCodec.ReadAsync(bad, limits));
        }
        // Incomplete or unverified frames must not look like completed reads.
        var completed = trace.Events.Single(e => e.EventName == "FrameRead").Payload!.Cast<long>().ToArray();
        Assert.AreEqual((long)WireMessageKind.Request, completed[0]);
        Assert.AreEqual((long)EncodedStoreCommand.Put, completed[1]);
        Assert.AreEqual(frame.LongLength, completed[2]);
        Assert.IsTrue(completed.Skip(3).All(ticks => ticks >= 0));
        if (width >= header) Assert.AreEqual(0L, completed[4]);
        var summary = trace.Events.Single(e => e.EventName == "FrameBodyRead").Payload!.Cast<long>().ToArray();
        Assert.AreEqual((long)bodyReads, summary[0]);
        Assert.IsTrue(summary[1] >= 0 && summary[1] < body && summary[1] % width == 0);
        Assert.AreEqual(Math.Min(width, body - summary[1]), summary[2]);
        Assert.IsTrue(summary[3] >= 0 && summary[3] <= completed[5]);
    }

    private static TcpRepository<IRemotePerson> OpenBatchClient(TcpStoreClientOptions client, bool enabled = true)
        => new(new()
        {
            Connection = client with { UseConnectionLogin = true, UseDiscoveryLogin = true, UseInlineReads = true },
            Contract = new TcpRepositoryTests.PersonConfig(), RuntimeTypes = new(typeof(RemotePerson)),
            BatchMutationReads = true, UseBatchCommitCursors = true, UseBatchWritePipeline = enabled
        });

    [TestMethod]
    [DoNotParallelize]
    public async Task InsertPipeline_HistoryByteMetricsAccountForEscapesAndEviction()
    {
        await using var journal = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root, retainedChangeCount: 4);
        using var trace = new PhaseListener();
        await journal.ApplyBatchAsync([new("drop", [1]), new("a\"b", [2]), new("東京", [3])]);
        await journal.ApplyBatchAsync([new("four", [4]), new("five", [5])]);
        var layout = trace.Events.Where(e => e.EventName == "HistoryLayout").Select(e => e.Payload!).ToArray();
        Assert.HasCount(2, layout);
        Assert.AreEqual(0L, layout[0][1]);
        Assert.AreEqual(3L, layout[0][2]);
        var retained = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[]
            { new { Sequence = 2, Key = "a\"b" }, new { Sequence = 3, Key = "東京" } });
        Assert.AreEqual(retained.LongLength - 2, layout[1][1]); // Exclude the surrounding array brackets.
        Assert.AreEqual(2L, layout[1][2]);
        var commit = trace.Events.Last(e => e.EventName == "HistoryCommit").Payload!;
        Assert.AreEqual(commit[0], layout[1][0]);
        Assert.AreEqual(4L, commit[1]);
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(true)]
    [DataRow(false)]
    public async Task InsertPipeline_OnlyFreshBatchesShareTheControlWrite(bool enabled)
    {
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var journal = new UpdateJournal(fixture.Data);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, journal));
        await using var db = OpenBatchClient(fixture.Client(host, "admin"), enabled);
        await db.InitializeAsync();
        using var trace = new PhaseListener();
        var saved = await db.SaveManyAsync(Enumerable.Range(0, 20).Select(i => new RemotePerson { Name = $"fresh-{i}", Score = i }));
        Assert.HasCount(20, saved);
        Assert.HasCount(1, journal.Attempts);
        Assert.AreEqual(20, saved.Select(row => row.Envelope!.RevisionTimestampUtcMicroseconds).Distinct().Count());
        Assert.AreEqual(enabled ? 1 : 0, trace.Events.Count(e => e.EventName == "FrameWrite"
            && (long)e.Payload![0]! == (long)WireMessageKind.Request && (long)e.Payload[1]! == 3));
        foreach (var command in new[] { EncodedStoreCommand.Changes, EncodedStoreCommand.Get,
            EncodedStoreCommand.ReserveRevisions, EncodedStoreCommand.ApplyBatch })
            Assert.AreEqual(1, trace.Events.Count(e => e.EventName == "ReplyWait" && (long)e.Payload![0]! == (long)command));
        Assert.AreEqual(1, trace.Events.Count(e => e.EventName == "BatchVerification" && (long)e.Payload![0]! == 20));
        var frames = trace.Events.Where(e => e.EventName == "FrameRead"
            && (long)e.Payload![1]! == (long)EncodedStoreCommand.ApplyBatch).ToArray();
        CollectionAssert.AreEqual(new long[] { (long)WireMessageKind.Request, (long)WireMessageKind.Response },
            frames.Select(e => (long)e.Payload![0]!).ToArray());
        foreach (var frame in frames)
        {
            Assert.IsTrue(frame.Payload!.All(v => v is long and >= 0));
            Assert.IsGreaterThan((long)TransportFrameCodec.HeaderBytes, (long)frame.Payload![2]!);
            Assert.HasCount(7, frame.Payload);
        }
        Assert.IsTrue(trace.Events.Any(e => e.EventName == "FrameSend" &&
            (long)e.Payload![0]! == (long)WireMessageKind.Request && (long)e.Payload[1]! >= (long)frames[0].Payload![2]!));
        trace.Events.Clear();
        foreach (var row in saved) row.Score++;
        await db.SaveManyAsync(saved);
        Assert.IsFalse(trace.Events.Any(e => e.EventName == "FrameWrite" && (long)e.Payload![1]! == 3));
        await using var reader = OpenBatchClient(fixture.Client(host, "admin"));
        var all = await reader.QueryManyAsync(_ => true).ToListAsync();
        CollectionAssert.AreEquivalent(Enumerable.Range(1, 20).ToArray(), all.Select(x => x.Score).ToArray());
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(EncodedStoreCapabilities.ReserveRevisions | EncodedStoreCapabilities.Write)]
    [DataRow(EncodedStoreCapabilities.Read)]
    [DataRow(EncodedStoreCapabilities.Enumerate)]
    public async Task InsertPipeline_RejectedPreparationLeavesNoCommitOrReusableGrant(EncodedStoreCapabilities denied)
    {
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var journal = new UpdateJournal(fixture.Data);
        var setup = SharedHost(fixture, journal);
        bool refuse = false;
        await using var host = await TcpStoreHost.StartAsync(setup with
        {
            AuthorizeIdentity = (user, alias, required) => setup.AuthorizeIdentity!(user, alias, required)
                && (required != denied || !Volatile.Read(ref refuse))
        });
        await using var db = OpenBatchClient(fixture.Client(host, "admin"));
        await db.InitializeAsync();
        var input = new[] { new RemotePerson { Name = "a" }, new RemotePerson { Name = "b" } };
        Volatile.Write(ref refuse, true);
        var error = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await db.SaveManyAsync(input));
        Assert.AreEqual(RemoteErrorCode.Unauthorized, error.Code);
        Assert.IsEmpty(journal.Attempts);
        Assert.IsTrue(input.All(i => i.Envelope is null));
        Volatile.Write(ref refuse, false);
        var saved = await db.SaveManyAsync(input);
        Assert.HasCount(1, journal.Attempts);
        Assert.AreEqual("a", (await db.GetByRecordIdAsync(saved[0].Envelope!.EnvelopeCacheKey))!.Name);
    }

    [TestMethod]
    public async Task InsertPipeline_NoEarlyPublicationOrAutomaticReplayOnUncertainCommit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var journal = new UpdateJournal(fixture.Data)
        {
            BeforeCommit = async token => { entered.TrySetResult(); await finish.Task.WaitAsync(token); },
            LoseAcknowledgement = true
        };
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, journal));
        await using var db = OpenBatchClient(fixture.Client(host, "admin"));
        await db.InitializeAsync(timeout.Token);
        var rows = new[] { new RemotePerson { Name = "one" }, new RemotePerson { Name = "two" } };
        var pending = db.SaveManyAsync(rows, timeout.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            Assert.IsFalse(pending.IsCompleted);
            Assert.IsTrue(rows.All(row => row.Envelope is null));
        }
        finally { finish.TrySetResult(); }
        await Assert.ThrowsExactlyAsync<RemoteRepositoryCommitOutcomeUnknownException>(async () => await pending);
        Assert.IsTrue(rows.All(row => row.Envelope is null));
        Assert.HasCount(1, journal.Attempts);
        journal.LoseAcknowledgement = false;
        await using var observer = OpenBatchClient(fixture.Client(host, "admin"));
        Assert.AreEqual(2, (await observer.ReadDeltaAsync(null, [], timeout.Token)).Records.Count);
    }

    [TestMethod]
    public void InsertPipeline_OnlyExactOneShotReservationsCanBeUsed()
    {
        var plan = new TcpEncodedEnvelopeStore.InsertPipeline(4);
        var changes = new EncodedStoreRequest { Command = EncodedStoreCommand.Changes, AfterKey = "cursor", PageSize = 64 };
        Assert.IsTrue(plan.CanPrepare(changes, 2));
        Assert.IsFalse(plan.CanPrepare(changes with { AfterKey = null }, 2));
        Assert.IsFalse(plan.CanPrepare(changes, 3));
        var clock = new WireMessage { Kind = WireMessageKind.Response, CorrelationId = 3, Response = new() };
        var grant = clock with { CorrelationId = 4 };
        plan.Remember(clock, grant);
        var commit = new EncodedStoreRequest { Command = EncodedStoreCommand.ApplyBatch,
            Mutations = [new("a", [1]), new("b", [1]), new("c", [1]), new("d", [1])] };
        Assert.ThrowsExactly<InvalidOperationException>(() => plan.Take(commit));
        Assert.ThrowsExactly<InvalidOperationException>(() => plan.Take(plan.Reservation with { PageSize = 3 }));
        Assert.ThrowsExactly<InvalidOperationException>(() => plan.Take(plan.Reservation with { Payload = new byte[8] }));
        Assert.IsNull(plan.Take(TcpEncodedEnvelopeStore.InsertPipeline.Clock with { Key = "different" }));
        Assert.AreSame(clock, plan.Take(TcpEncodedEnvelopeStore.InsertPipeline.Clock));
        Assert.IsNull(plan.Take(TcpEncodedEnvelopeStore.InsertPipeline.Clock));
        Assert.IsTrue(plan.HasUnclaimedReservation);
        Assert.IsFalse(plan.CanReleaseWith(commit));
        Assert.AreSame(grant, plan.Take(plan.Reservation));
        Assert.IsFalse(plan.HasUnclaimedReservation);
        Assert.IsNull(plan.Take(plan.Reservation));
        Assert.IsTrue(plan.CanReleaseWith(commit));
        Assert.IsFalse(plan.CanReleaseWith(commit with { Mutations = [new("a", [1]), new("b", [1])] }));
    }
}

public sealed partial class TcpRepositoryTests
{
    private sealed class OptionalChangeFeed(IEncodedEnvelopeStore inner) : IEncodedEnvelopeStore, IExactBatchJournal
    {
        public bool SupportsCommitCursors => true;
        public EncodedStoreCapabilities Capabilities => inner.Capabilities;
        public volatile bool DisableChanges;
        public int Rejected;
        public ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken token = default)
        {
            if (DisableChanges && request.Command == EncodedStoreCommand.Changes)
            {
                Interlocked.Increment(ref Rejected);
                throw new NotSupportedException();
            }
            return inner.ExecuteAsync(request, token);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestMethod]
    public async Task InsertPipeline_DrainsControlsWhenTheFeedRequiresSnapshotFallback()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var journal = new OptionalChangeFeed(storage);
        await using var host = await Host(journal);
        var options = Options(host, Token("alice")) with
            { UseBatchCommitCursors = true, BatchMutationReads = true, UseBatchWritePipeline = true };
        await using var db = new TcpRepository<IRemotePerson>(options);
        await db.InitializeAsync();
        journal.DisableChanges = true;
        var saved = await db.SaveManyAsync([new RemotePerson { Name = "one" }, new RemotePerson { Name = "two" }]);
        Assert.AreEqual(1, journal.Rejected);
        Assert.HasCount(2, saved);
        await db.SaveManyAsync([new RemotePerson { Name = "three" }, new RemotePerson { Name = "four" }]);
        Assert.AreEqual(4, (await db.QueryManyAsync(_ => true).ToListAsync()).Count);
    }

    [TestMethod]
    [DataRow("verification")]
    [DataRow("missing")]
    [DataRow("mismatch")]
    [DataRow("ok")]
    public async Task InsertPipeline_OnlyAValidMatchingConfirmationAdvancesTheLocalCursor(string mode)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var journal = new TestJournal(storage);
        await using var host = await Host(journal);
        var decoder = new CheckedDecoder(true);
        var options = WithSerializer(host, decoder, Manifest()) with
            { UseBatchCommitCursors = true, BatchMutationReads = true, UseBatchWritePipeline = true };
        await using var db = new TcpRepository<IRemotePerson>(options);
        await db.InitializeAsync();
        if (mode == "verification") decoder.AfterDecode = () => throw new InvalidDataException("cannot recover submitted bytes");
        if (mode == "missing") journal.Intercept = _ => null;
        if (mode == "mismatch") journal.Intercept = c => c with { Before = "other" };
        var saved = await db.SaveManyAsync([new RemotePerson { Name = "first" }, new RemotePerson { Name = "second" }]);
        Assert.IsTrue(saved.All(v => v.Envelope?.RevisionTimestampUtcMicroseconds > 0));
        Assert.AreEqual(1, journal.Calls.Count(c => c.CaptureCommitCursors));
        decoder.AfterDecode = null;
        journal.Intercept = null;
        journal.Calls.Clear();
        await db.SaveManyAsync([new RemotePerson { Name = "third" }, new RemotePerson { Name = "fourth" }]);
        Assert.AreEqual(mode != "ok", journal.Calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
        Assert.AreEqual(4, (await db.ReadDeltaAsync(null, [])).Records.Count);
    }
}
