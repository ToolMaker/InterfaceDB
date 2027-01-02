// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    private sealed record IndexedScore(int Score);

    private sealed class Scores : ITcpQueryValidator<IndexedScore>
    {
        public ServerSearch<IndexedScore> Read(ReadOnlyMemory<byte> payload)
            => new(payload.Span[0] switch
            {
                0 => item => item.Score >= 0,
                1 => item => item.Score >= 1,
                3 => item => item.Score >= 1 && item.Score % 2 == 0,
                _ => item => item.Score <= 39
            }, false, new(100, 100_000, 1024), null, null);
    }

    private sealed class PausedHistory(IEncodedEnvelopeStore view) : IEncodedEnvelopeStore
    {
        internal TaskCompletionSource Observed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Scans;
        public EncodedStoreCapabilities Capabilities => view.Capabilities;
        public ValueTask DisposeAsync() => view.DisposeAsync();

        public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken token = default)
        {
            if (request.Command == EncodedStoreCommand.Enumerate) Interlocked.Increment(ref Scans);
            var reply = await view.ExecuteAsync(request, token);
            if (request.Command == EncodedStoreCommand.Changes)
            {
                Observed.TrySetResult();
                await Resume.Task.WaitAsync(token);
            }
            return reply;
        }
    }

    [TestMethod]
    public async Task PublishedSearch_OverlappingRefreshKeepsBothVersionsWithoutASecondScan()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        await using var store = await OpenReadProviderAsync("Titan");
        var snapshots = (ICommittedReadSource)store;
        var limits = new TransportLimits();
        var seed = Enumerable.Range(0, 41).Select(i => new EncodedMutation($"k{i:D2}", [1, (byte)i])).ToList();
        seed.Add(new(RepositoryRevisionStore.ClockKey, RepositoryRevisionStore.EncodeClock(1)));
        await store.ApplyBatchAsync(seed.ToArray(), token);
        int decoded = 0;
        await using var executor = new TcpQueryExecutor<IndexedScore>(new Scores(), (_, bytes) =>
        {
            Interlocked.Increment(ref decoded);
            return new(new(bytes[1]), bytes[0]);
        }, bytes => bytes.Span[0], [new(nameof(IndexedScore.Score), typeof(int), SearchIndexMode.Range,
            static item => ((IndexedScore)item).Score)], new());

        async Task<EncodedRecord[]> Search(IEncodedEnvelopeStore view, byte predicate, CancellationToken ct)
        {
            await using var revisions = new RepositoryRevisionStore(view, TimeProvider.System, limits);
            var session = executor.Open(revisions, null, DataAccessScope.Unrestricted, limits);
            var result = await session.ReadAsync(new()
            {
                Command = EncodedStoreCommand.Search, Payload = [predicate], PageSize = 64
            }, ct);
            return result.Records!;
        }

        await using var first = snapshots.TryOpenCommittedRead()!;
        Assert.HasCount(40, await Search(first, 1, token));
        // Same number of candidates, different keys. Never reuse by count alone.
        var other = await Search(first, 2, token);
        Assert.HasCount(40, other);
        Assert.IsTrue(other.Any(x => x.Key == "k00"));
        Assert.IsFalse(other.Any(x => x.Key == "k40"));
        // The same indexed range can have a different residual predicate.
        var evens = await Search(first, 3, token);
        Assert.HasCount(20, evens);
        Assert.IsTrue(evens.All(row => row.Payload[1] % 2 == 0));
        Assert.AreEqual(41, decoded);

        await using var cancelled = new PausedHistory(snapshots.TryOpenCommittedRead()!);
        using (var request = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var interrupted = Search(cancelled, 1, request.Token);
            await cancelled.Observed.Task.WaitAsync(token);
            request.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => interrupted);
        }

        await using var earlier = new PausedHistory(snapshots.TryOpenCommittedRead()!);
        var pending = Search(earlier, 1, token);
        await earlier.Observed.Task.WaitAsync(token);
        await store.ApplyBatchAsync([new("k01", [2, 1]),
            new(RepositoryRevisionStore.ClockKey, RepositoryRevisionStore.EncodeClock(2))], token);
        await using var later = new PausedHistory(snapshots.TryOpenCommittedRead()!);
        later.Resume.SetResult();
        var updated = Search(later, 1, token);
        try
        {
            await later.Observed.Task.WaitAsync(token);
            // A paused observer must not block a newer publication, even
            // when the older reader can reuse the previous scalar handles.
            Assert.AreEqual((byte)2, (await updated.WaitAsync(token)).Single(x => x.Key == "k01").Payload[0]);
            Assert.IsFalse(pending.IsCompleted);
        }
        finally { earlier.Resume.TrySetResult(); }
        Assert.AreEqual((byte)1, (await pending).Single(x => x.Key == "k01").Payload[0]);
        Assert.AreEqual((byte)2, (await Search(later, 1, token)).Single(x => x.Key == "k01").Payload[0]);
        Assert.AreEqual(0, earlier.Scans + later.Scans);
        Assert.AreEqual(42, decoded);
    }
}
