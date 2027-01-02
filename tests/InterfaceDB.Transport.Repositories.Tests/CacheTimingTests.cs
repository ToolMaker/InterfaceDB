// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Globalization;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Resilient;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    // A barrier inside the server makes overlap deterministic. The default CI case tests state and
    // delivery, never an elapsed-time threshold. Set IDB_CACHE_TIMINGS=1 to measure the two paths.
    [TestMethod]
    public async Task LocalFirst_SlowAcknowledgementPreservesBothEditsAndDeliversEachOnce()
    {
        var measure = Environment.GetEnvironmentVariable("IDB_CACHE_TIMINGS") == "1";
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        var delayed = new DelayedCommitReply(store);
        await using var host = await Host(delayed);
        await using var remote = Client(host, "parent-a");
        await using var cache = Cache("local");
        await using var repository = Compose(cache, remote, RepositoryReadPreference.LocalFirst);
        var profile = (IRepositoryReadProfile)repository;
        Assert.AreEqual(RepositoryPlacement.LocalFirst, profile.Placement);
        Assert.IsFalse(profile.SupportsDetachedReads);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        Assert.IsTrue((await repository.SynchronizeAsync(ct)).IsSuccessful);
        IRemotePerson first = await repository.SaveAsync(new RemotePerson { Name = "first", Score = 0 }, ct);
        IRemotePerson second = await repository.SaveAsync(new RemotePerson { Name = "second", Score = 0 }, ct);
        Assert.AreEqual(2, (await repository.SynchronizeAsync(ct)).PeerCommits);
        var samples = new List<(double Free, double Waiting, bool BeforeReply)>();
        for (var i = 1; i <= (measure ? 24 : 1); ++i)
        {
            first.Score = i;
            second.Score = i;
            var start = Stopwatch.GetTimestamp();
            first = await repository.SaveAsync(first, ct);
            var free = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var barrier = delayed.Arm();
            var delivery = repository.SynchronizeAsync(ct).AsTask();
            async Task<(IRemotePerson Entity, double Duration)> TimedSaveAsync()
            {
                var begin = Stopwatch.GetTimestamp();
                var saved = await repository.SaveAsync(second, ct);
                return (saved, Stopwatch.GetElapsedTime(begin).TotalMilliseconds);
            }
            Task<(IRemotePerson Entity, double Duration)> save;
            bool beforeReply;
            try
            {
                await barrier.Committed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                save = TimedSaveAsync();
                if (measure) await Task.Delay(100, ct);
                beforeReply = save.IsCompletedSuccessfully;
            }
            finally { barrier.Release.TrySetResult(); }
            var (next, waiting) = await save;
            second = next;
            Assert.AreEqual(1, (await delivery).PeerCommits);
            Assert.AreEqual(1, (await repository.SynchronizeAsync(ct)).PeerCommits);
            if (measure && i > 4) samples.Add((free, waiting, beforeReply));
        }
        Assert.AreEqual(2 + (measure ? 48 : 2), delayed.Writes);
        Assert.AreEqual(first.Score, (await remote.QuerySingleAsync(p => p.Name == "first", ct)).Score);
        Assert.AreEqual(second.Score, (await remote.QuerySingleAsync(p => p.Name == "second", ct)).Score);
        if (measure)
        {
            Console.WriteLine("sample,free_ms,second_ms,completed_before_release");
            for (int i = 0; i < samples.Count; ++i)
            {
                var row = samples[i];
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{i + 1},{row.Free:F6},{row.Waiting:F6},{row.BeforeReply}"));
            }
        }
    }

    private sealed class CommitBarrier
    {
        public TaskCompletionSource Committed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class DelayedCommitReply(IEncodedEnvelopeStore inner) : IEncodedEnvelopeStore
    {
        private CommitBarrier? _next;
        private int _writes;
        public int Writes => Volatile.Read(ref _writes);
        public EncodedStoreCapabilities Capabilities => inner.Capabilities;
        public CommitBarrier Arm()
        {
            var next = new CommitBarrier();
            Assert.IsNull(Interlocked.CompareExchange(ref _next, next, null));
            return next;
        }

        public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken cancellationToken = default)
        {
            var result = await inner.ExecuteAsync(request, cancellationToken);
            if (request.IsMutation)
            {
                Interlocked.Increment(ref _writes);
                if (Interlocked.Exchange(ref _next, null) is { } barrier)
                {
                    barrier.Committed.TrySetResult();
                    await barrier.Release.Task.WaitAsync(cancellationToken);
                }
            }
            return result;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
