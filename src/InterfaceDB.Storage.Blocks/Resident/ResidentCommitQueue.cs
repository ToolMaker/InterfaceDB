// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Records;

namespace InterfaceDB.Engine.Storage.Resident;

internal sealed class ResidentRequest(Mutation[] mutations, CancellationToken token)
{
    internal Mutation[] Mutations => mutations;
    internal CancellationToken Token => token;
    internal int Bytes { get; } = checked(4 + mutations.Sum(static m => m.StagedBytes));
    internal TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal LinkedListNode<ResidentRequest>? Waiting;
}

// No timer and no permanent worker. The first caller leads a flush. When it
// finishes, only work already waiting, in order, can cross the next barrier.
internal sealed class ResidentCommitQueue(ResidentOptions options, ResidentLimits limits,
    Func<List<ResidentRequest>, ValueTask> commit)
{
    private readonly LinkedList<ResidentRequest> _waiting = [];
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _bytes;
    private bool _active;
    private bool _closing;

    internal int Pending { get { lock (_waiting) return _waiting.Count; } }

    internal async ValueTask<bool> EnqueueAsync(Mutation[] mutations, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = new ResidentRequest(mutations, token);
        bool lead;
        lock (_waiting)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            if (_waiting.Count >= options.MaximumPendingTransactions ||
                request.Bytes > options.MaximumPendingBytes - _bytes)
                throw new ResidentAdmissionException("Resident write queue limit exceeded.");
            request.Waiting = _waiting.AddLast(request);
            _bytes += request.Bytes;
            lead = !_active;
            _active = true;
        }

        // Pending requests can leave immediately. After selection the writer
        // checks cancellation again at the pre-submit boundary of the group.
        using var registration = token.CanBeCanceled
            ? token.Register(() => Cancel(request, token)) : default;
        if (lead) _ = DrainAsync();
        return await request.Completion.Task.ConfigureAwait(false);
    }

    private void Cancel(ResidentRequest item, CancellationToken token)
    {
        lock (_waiting)
        {
            if (item.Waiting is null) return;
            Remove(item);
        }
        item.Completion.TrySetCanceled(token);
    }

    private void Remove(ResidentRequest item)
    {
        _waiting.Remove(item.Waiting!);
        item.Waiting = null;
        _bytes -= item.Bytes;
    }

    private List<ResidentRequest>? Claim()
    {
        lock (_waiting)
        {
            if (_waiting.First is null)
            {
                _active = false;
                if (_closing) _stopped.TrySetResult();
                return null;
            }
            var first = _waiting.First.Value;
            Remove(first);
            List<ResidentRequest> group = [first];
            if (_waiting.Count == 0 || options.MaximumTransactionsPerFlush == 1) return group;
            var room = Math.Min(limits.MaximumBatchRecords, limits.MaximumPutsPerFlush) - first.Mutations.Length;
            var bytes = limits.MaximumBatchBytes - first.Bytes;
            if (room <= 0) return group;
            var keys = new HashSet<string>(first.Mutations.Select(static m => m.Key), StringComparer.Ordinal);
            while (group.Count < options.MaximumTransactionsPerFlush && _waiting.First is { Value: var next })
            {
                // Do not step over an overlapping request or dismantle a batch.
                if (next.Mutations.Length > room || next.Bytes - 4 > bytes ||
                    next.Mutations.Any(m => !keys.Add(m.Key))) break;
                Remove(next);
                group.Add(next);
                room -= next.Mutations.Length;
                bytes -= next.Bytes - 4;
            }
            return group;
        }
    }

    private async Task DrainAsync()
    {
        while (Claim() is { } group)
        {
            try { await commit(group).ConfigureAwait(false); }
            catch (Exception error)
            {
                foreach (var item in group) item.Completion.TrySetException(error);
            }

            // A synchronous device must not make the first caller drain an
            // endless backlog before it can observe its own acknowledgement.
            lock (_waiting)
            {
                if (_waiting.Count == 0)
                {
                    _active = false;
                    if (_closing) _stopped.TrySetResult();
                    return;
                }
            }
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }
    }

    internal Task StopAsync()
    {
        lock (_waiting)
        {
            _closing = true;
            if (!_active) _stopped.TrySetResult();
            return _stopped.Task;
        }
    }
}
