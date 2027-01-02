// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;

namespace InterfaceDB.Networking.Tcp;

/// <summary>Serializes incompatible leases. A round holds the scope until every
/// operation has settled, including a durable operation whose reply timed out.
/// No credentials or storage state are transferred to a subsequent round.</summary>
internal sealed class SharedScopeScheduler(int width)
{
    private readonly object _gate = new();
    private readonly LinkedList<Lease> _queue = new();
    private int _active;
    private UpdateRound? _updates;
    private bool _reading;
    private Lease? _search;
    private TaskCompletionSource? _pointsFinished;

    internal sealed class Lease(SharedScopeScheduler owner, string? updateKey, EncodedStoreCommand? attached,
        bool readOnlySearch) : IDisposable
    {
        internal string? Key => updateKey;
        internal bool IsSearch => attached == EncodedStoreCommand.Search;
        internal bool SharedSearch => IsSearch && readOnlySearch;
        internal bool ReadOnly { get; private set; } = attached is EncodedStoreCommand.GetMany or EncodedStoreCommand.Search;
        internal TaskCompletionSource Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal LinkedListNode<Lease>? Waiting { get; set; }
        internal IConcurrentUpdate? Update { get; set; }
        internal bool Released { get; set; }

        // An ordinary continuation could write. Only one such search may enter
        // the round. Explicitly read-only searches instead retain their reader
        // slots through all pages or fallback reads and never attempt an upgrade.
        internal async ValueTask ContinueSearchExclusivelyAsync(CancellationToken token)
        {
            if (SharedSearch) throw new InvalidOperationException("A read-only search cannot upgrade its lease.");
            var waiting = TcpPhaseTrace.Log.Start();
            await owner.FinishPoints(this).WaitAsync(token).ConfigureAwait(false);
            if (waiting != 0) TcpPhaseTrace.Log.SearchDrain(Stopwatch.GetElapsedTime(waiting).Ticks);
            token.ThrowIfCancellationRequested();
            ReadOnly = false;
        }

        public void Dispose() => owner.Release(this);
    }

    internal Lease Enter(string? updateKey, EncodedStoreCommand? attached, bool canWait, out bool waited,
        bool readOnlySearch = false)
    {
        if (attached is not null && (updateKey is not null || attached is not (EncodedStoreCommand.GetMany or EncodedStoreCommand.Search)))
            throw new ArgumentException("An attached read requires a dedicated read lease.", nameof(attached));
        var lease = new Lease(this, updateKey, attached, readOnlySearch);
        lock (_gate)
        {
            waited = _active != 0 && (_queue.Count != 0 || !TryJoin(lease));
            if (waited)
            {
                if (canWait) lease.Waiting = _queue.AddLast(lease);
                else lease.Released = true;
            }
            else if (_active == 0) Start(lease);
        }
        return lease;
    }

    private void Start(Lease first)
    {
        _reading = first.ReadOnly;
        _updates = first.Key is null ? null : new UpdateRound();
        Grant(first);
        // The oldest waiter starts each round. Gather compatible waiters already
        // in line without ever crossing an exclusive operation or waiting to fill.
        if (!_reading && _updates is null) return;
        var node = _queue.First;
        while (node is not null && _active < width)
        {
            var next = node.Next;
            var candidate = node.Value;
            if (!candidate.ReadOnly && candidate.Key is null) break;
            // A read round ends at the first queued writer. Likewise a search
            // retains its place ahead of later writers even when it can share.
            if (_reading && candidate.Key is not null || _updates is not null && candidate.IsSearch) break;
            TryJoin(candidate);
            node = next;
        }
    }

    private bool TryJoin(Lease next)
    {
        if (_active >= width) return false;
        // Only one continuation may request an upgrade. Read-only peers can
        // finish independently, even when several need another page.
        if (_reading && next.ReadOnly && (!next.IsSearch || next.SharedSearch || _search is null)
            || _updates is not null && next.Key is not null)
            return Grant(next);
        return false;
    }

    private Task FinishPoints(Lease search)
    {
        lock (_gate)
        {
            if (search != _search || !_reading) throw new InvalidOperationException("No active shared search.");
            _reading = false; // Seal before inspecting the count. No new readers may join.
            if (_active == 1) return Task.CompletedTask;
            _pointsFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _pointsFinished.Task;
        }
    }

    private bool Grant(Lease lease)
    {
        if (_updates is not null)
        {
            if (_updates.TryJoin(lease.Key!) is not { } update) return false;
            lease.Update = update;
        }
        if (lease.Waiting is { } queued) _queue.Remove(queued);
        lease.Waiting = null;
        if (lease.IsSearch && !lease.SharedSearch) _search = lease;
        _active++;
        lease.Granted.SetResult();
        return true;
    }

    private void Release(Lease lease)
    {
        lock (_gate)
        {
            if (lease.Released) return;
            lease.Released = true;
            if (lease.Waiting is { } queued)
            {
                _queue.Remove(queued);
                lease.Waiting = null;
                return;
            }
            lease.Update?.Dispose();
            if (lease == _search)
            {
                _search = null;
                _pointsFinished?.TrySetCanceled();
                _pointsFinished = null;
            }
            if (--_active != 0)
            {
                if (_active == 1) _pointsFinished?.TrySetResult();
                return;
            }
            _updates = null;
            _reading = false;
            if (_queue.First is { } next) Start(next.Value);
        }
    }
}
