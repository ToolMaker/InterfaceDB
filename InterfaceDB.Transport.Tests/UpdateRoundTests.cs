// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

[TestClass]
public sealed class UpdateRoundTests
{
    private sealed class Journal : IEncodedEnvelopeStore
    {
        public EncodedStoreCapabilities Capabilities => EncodedStoreCapabilities.All;
        internal List<EncodedMutation[]> Commits { get; } = [];
        internal int RecordReads;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (request.Command == EncodedStoreCommand.Get)
            {
                if (request.Key == RepositoryRevisionStore.ClockKey)
                    return ValueTask.FromResult(new EncodedStoreResponse
                    {
                        Payload = RepositoryRevisionStore.EncodeClock(2_000_000_000_000_000), Found = true
                    });
                RecordReads++;
                return ValueTask.FromResult(request.Key == "missing"
                    ? new EncodedStoreResponse() : new EncodedStoreResponse { Found = true, Payload = [0] });
            }
            if (request.Command != EncodedStoreCommand.ApplyBatch) throw new InvalidOperationException("Unexpected dispatch.");
            Commits.Add(request.Mutations!);
            return ValueTask.FromResult(new EncodedStoreResponse { AffectedCount = request.Mutations!.Length });
        }
    }

    private static RepositoryRevisionStore Open(IConcurrentUpdate participant, Journal journal,
        Func<CancellationToken, ValueTask<bool>>? check = null, int capacity = 32)
        => new(journal, TimeProvider.System, new() { MaximumBatchItems = capacity },
            new UpdateSession(participant, new(null, CancellationToken.None, TimeSpan.FromSeconds(2),
                TimeProvider.System, DateTimeOffset.MaxValue, check ?? (_ => ValueTask.FromResult(true)))));

    private static readonly EncodedStoreRequest Reserve = new() { Command = EncodedStoreCommand.ReserveRevisions, PageSize = 1 };

    [TestMethod]
    public void ConcurrentUpdates_SharedMeasurementAppliesEachConnectionsKeyReserveAndCapacity()
    {
        EncodedMutation[] batch = [new("魚", [1, 2]) { IdentityProof = [3, 4] }, new("b", null)];
        var measured = TransportValidation.MeasureBatch(batch);
        var bytes = TransportValidation.FrameOverheadReserve + 2 * TransportValidation.RecordOverheadReserve
            + 3 + 2 + 2 + 2 + 1;
        Assert.AreEqual((long)bytes, measured.Bytes);
        var limits = new TransportLimits { MaximumKeyBytes = 64, MaximumFrameBytes = bytes + 64, MaximumBatchItems = 2 };
        measured.Check(limits);
        Assert.ThrowsExactly<EncodedStoreRequestRejectedException>(
            () => measured.Check(limits with { MaximumKeyBytes = 65 }));
        Assert.ThrowsExactly<EncodedStoreRequestRejectedException>(
            () => measured.Check(limits with { MaximumBatchItems = 1 }));
    }

    private static EncodedStoreRequest Edit(string key, long free = 1000) => new()
    {
        Command = EncodedStoreCommand.ApplyBatch, Mutations = [new(key, [1, 2, 3])], UpdateHeadroom = free
    };

    [TestMethod]
    public async Task ConcurrentUpdates_AReservationCannotInsertDeleteImportChangeKeysOrModifyTheClock()
    {
        var journal = new Journal();
        var round = new UpdateRound();
        using var member = round.TryJoin("a")!;
        using var absent = round.TryJoin("missing")!;
        var session = Open(member, journal);
        var missing = Open(absent, journal);
        async Task Reject(EncodedStoreRequest request) =>
            Assert.AreEqual(RemoteErrorCode.InvalidRequest, (await Assert.ThrowsExactlyAsync<EncodedStoreRequestRejectedException>(
                async () => await session.ExecuteAsync(request))).Code);

        await Reject(Edit("a"));
        await Reject(Reserve with { PageSize = 2 });
        await Reject(Reserve with { Payload = BitConverter.GetBytes(42L) });
        await session.ExecuteAsync(Reserve);
        await Reject(Reserve);
        await Reject(Edit("b"));
        await Reject(Edit("a", -1));
        await Reject(Edit(RepositoryRevisionStore.ClockKey));
        await Reject(Edit("a") with { Mutations = [new("a", null)] });
        await Reject(Edit("a") with { Mutations = [new("a", [1]), new("b", [2])] });
        await Reject(new() { Command = EncodedStoreCommand.Put, Key = "a", Payload = [1] });
        await Reject(new() { Command = EncodedStoreCommand.Delete, Key = "a" });
        await Reject(new() { Command = EncodedStoreCommand.Checkpoint });
        await Reject(new() { Command = EncodedStoreCommand.Search, Payload = [1] });
        await missing.ExecuteAsync(Reserve);
        await Assert.ThrowsExactlyAsync<EncodedStoreRequestRejectedException>(async () => await missing.ExecuteAsync(Edit("missing")));
        Assert.IsEmpty(journal.Commits);
        absent.Dispose();
        var read = await session.GetAsync("a");
        Assert.IsNotNull(read);
        var reads = journal.RecordReads;
        Assert.AreEqual(1, (await session.ExecuteAsync(Edit("a"))).AffectedCount);
        Assert.AreEqual(reads, journal.RecordReads);
        await Reject(Edit("a"));
        Assert.HasCount(1, journal.Commits);
    }

    [TestMethod]
    [DataRow("none")]
    [DataRow("headroom")]
    [DataRow("limit")]
    [DataRow("denied")]
    [DataRow("cancelled")]
    public async Task ConcurrentUpdates_OutOfOrderPreparationChecksEveryBudgetAndAuthorization(string condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancelled = new CancellationTokenSource();
        var journal = new Journal();
        var round = new UpdateRound();
        using var first = round.TryJoin("first")!;
        using var second = round.TryJoin("second")!;
        var allowed = true;
        var a = Open(first, journal);
        var b = Open(second, journal, _ => ValueTask.FromResult(allowed), condition == "limit" ? 2 : 32);
        await a.ExecuteAsync(Reserve);
        await b.ExecuteAsync(Reserve);
        var low = a.Reservation!.Value.Last;
        var high = b.Reservation!.Value.Last;
        Assert.IsGreaterThan(2_000_000_000_000_000L, low);
        Assert.IsGreaterThan(low, high);
        var later = b.ExecuteAsync(Edit("second", condition == "headroom" ? 1 : 2), cancelled.Token).AsTask();
        Assert.IsFalse(later.IsCompleted);
        Assert.IsNull(round.TryJoin("late"));
        if (condition == "cancelled") cancelled.Cancel();
        if (condition == "denied") allowed = false;
        var earlier = await a.ExecuteAsync(Edit("first")).AsTask().WaitAsync(deadline.Token);
        Assert.AreEqual(1, earlier.AffectedCount);
        if (condition == "headroom")
            Assert.AreEqual(RemoteErrorCode.LimitExceeded,
                (await Assert.ThrowsExactlyAsync<EncodedStoreRequestRejectedException>(async () => await later)).Code);
        else if (condition is "denied" or "cancelled")
            Assert.AreEqual(condition == "denied" ? RemoteErrorCode.Unauthorized : RemoteErrorCode.DeadlineExceeded,
                (await Assert.ThrowsExactlyAsync<UpdateRefusedException>(async () => await later)).Code);
        else
            Assert.AreEqual(1, (await later).AffectedCount);
        bool both = condition is "none" or "limit";
        Assert.HasCount(condition == "limit" ? 2 : 1, journal.Commits);
        CollectionAssert.AreEqual(both ? new[] { "first", "second" } : new[] { "first" },
            journal.Commits.SelectMany(c => c[..^1]).Select(m => m.Key).ToArray());
        Assert.AreEqual(both ? high : low, RepositoryRevisionStore.DecodeClock(journal.Commits[^1][^1].Payload!));
        if (condition == "limit")
            Assert.AreEqual(low, RepositoryRevisionStore.DecodeClock(journal.Commits[0][^1].Payload!));
    }

    [TestMethod]
    public async Task ConcurrentUpdates_WireExtensionIsBoundToTheNegotiatedCommandAndLimits()
    {
        var limits = new TransportLimits();
        const RepositoryFeatures features = RepositoryFeatures.ConnectionLogin
            | RepositoryFeatures.KeyedReads | RepositoryFeatures.ConcurrentUpdate;
        var hello = new WireMessage
        {
            Kind = WireMessageKind.Hello, CorrelationId = 1, Features = features,
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, UpdateKey = "existing-key"
        };
        var request = new WireMessage
        {
            Kind = WireMessageKind.Request, CorrelationId = 2, TimeoutMilliseconds = 3000,
            Request = Edit("existing-key") with { UpdateHeadroom = null }, UpdateHeadroom = 0
        };
        var legacy = hello with { Features = features & ~RepositoryFeatures.ConcurrentUpdate, UpdateKey = null };
        foreach (var message in new[] { legacy, hello, request, request with { UpdateHeadroom = long.MaxValue } })
        {
            using var stream = new MemoryStream(TransportFrameCodec.Encode(message, limits));
            var received = await TransportFrameCodec.ReadAsync(stream, limits);
            Assert.IsNotNull(received);
            Assert.AreEqual(message.Features, received.Features);
            Assert.AreEqual(message.UpdateHeadroom, received.UpdateHeadroom);
            Assert.AreEqual(message.UpdateKey, received.UpdateKey);
        }
        foreach (var invalid in new[]
        {
            hello with { UpdateKey = null },
            hello with { UpdateKey = RepositoryRevisionStore.ClockKey },
            hello with { UpdateKey = ScopedEncodedStore.ChangeJournalPrefix + "other" },
            hello with { UpdateKey = "idbp1." + new string('A', 64) + ".foreign" },
            hello with { Features = RepositoryFeatures.ConcurrentUpdate },
            hello with { Request = new() { Command = EncodedStoreCommand.Get, Key = "existing-key" } },
            legacy with { UpdateKey = "unnegotiated" },
            request with { UpdateHeadroom = -1 },
            request with { Request = new() { Command = EncodedStoreCommand.Delete, Key = "existing-key" } },
            request with { Request = Edit("a") with { Mutations = [new("a", [1]), new("b", [2])] } }
        })
        {
            var error = Assert.ThrowsExactly<RemoteStoreException>(() => TransportFrameCodec.Encode(invalid, limits));
            Assert.AreEqual(RemoteErrorCode.ProtocolError, error.Code);
        }
    }

    [TestMethod]
    public async Task SharedSearch_TwoReadOnlyPagesCannotUpgradeOrLetAQueuedWriterCrossTheirView()
    {
        var gate = new SharedScopeScheduler(4);
        using var first = gate.Enter(null, EncodedStoreCommand.Search, true, out var waited, readOnlySearch: true);
        Assert.IsFalse(waited);
        using var second = gate.Enter(null, EncodedStoreCommand.Search, true, out waited, readOnlySearch: true);
        Assert.IsFalse(waited);
        Assert.IsTrue(first.SharedSearch && second.SharedSearch);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await second.ContinueSearchExclusivelyAsync(CancellationToken.None));
        using var edit = gate.Enter("write", null, true, out waited);
        Assert.IsTrue(waited);
        using var late = gate.Enter(null, EncodedStoreCommand.Search, true, out waited, readOnlySearch: true);
        Assert.IsTrue(waited);
        first.Dispose();
        Assert.IsFalse(edit.Granted.Task.IsCompleted);
        second.Dispose();
        Assert.IsTrue(edit.Granted.Task.IsCompleted);
        Assert.IsFalse(late.Granted.Task.IsCompleted);
        edit.Dispose();
        Assert.IsTrue(late.Granted.Task.IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task SharedSearch_OnlyOneUpgradableSearchAndNoWriterBetweenPages()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var gate = new SharedScopeScheduler(4);
        using var first = gate.Enter(null, EncodedStoreCommand.GetMany, true, out _);
        using var search = gate.Enter(null, EncodedStoreCommand.Search, true, out var waited);
        Assert.IsFalse(waited);
        using var second = gate.Enter(null, EncodedStoreCommand.GetMany, true, out waited);
        Assert.IsFalse(waited);
        using var busy = gate.Enter(null, EncodedStoreCommand.Search, false, out waited);
        Assert.IsTrue(waited, "Two simultaneous checkouts must never mutate the same index.");
        var continuation = search.ContinueSearchExclusivelyAsync(timeout.Token).AsTask();
        Assert.IsFalse(continuation.IsCompleted);
        using var noBarging = gate.Enter(null, EncodedStoreCommand.GetMany, false, out waited);
        Assert.IsTrue(waited, "Continuation seals the round even with a free slot.");
        using var edit = gate.Enter("edit", null, true, out waited);
        Assert.IsTrue(waited);
        using var next = gate.Enter(null, EncodedStoreCommand.Search, true, out _);
        using var laterPoint = gate.Enter(null, EncodedStoreCommand.GetMany, true, out _);
        second.Dispose();
        Assert.IsTrue(search.ReadOnly);
        Assert.IsFalse(continuation.IsCompleted);
        first.Dispose();
        await continuation;
        Assert.IsFalse(search.ReadOnly);
        Assert.IsFalse(edit.Granted.Task.IsCompleted);
        search.Dispose();
        Assert.IsTrue(edit.Granted.Task.IsCompleted);
        Assert.IsFalse(next.Granted.Task.IsCompleted);
        Assert.IsFalse(laterPoint.Granted.Task.IsCompleted);
        edit.Dispose();
        Assert.IsTrue(next.Granted.Task.IsCompleted);
        Assert.IsTrue(laterPoint.Granted.Task.IsCompleted);
    }

    [TestMethod]
    public void SharedSearch_QueuedSearchAndWriterCannotOvertakeEachOther()
    {
        var gate = new SharedScopeScheduler(4);
        using var holder = gate.Enter(null, null, true, out _);
        using var point = gate.Enter(null, EncodedStoreCommand.GetMany, true, out _);
        using var writer = gate.Enter("first", null, true, out _);
        using var search = gate.Enter(null, EncodedStoreCommand.Search, true, out _);
        using var second = gate.Enter("second", null, true, out _);
        holder.Dispose();
        Assert.IsTrue(point.Granted.Task.IsCompleted);
        Assert.IsFalse(writer.Granted.Task.IsCompleted);
        Assert.IsFalse(search.Granted.Task.IsCompleted);
        point.Dispose();
        Assert.IsTrue(writer.Granted.Task.IsCompleted);
        Assert.IsFalse(search.Granted.Task.IsCompleted);
        Assert.IsFalse(second.Granted.Task.IsCompleted);
        writer.Dispose();
        Assert.IsTrue(search.Granted.Task.IsCompleted);
        Assert.IsFalse(second.Granted.Task.IsCompleted);
        search.Dispose();
        Assert.IsTrue(second.Granted.Task.IsCompleted);
    }

    [TestMethod]
    public async Task SharedSearch_CancelledDrainRetainsTheScopeUntilLiveReadersSettle()
    {
        var gate = new SharedScopeScheduler(3);
        using var search = gate.Enter(null, EncodedStoreCommand.Search, true, out _);
        using var hit = gate.Enter(null, EncodedStoreCommand.GetMany, true, out var queued);
        Assert.IsFalse(queued);
        using var abandoned = gate.Enter(null, EncodedStoreCommand.Search, true, out queued);
        Assert.IsTrue(queued);
        abandoned.Dispose();
        using var cancel = new CancellationTokenSource();
        var continuation = search.ContinueSearchExclusivelyAsync(cancel.Token).AsTask();
        using var writer = gate.Enter("one", null, true, out _);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await continuation);
        Assert.IsTrue(search.ReadOnly);
        search.Dispose();
        Assert.IsFalse(writer.Granted.Task.IsCompleted);
        hit.Dispose();
        Assert.IsTrue(writer.Granted.Task.IsCompleted);
        writer.Dispose();
        using var retry = gate.Enter(null, EncodedStoreCommand.Search, true, out queued);
        Assert.IsFalse(queued);
        await retry.ContinueSearchExclusivelyAsync(CancellationToken.None);
        Assert.IsFalse(retry.ReadOnly);
        Assert.IsFalse(abandoned.Granted.Task.IsCompleted);
    }

    [TestMethod]
    public void ConcurrentUpdates_ScopeKeepsExclusiveOperationsOrderedThroughWithdrawals()
    {
        var gate = new SharedScopeScheduler(2);
        using var a = gate.Enter("a", null, true, out var queued);
        Assert.IsFalse(queued);
        using var b = gate.Enter("b", null, true, out queued);
        Assert.IsFalse(queued);
        using var busy = gate.Enter("c", null, false, out queued);
        Assert.IsTrue(queued);
        using var withdrawn = gate.Enter("c", null, true, out queued);
        Assert.IsTrue(queued);
        using var exclusive = gate.Enter(null, null, true, out _);
        using var read = gate.Enter(null, EncodedStoreCommand.GetMany, true, out _);
        using var read2 = gate.Enter(null, EncodedStoreCommand.GetMany, true, out _);
        using var after = gate.Enter("a", null, true, out _);
        withdrawn.Dispose();
        b.Dispose();
        b.Dispose();
        Assert.IsFalse(exclusive.Granted.Task.IsCompleted);
        a.Dispose();
        Assert.IsTrue(exclusive.Granted.Task.IsCompleted);
        Assert.IsFalse(read.Granted.Task.IsCompleted);
        Assert.IsFalse(after.Granted.Task.IsCompleted);
        exclusive.Dispose();
        Assert.IsTrue(read.Granted.Task.IsCompleted);
        Assert.IsTrue(read2.Granted.Task.IsCompleted);
        read.Dispose();
        Assert.IsFalse(after.Granted.Task.IsCompleted);
        read2.Dispose();
        Assert.IsTrue(after.Granted.Task.IsCompleted);
        Assert.IsFalse(withdrawn.Granted.Task.IsCompleted);
    }
}
