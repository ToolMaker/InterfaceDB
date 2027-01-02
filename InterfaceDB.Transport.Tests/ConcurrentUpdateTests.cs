// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    private sealed class UpdateJournal(IEncodedEnvelopeStore store) : IEncodedEnvelopeStore, IExactBatchJournal
    {
        public bool SupportsCommitCursors => true;
        public EncodedStoreCapabilities Capabilities => store.Capabilities;
        internal readonly ConcurrentQueue<EncodedMutation[]> Attempts = new();
        internal Func<CancellationToken, Task>? BeforeCommit { get; set; }
        internal Func<EncodedStoreRequest, CancellationToken, Task>? BeforeRead { get; set; }
        internal bool LoseAcknowledgement { get; set; }

        public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken token = default)
        {
            if (request.Command == EncodedStoreCommand.ApplyBatch)
            {
                Attempts.Enqueue(request.Mutations!);
                if (BeforeCommit is { } pause) await pause(token);
            }
            if (!request.IsMutation && BeforeRead is { } observe) await observe(request, token);
            var result = await store.ExecuteAsync(request, token);
            if (request.Command == EncodedStoreCommand.ApplyBatch && LoseAcknowledgement)
                throw new IOException("Injected failure after commit.");
            return result;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static TcpStoreHostOptions SharedHost(Fixture fixture, IEncodedEnvelopeStore journal, int width = 8,
        TcpSearchOptions? search = null)
        => fixture.Host() with
        {
            AllowConnectionLogin = true, DefaultAccessPolicy = null,
            MaximumRepositoryLeaseWait = TimeSpan.FromSeconds(1),
            MaximumInlineReadWait = TimeSpan.FromSeconds(1),
            Stores = [new TcpStoreRegistration("people", TcpRepositoryTests.Manifest(), journal)
                { MaximumConcurrentUpdates = width }
                .WithServerSearch(new TcpRepositoryTests.PersonConfig(),
                    new BinaryObjectSerializer<IRemotePerson>(runtimeTypeAllowlist: new(typeof(RemotePerson))), search)]
        };

    private static TcpRepository<IRemotePerson> OpenUpdating(TcpStoreClientOptions client, bool enabled = true)
        => new(new()
        {
            Connection = client with { UseConnectionLogin = true, UseDiscoveryLogin = true, UseInlineReads = true },
            Contract = new TcpRepositoryTests.PersonConfig(), RuntimeTypes = new(typeof(RemotePerson)),
            UseConcurrentUpdates = enabled, BatchMutationReads = true, UseBatchCommitCursors = true
        });

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    [DoNotParallelize]
    public async Task SharedSearch_PhaseTraceSeparatesPayloadAndAssemblyWithoutRowData(bool committed)
    {
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        IEncodedEnvelopeStore journal = committed ? fixture.Data : new UpdateJournal(fixture.Data);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, journal));
        await using var db = OpenUpdating(fixture.Client(host, "admin") with { Limits = new() { MaximumPageItems = 2 } });
        await db.SaveManyAsync(Enumerable.Range(0, 5).Select(i => new RemotePerson { Name = "row-" + i, Score = i }));
        await db.InitializeAsync();
        using var listener = new PhaseListener();
        var result = await db.SearchManyAsync(row => row.Score >= 0).ToListAsync();
        Assert.HasCount(5, result);
        var events = listener.Events.ToArray();
        Assert.HasCount(1, events.Where(e => e.EventName == "SearchIndex").ToArray());
        var pages = events.Where(e => e.EventName == "SearchPage").ToArray();
        Assert.HasCount(3, pages);
        Assert.IsFalse(events.Any(e => e.EventName == "JournalGate"),
            "Committed searches must not take the writer gate.");
        Assert.AreEqual(!committed, events.Any(e => e.EventName == "SearchDrain"));
        var expectedPath = committed ? 1L : 2L;
        Assert.IsTrue(events.Any(e => e.EventName == "HostAdmission" && (long)e.Payload![0]! == expectedPath));
        Assert.IsTrue(events.Any(e => e.EventName == "RepositoryAdmission"));
        foreach (var entry in events)
        {
            int fields = entry.EventName switch
            {
                "SearchIndex" or "SearchIndexWait" or "SearchDrain" or "JournalGate" or "UpdatePreparation" or "RepositoryAdmission" => 1,
                "SearchPage" or "HistoryRead" or "HistoryCommit" or "UpdateQueue" or "UpdateDispatch" => 2,
                "FrameWrite" or "FrameSend" or "ReplyWait" or "HostAdmission" or "HistorySelection" => 3,
                "FrameRead" => 7,
                "FrameBodyRead" => 4,
                _ => throw new AssertFailedException($"Unexpected trace event {entry.EventName}.")
            };
            Assert.AreEqual(fields, entry.Payload!.Count);
            Assert.IsTrue(entry.Payload.All(x => x is long and >= 0));
        }
        CollectionAssert.AreEqual(new[] { "payloadTicks", "assemblyTicks" }, pages[0].PayloadNames!.ToArray());
        Assert.IsTrue(pages.Any(e => (long)e.Payload![0]! > 0));
    }

    internal sealed class PhaseListener : EventListener
    {
        internal readonly ConcurrentQueue<EventWrittenEventArgs> Events = new();
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "InterfaceDB-Transport-Phases") EnableEvents(source, EventLevel.Verbose);
        }
        protected override void OnEventWritten(EventWrittenEventArgs eventData) => Events.Enqueue(eventData);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SharedPoint_SplitsOnlyTheOriginalPairOnExplicitSizeRejection(bool revoke)
    {
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var journal = new UpdateJournal(fixture.Data);
        var config = SharedHost(fixture, journal);
        bool allowed = true;
        await using var host = await TcpStoreHost.StartAsync(config with
        {
            AuthorizeIdentity = (user, alias, required) => config.AuthorizeIdentity!(user, alias, required)
                && (required != EncodedStoreCapabilities.GetMany || Volatile.Read(ref allowed))
        });
        await using var db = OpenUpdating(fixture.Client(host, "admin"));
        var saved = await db.SaveAsync(new RemotePerson { Name = "original", Score = 5 });
        var id = saved.Envelope!.EnvelopeCacheKey;
        Assert.IsNotNull(await db.SearchFirstAsync(p => p.Score == 5));
        var requested = new ConcurrentQueue<string[]>();
        journal.BeforeRead = (request, _) =>
        {
            if (request.Command == EncodedStoreCommand.GetMany)
            {
                requested.Enqueue(request.Keys!);
                if (request.Keys!.Length == 2)
                    throw new RemoteStoreException(RemoteErrorCode.LimitExceeded, "Force a smaller response.");
                if (revoke) Volatile.Write(ref allowed, false);
            }
            return Task.CompletedTask;
        };
        if (revoke)
        {
            var denial = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await db.GetByRecordIdAsync(id));
            Assert.AreEqual(RemoteErrorCode.Unauthorized, denial.Code);
        }
        else
        {
            var result = await db.GetByRecordIdAsync(id);
            Assert.AreEqual("original", result!.Name);
            Assert.AreEqual(saved.Envelope.RevisionTimestampUtcMicroseconds, result.Envelope!.RevisionTimestampUtcMicroseconds);
        }
        var keys = requested.ToArray();
        Assert.HasCount(revoke ? 2 : 3, keys);
        CollectionAssert.AreEqual(new[] { RepositoryRevisionStore.ClockKey, id }, keys[0]);
        CollectionAssert.AreEqual(new[] { RepositoryRevisionStore.ClockKey }, keys[1]);
        if (!revoke) CollectionAssert.AreEqual(new[] { id }, keys[2]);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public async Task SharedPoint_SplitLeaseRejectsSkippedChangedOrRepeatedKeys(int completed)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var journal = new UpdateJournal(fixture.Data);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, journal));
        var pair = new EncodedStoreRequest { Command = EncodedStoreCommand.GetMany, Keys = [RepositoryRevisionStore.ClockKey, "item"] };
        var options = fixture.Client(host, "admin") with
        {
            UseConnectionLogin = true, UseInlineReads = true, NegotiateKeyedReads = true,
            PrepareInlineRead = (_, _) => pair
        };
        using var sessions = new TcpRepositorySessions();
        await using (var login = await sessions.OpenAsync(options, ct))
        {
            options = options with { ExpectedAccountIdentity = login.AccountIdentity, ExpectedScopeIdentity = login.ScopeIdentity };
            await login.CompleteAsync(ct);
        }
        var calls = 0;
        journal.BeforeRead = (r, _) =>
        {
            if (r.Command == EncodedStoreCommand.GetMany && Interlocked.Increment(ref calls) == 1)
                throw new RemoteStoreException(RemoteErrorCode.LimitExceeded, "Split the pair.");
            return Task.CompletedTask;
        };
        await using var session = await sessions.OpenAsync(options, ct);
        Assert.IsNotNull(session.AttachedRead);
        var size = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await session.ExecuteAsync(pair, ct));
        Assert.AreEqual(RemoteErrorCode.LimitExceeded, size.Code);
        for (int i = 0; i < completed; i++)
            await session.ExecuteAsync(pair with { Keys = [pair.Keys![i]] }, ct);
        await Assert.ThrowsAsync<IOException>(async () => await session.ExecuteAsync(
            pair with { Keys = [completed == 1 ? "different" : "item"] }, ct));
        Assert.AreEqual(1 + completed, Volatile.Read(ref calls));
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(true, false, false)]
    [DataRow(false, false, true)]
    [DataRow(false, true, false)]
    public async Task SharedSearch_PointAndSearchOverlapUntilContinuationOrDecline(bool paged, bool decline, bool byteLimit)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var journal = new UpdateJournal(fixture.Data);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, journal,
            search: decline ? new TcpSearchOptions { MaximumRecords = 1 } : null));
        var client = fixture.Client(host, "admin");
        var events = new InlineObservation();
        await using var point = OpenUpdating(client);
        await using var query = OpenUpdating(client with
        {
            // Stay at the minimum inline frame size while requiring several pages.
            Limits = byteLimit ? new() { MaximumFrameBytes = 32768, MaximumPayloadBytes = 16384 }
                : new() { MaximumPageItems = paged ? 2 : 64 }, Telemetry = events
        });
        await using var writer = OpenUpdating(client);
        var rows = await writer.SaveManyAsync(Enumerable.Range(0, 5)
            .Select(i => new RemotePerson { Name = byteLimit ? new string((char)('a' + i), 11000) : "row-" + i, Score = i }), ct);
        var id = rows[0].Envelope!.EnvelopeCacheKey;
        Assert.AreEqual(0, (await point.GetByRecordIdAsync(id, ct))!.Score);
        await query.InitializeAsync(ct);

        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var searchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        journal.BeforeRead = async (request, token) =>
        {
            if (request.Keys is [RepositoryRevisionStore.ClockKey, var key] && key == id)
            {
                blocked.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            else if (blocked.Task.IsCompleted) searchStarted.TrySetResult();
        };
        var previous = events.Released;
        var requests = events.Requests;
        var hit = point.GetByRecordIdAsync(id, ct).AsTask();
        await blocked.Task.WaitAsync(ct);
        var search = query.SearchManyAsync(p => p.Score >= 0, ct).ToListAsync(ct).AsTask();
        try
        {
            while (!searchStarted.Task.IsCompleted && !search.IsCompleted
                && host.WaitingInlineReads == 0 && host.WaitingRepositoryLeases == 0)
                await Task.Delay(1, ct);
            Assert.IsTrue(searchStarted.Task.IsCompleted, "The search must enter while the point owns a reader slot.");
            if (!paged && !decline && !byteLimit) await search.WaitAsync(ct);
        }
        finally { release.TrySetResult(); }
        Assert.AreEqual(0, (await hit)!.Score);
        var results = await search;
        CollectionAssert.AreEquivalent(rows.Select(r => r.Name).ToArray(), results.Select(r => r.Name).ToArray());
        Assert.AreEqual(1, events.Attached);
        Assert.AreEqual(previous + 1, events.Released);
        if (paged || byteLimit || decline) Assert.IsGreaterThan(requests + 1, events.Requests);
        Assert.AreEqual(0, host.WaitingInlineReads);
        rows[0].Score = -1;
        await writer.SaveAsync(rows[0], ct);
        Assert.AreEqual(-1, (await query.GetByRecordIdAsync(id, ct))!.Score);
        Assert.HasCount(4, await query.SearchManyAsync(p => p.Score >= 0, ct).ToListAsync(ct));
    }

    // Queue two authenticated, otherwise independent clients behind an ordinary
    // lease so the schedule never depends on thread start times or disk speed.
    private static async Task<(Task<IRemotePerson> First, Task<IRemotePerson> Second)> QueuePairAsync(
        TcpStoreHost host, TcpStoreClientOptions client, TcpRepository<IRemotePerson> first,
        TcpRepository<IRemotePerson> second, IRemotePerson left, IRemotePerson right, CancellationToken token,
        CancellationToken? firstToken = null)
    {
        using var holder = new TcpRepositorySessions();
        await using var owner = await holder.OpenAsync(client, token);
        var a = first.SaveAsync(left, firstToken ?? token).AsTask();
        while (host.WaitingRepositoryLeases < 1 && !a.IsCompleted) await Task.Delay(1, token);
        Assert.AreEqual(1, host.WaitingRepositoryLeases);
        var b = second.SaveAsync(right, token).AsTask();
        while (host.WaitingRepositoryLeases < 2 && !b.IsCompleted) await Task.Delay(1, token);
        Assert.AreEqual(2, host.WaitingRepositoryLeases);
        await owner.CompleteAsync(token);
        return (a, b);
    }

    [TestMethod]
    [DataRow(true, true, false)]
    [DataRow(true, true, true)]
    [DataRow(false, true, false)]
    [DataRow(true, false, false)]
    public Task ConcurrentUpdates_OnlyDistinctNegotiatedReplacementsShareOneDurableCommit(
        bool enabled, bool bothClients, bool sameKey)
        => CheckGroupedReplacements(enabled, bothClients, sameKey, early: false);

    [TestMethod]
    public Task WriteOptions_ConcurrentUpdatesShareOneEarlyCommit()
        => CheckGroupedReplacements(enabled: true, bothClients: true, sameKey: false, early: true);

    private async Task CheckGroupedReplacements(bool enabled, bool bothClients, bool sameKey, bool early)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        await using var deferred = early
            ? await SegmentCoreEncodedEnvelopeStore.OpenWithWriteOptionsAsync(
                Path.Combine(_root, "early"), new(Acknowledgement: WriteAcknowledgement.AfterWrite))
            : null;
        var data = deferred ?? fixture.Data;
        var journal = new UpdateJournal(data);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, journal, enabled ? 8 : 1));
        var client = fixture.Client(host, "admin");
        if (early) client = client with { RequiredCapabilities = EncodedStoreCapabilities.AllAfterWrite };
        await using var a = OpenUpdating(client);
        await using var b = OpenUpdating(client, bothClients);
        await using var observer = OpenUpdating(client);
        var left = await a.SaveAsync(new RemotePerson { Name = "before-a", Score = 1 }, ct);
        var other = await b.SaveAsync(new RemotePerson { Name = "before-b", Score = 2 }, ct);
        var key = left.Envelope!.EnvelopeCacheKey;
        var keyB = other.Envelope!.EnvelopeCacheKey;
        var right = sameKey ? (await b.GetByRecordIdAsync(key, ct))! : other;
        Assert.IsNull(await observer.SearchFirstAsync(person => person.Score > 5, ct));
        Assert.AreEqual("before-a", (await observer.GetByRecordIdAsync(key, ct))!.Name);
        var prior = await data.GetAsync(key, ct);
        left.Name = "new-a";
        left.Score = 11;
        right.Name = "new-b";
        right.Score = 12;
        journal.Attempts.Clear();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        journal.BeforeCommit = async token =>
        {
            entered.TrySetResult();
            await finish.Task.WaitAsync(token);
        };
        var (first, second) = await QueuePairAsync(host, client, a, b, left, right, ct);
        Task<IRemotePerson?> reading;
        try
        {
            await Task.WhenAny(entered.Task, first, second).WaitAsync(ct);
            if (first.IsFaulted) await first;
            if (second.IsFaulted) await second;
            Assert.IsTrue(entered.Task.IsCompleted);
            Assert.IsFalse(first.IsCompleted);
            Assert.IsFalse(second.IsCompleted);
            CollectionAssert.AreEqual(prior, await data.GetAsync(key, ct));
            reading = observer.GetByRecordIdAsync(key, ct).AsTask();
            while (host.WaitingInlineReads == 0 && !reading.IsCompleted) await Task.Delay(1, ct);
            Assert.IsFalse(reading.IsCompleted);
            Assert.AreEqual(1, host.WaitingInlineReads);
        }
        finally { finish.TrySetResult(); }
        var committed = await first;
        Assert.AreEqual("new-a", (await reading)!.Name);
        var max = committed.Envelope!.RevisionTimestampUtcMicroseconds;
        if (sameKey)
        {
            await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(async () => await second);
            Assert.AreEqual("before-b", (await observer.GetByRecordIdAsync(keyB, ct))!.Name);
        }
        else
        {
            var updated = await second;
            Assert.AreNotEqual(max, updated.Envelope!.RevisionTimestampUtcMicroseconds);
            max = Math.Max(max, updated.Envelope.RevisionTimestampUtcMicroseconds);
            Assert.AreEqual("new-b", (await observer.GetByRecordIdAsync(keyB, ct))!.Name);
            Assert.AreEqual(keyB, (await observer.SearchFirstAsync(person => person.Score == 12, ct))!.Envelope!.EnvelopeCacheKey);
        }
        Assert.AreEqual(key, (await observer.SearchFirstAsync(person => person.Score == 11, ct))!.Envelope!.EnvelopeCacheKey);
        Assert.AreEqual(max, RepositoryRevisionStore.DecodeClock((await data.GetAsync(RepositoryRevisionStore.ClockKey, ct))!));
        bool grouped = enabled && bothClients && !sameKey;
        Assert.HasCount(grouped || sameKey ? 1 : 2, journal.Attempts);
        foreach (var batch in journal.Attempts)
        {
            Assert.HasCount(grouped ? 3 : 2, batch);
            Assert.AreEqual(RepositoryRevisionStore.ClockKey, batch[^1].Key);
        }
        Assert.AreEqual(0, host.WaitingRepositoryLeases);
        Assert.AreEqual(0, host.WaitingInlineReads);
    }

    [TestMethod]
    [DataRow("lost-ack")]
    [DataRow("capacity")]
    [DataRow("stale-peer")]
    public async Task ConcurrentUpdates_DistinguishRejectionsFromUnknownOutcomes(string scenario)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var journal = new UpdateJournal(fixture.Data);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, journal));
        var client = fixture.Client(host, "admin");
        await using var a = OpenUpdating(client);
        await using var b = OpenUpdating(client);
        await using var observer = OpenUpdating(client);
        var left = await a.SaveAsync(new RemotePerson { Name = "before-a" }, ct);
        var right = await b.SaveAsync(new RemotePerson { Name = "before-b" }, ct);
        var key = left.Envelope!.EnvelopeCacheKey;
        var keyB = right.Envelope!.EnvelopeCacheKey;
        if (scenario == "stale-peer")
        {
            var newer = (await observer.GetByRecordIdAsync(keyB, ct))!;
            newer.Name = "other";
            await observer.SaveAsync(newer, ct);
        }
        left.Name = "new-a";
        right.Name = "new-b";
        journal.Attempts.Clear();
        journal.LoseAcknowledgement = scenario == "lost-ack";
        journal.BeforeCommit = _ => journal.Attempts.Count == 1 && scenario == "capacity"
            ? throw new EncodedStoreRequestRejectedException(RemoteErrorCode.LimitExceeded, "Rejected before storage.")
            : Task.CompletedTask;
        var (first, second) = await QueuePairAsync(host, client, a, b, left, right, ct);
        if (scenario == "lost-ack")
        {
            await Assert.ThrowsExactlyAsync<RemoteRepositoryCommitOutcomeUnknownException>(async () => await first);
            await Assert.ThrowsExactlyAsync<RemoteRepositoryCommitOutcomeUnknownException>(async () => await second);
            Assert.HasCount(1, journal.Attempts);
            Assert.HasCount(3, journal.Attempts.Single());
        }
        else if (scenario == "capacity")
        {
            await Task.WhenAll(first, second);
            CollectionAssert.AreEqual(new[] { 3, 2, 2 }, journal.Attempts.Select(t => t.Length).ToArray());
        }
        else
        {
            await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(async () => await second);
            await first;
            Assert.HasCount(2, journal.Attempts.Single());
        }
        journal.LoseAcknowledgement = false;
        Assert.AreEqual("new-a", (await observer.GetByRecordIdAsync(key, ct))!.Name);
        var seen = await observer.GetByRecordIdAsync(keyB, ct);
        Assert.AreEqual(scenario == "stale-peer" ? "other" : "new-b", seen!.Name);
        var clock = RepositoryRevisionStore.DecodeClock((await fixture.Data.GetAsync(RepositoryRevisionStore.ClockKey, ct))!);
        seen.Name = "next";
        Assert.IsTrue((await observer.SaveAsync(seen, ct)).Envelope!.RevisionTimestampUtcMicroseconds > clock);
    }

    [TestMethod]
    public async Task ConcurrentUpdates_DisconnectedCallerCannotCancelAPeerOrPermitAnEarlyRead()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var journal = new UpdateJournal(fixture.Data);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, journal));
        var client = fixture.Client(host, "admin");
        await using var a = OpenUpdating(client);
        await using var b = OpenUpdating(client);
        await using var observer = OpenUpdating(client);
        var left = await a.SaveAsync(new RemotePerson { Name = "first" }, ct);
        var right = await b.SaveAsync(new RemotePerson { Name = "second" }, ct);
        var key = left.Envelope!.EnvelopeCacheKey;
        Assert.AreEqual("first", (await observer.GetByRecordIdAsync(key, ct))!.Name);
        left.Name = "saved first";
        right.Name = "saved second";
        journal.Attempts.Clear();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        journal.BeforeCommit = async token =>
        {
            entered.TrySetResult();
            await complete.Task.WaitAsync(token);
        };
        var (first, second) = await QueuePairAsync(host, client, a, b, left, right, ct, disconnect.Token);
        Task<IRemotePerson?> read;
        try
        {
            await entered.Task.WaitAsync(ct);
            Assert.HasCount(3, journal.Attempts.Single());
            await disconnect.CancelAsync();
            await Assert.ThrowsExactlyAsync<RemoteRepositoryCommitOutcomeUnknownException>(async () => await first);
            read = observer.GetByRecordIdAsync(key, ct).AsTask();
            while (host.WaitingInlineReads == 0 && !read.IsCompleted) await Task.Delay(1, ct);
            Assert.IsFalse(read.IsCompleted);
            Assert.IsFalse(second.IsCompleted);
        }
        finally { complete.TrySetResult(); }
        Assert.AreEqual("saved second", (await second).Name);
        Assert.AreEqual("saved first", (await read)!.Name);
        Assert.HasCount(1, journal.Attempts);
        Assert.AreEqual(0, host.WaitingInlineReads);
    }

    [TestMethod]
    public async Task ConcurrentUpdates_RequireAnExplicitSharedExactJournalAndBoundedWidth()
    {
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var setup = SharedHost(fixture, fixture.Data);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await TcpStoreHost.StartAsync(setup with { DefaultAccessPolicy = new SubjectDataAccessPolicy() }));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await TcpStoreHost.StartAsync(SharedHost(fixture, new MonitoredStore(fixture.Data))));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await TcpStoreHost.StartAsync(setup with { AllowConnectionLogin = false,
                MaximumRepositoryLeaseWait = default, MaximumInlineReadWait = default }));
        foreach (int width in new[] { 0, 17 })
            await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () =>
                await TcpStoreHost.StartAsync(SharedHost(fixture, fixture.Data, width)));
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task Pipeline_MultipleChangesIncludingTheTargetShareOneReadWithoutSkippingConflicts(bool split, bool stale)
    {
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var journal = new UpdateJournal(fixture.Data);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, journal));
        var options = fixture.Client(host, "admin");
        await using var db = OpenUpdating(options);
        await using var peer = OpenUpdating(options);
        var rows = await db.SaveManyAsync(Enumerable.Range(0, 10)
            .Select(n => new RemotePerson { Name = "row-" + n, Score = n }));
        await db.InitializeAsync();
        // Advance the writer's change cursor with a real edit before peer commits.
        rows[0].Score = 100;
        var mine = await db.SaveAsync(rows[0]);
        var key = mine.Envelope!.EnvelopeCacheKey;
        rows[1].Score = 101;
        rows[2].Score = 102;
        await peer.SaveManyAsync([rows[1], rows[2]]);
        Assert.IsTrue(await peer.DeleteAsync(rows[3]));
        if (stale)
        {
            var newer = await peer.GetByRecordIdAsync(key);
            newer!.Score = 300;
            await peer.SaveAsync(newer);
        }
        var requests = new ConcurrentQueue<string[]>();
        journal.Attempts.Clear();
        journal.BeforeRead = (read, _) =>
        {
            if (read.Command == EncodedStoreCommand.GetMany)
            {
                requests.Enqueue(read.Keys!);
                if (split && read.Keys!.Length > 2)
                    throw new RemoteStoreException(RemoteErrorCode.LimitExceeded, "Split this read.");
            }
            return Task.CompletedTask;
        };

        using var trace = new PhaseListener();
        mine.Score = 200;
        if (stale)
            await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(async () => await db.SaveAsync(mine));
        else Assert.AreEqual(200, (await db.SaveAsync(mine)).Score);
        journal.BeforeRead = null;
        Assert.AreEqual(stale ? 0 : 1, journal.Attempts.Count);
        var waits = trace.Events.Where(e => e.EventName == "ReplyWait")
            .Select(e => ((long)e.Payload![0]!, (long)e.Payload[1]!)).ToArray();
        Assert.IsTrue(requests.TryPeek(out var first));
        Assert.AreEqual(RepositoryRevisionStore.ClockKey, first[0]);
        Assert.AreEqual(key, first[^1]);
        CollectionAssert.AreEquivalent(rows.Take(4).Select(r => r.Envelope!.EnvelopeCacheKey).ToArray(), first[1..]);
        Assert.AreEqual(split, requests.Count > 1);
        Assert.AreEqual(1, waits.Count(w => w == ((long)EncodedStoreCommand.ReserveRevisions, 0L)));
        Assert.IsFalse(waits.Any(w => w.Item1 == (long)EncodedStoreCommand.Get));

        var scores = (await db.QueryManyAsync(_ => true).ToListAsync()).Select(p => p.Score).ToArray();
        CollectionAssert.AreEquivalent(new[] { stale ? 300 : 200, 101, 102, 4, 5, 6, 7, 8, 9 }, scores);
    }
}
