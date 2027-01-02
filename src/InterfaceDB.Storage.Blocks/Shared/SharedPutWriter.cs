// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Records;

/// <summary>
/// One writer per file. Only already waiting, distinct single-key puts can share
/// a commit. Batches and deletes take the same writer semaphore independently.
/// Nothing waits for a timer, and a lone caller performs its own durable write.
/// </summary>
internal sealed class SharedPutWriter(
    SemaphoreSlim writer, int maximumPuts, int maximumBytes,
    Action<Mutation[], CancellationToken> commit)
{
    private readonly SemaphoreSlim _slots = new(Math.Max(16, maximumPuts * 2));
    private readonly Queue<Pending> _waiting = new();
    private bool _draining;

    private sealed class Pending(Mutation change, CancellationToken token)
    {
        internal readonly Mutation Change = change;
        internal readonly CancellationToken Token = token;
        internal readonly TaskCompletionSource Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _claimed;
        internal bool Claim() => Interlocked.Exchange(ref _claimed, 1) == 0;
        internal void CancelIfWaiting()
        {
            if (Claim()) Result.TrySetCanceled(Token);
        }
    }

    internal async ValueTask SaveAsync(Mutation change, CancellationToken token)
    {
        await _slots.WaitAsync(token).ConfigureAwait(false);
        var request = new Pending(change, token);
        using var registration = token.UnsafeRegister(static state => ((Pending)state!).CancelIfWaiting(), request);
        bool start;
        lock (_waiting)
        {
            _waiting.Enqueue(request);
            start = !_draining;
            _draining = true;
        }
        if (start) _ = DrainAsync();
        await request.Result.Task.ConfigureAwait(false);
    }

    private async Task DrainAsync()
    {
        // A queue slot is returned when dequeued, even if the caller cancelled
        // while another flush was blocked. Cancelled entries cannot grow unbounded.
        while (true)
        {
            await writer.WaitAsync().ConfigureAwait(false);
            try
            {
                var group = TakeGroup();
                if (group.Count > 0) Publish(group);
            }
            finally { writer.Release(); }

            lock (_waiting)
            {
                if (_waiting.Count == 0)
                {
                    _draining = false;
                    return;
                }
            }
            // Let the previous leader return to its caller. No ambient UI
            // synchronization context may be required to drain the next wave.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }
    }

    private List<Pending> TakeGroup()
    {
        var group = new List<Pending>();
        var bytes = 4;
        lock (_waiting)
        {
            while (group.Count < maximumPuts && _waiting.TryPeek(out var entry))
            {
                var nextBytes = bytes + entry.Change.StagedBytes;
                if (group.Count > 0 && (nextBytes > maximumBytes ||
                    group.Exists(x => StringComparer.Ordinal.Equals(x.Change.Key, entry.Change.Key)))) break;
                _waiting.Dequeue();
                _slots.Release();
                if (!entry.Claim()) continue;
                group.Add(entry);
                bytes = nextBytes;
            }
        }
        return group;
    }

    private void Publish(List<Pending> group)
    {
        try
        {
            if (group.Count == 1)
            {
                var item = group[0];
                commit([item.Change], item.Token);
            }
            else
            {
                var changes = new Mutation[group.Count];
                var tokens = new CancellationToken[group.Count];
                for (var i = 0; i < group.Count; i++)
                {
                    var item = group[i];
                    changes[i] = item.Change;
                    tokens[i] = item.Token;
                }
                // Group keys are distinct. Keep the pending requests in FIFO order for retries.
                Array.Sort(changes, static (left, right) => string.CompareOrdinal(left.Key, right.Key));
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(tokens);
                commit(changes, stop.Token);
            }
            foreach (var item in group) item.Result.TrySetResult();
        }
        catch (OperationCanceledException) when (group.Exists(x => x.Token.IsCancellationRequested))
        {
            // Both engines guarantee cancellation is possible only before the
            // first byte is submitted. Remove withdrawals and re-plan the rest.
            group.RemoveAll(x =>
            {
                if (!x.Token.IsCancellationRequested) return false;
                x.Result.TrySetCanceled(x.Token);
                return true;
            });
            if (group.Count > 0) Publish(group);
        }
        catch (StorageAdmissionException) when (group.Count > 1)
        {
            // Capacity might admit an update but refuse an insert. Never reject a
            // valid neighbour because of the artificial grouping. Preserve FIFO.
            foreach (var item in group) Publish([item]);
        }
        catch (Exception failure)
        {
            // A submitted write is never retried, including after a failed flush.
            foreach (var item in group) item.Result.TrySetException(failure);
        }
    }
}
