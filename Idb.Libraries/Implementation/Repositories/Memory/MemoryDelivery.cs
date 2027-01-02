// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;

namespace InterfaceDB.Repositories.Adapters.Memory;

/// <summary>One ordered delivery stream per repository. No timers and no work when idle.
/// Only immutable snapshots cross the process-local queue. Each target receives its own graph.</summary>
internal sealed class MemoryDelivery<T>(MemoryRepositoryOptions options, IReadOnlyList<IMemoryBacking<T>> targets,
    IDatabaseTelemetry? telemetry) where T : class, IStoredContract<T>
{
    internal sealed class Work(MemoryChange<T>[] changes, long bytes, NotificationWriteContext.Origin? origin, bool standalone)
    {
        internal MemoryChange<T>[] Changes => changes;
        internal long Bytes => bytes;
        internal NotificationWriteContext.Origin? Origin => origin;

        internal bool CanGroup => standalone && changes.Length == 1 && changes[0].IsOrdinarySave;

        // Accessed under _gate. A flush fences the group, even if a waiter cancels.
        private TaskCompletionSource<MemoryPersistenceException?>? _barrier;
        internal bool HasWaiter => _barrier is not null;
        internal Task<MemoryPersistenceException?> Barrier =>
            (_barrier ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        internal void Complete(MemoryPersistenceException? error = null) => _barrier?.TrySetResult(error);
    }
    private readonly object _gate = new();
    private readonly Guid _origin = Guid.NewGuid();
    internal Guid Origin => _origin;
    private readonly Queue<Work> _queue = new();
    private readonly SaveWindow? _window = SaveWindow.Create(options, targets);
    private int _pending;
    private long _bytes;
    private Work? _tail;
    private MemoryPersistenceException? _failure;
    private bool _reported;
    private bool _running;

    internal (int Count, long Bytes, bool Faulted) State
    {
        get { lock (_gate) return (_pending, _bytes, _failure is not null); }
    }

    internal void Guard()
    {
        if (NotificationWriteContext.Current?.Contains(_origin) == true)
            throw new InvalidOperationException("A storage callback cannot feed its own change back into memory.");
        EnvelopeResolverScope.ThrowIfActive();
    }

    internal void Check()
    {
        if (options.Mode == MemoryWriteMode.MemoryOnly) return;
        lock (_gate) if (_failure is { } error) throw error;
    }

    // Admission is serialized by the writer. Reserve the capacity before changing any record.
    internal async ValueTask<Work?> AcceptAsync(MemoryChange<T>[] batch, long bytes, bool standalone = false)
    {
        if (batch.Length == 0 || options.Mode == MemoryWriteMode.MemoryOnly) return null;
        if (options.Mode == MemoryWriteMode.WriteThrough)
        {
            // Once delivery starts cancellation cannot turn an uncertain result into a safe retry.
            await DeliverAsync(batch, NotificationWriteContext.Current).ConfigureAwait(false);
            return null;
        }
        lock (_gate)
        {
            if (_failure is { } error) throw error;
            if (batch.Length > options.MaximumPendingChanges - _pending)
                throw new MemoryRepositoryLimitException(nameof(options.MaximumPendingChanges));
            if (bytes > options.MaximumPendingBytes - _bytes)
                throw new MemoryRepositoryLimitException(nameof(options.MaximumPendingBytes));
            var work = new Work(batch, bytes, NotificationWriteContext.Current, standalone);
            _pending += batch.Length;
            _bytes += bytes;
            _tail = work;
            return work;
        }
    }

    internal void Published(Work? work)
    {
        if (work is null) return;
        lock (_gate)
        {
            _queue.Enqueue(work);
            // A previous delivery could have failed after admission. Keep the accepted
            // snapshot pending and let every waiter observe the same failure.
            if (_failure is not null) { work.Complete(_failure); return; }
            if (_running) return;
            _running = true;
        }
        // Neither a request's security principal nor the writer's mutation locks should flow
        // into background work. Explicitly carry only the notification ancestry.
        ThreadPool.UnsafeQueueUserWorkItem(static owner => { _ = owner.RunAsync(); }, this, preferLocal: false);
    }

    private async Task RunAsync()
    {
        while (true)
        {
            Work work;
            ReadOnlyMemory<MemoryChange<T>> group = default;
            lock (_gate)
            {
                if (!_queue.TryPeek(out work!)) { _running = false; return; }
                if (_window is not null && _queue.Count > 1 && work.CanGroup && !work.HasWaiter)
                    group = _window.Collect(_queue, work);
            }
            try
            {
                await DeliverAsync(group.IsEmpty ? work.Changes : group, work.Origin, !group.IsEmpty).ConfigureAwait(false);
            }
            catch (MemoryPersistenceException error)
            {
                lock (_gate)
                {
                    _running = false;
                    foreach (var item in _queue) item.Complete(error);
                }
                return;
            }
            finally
            {
                if (!group.IsEmpty) _window!.Release(group.Length);
            }
            lock (_gate)
            {
                int completed = group.IsEmpty ? 1 : group.Length;
                for (int i = 0; i < completed; i++)
                {
                    var item = _queue.Dequeue();
                    _pending -= item.Changes.Length;
                    _bytes -= item.Bytes;
                    if (ReferenceEquals(_tail, item)) _tail = null;
                    item.Complete();
                }
            }
        }
    }

    private async ValueTask DeliverAsync(ReadOnlyMemory<MemoryChange<T>> batch,
        NotificationWriteContext.Origin? parent, bool grouped = false)
    {
        using var scope = NotificationWriteContext.Enter(_origin, parent);
        var target = 0;
        var applied = 0;
        try
        {
            for (; target < targets.Count; target++)
                for (applied = 0; applied < batch.Length;)
                {
                    var count = Math.Min(options.MaximumDeliveryBatchSize, batch.Length - applied);
                    var delivered = await targets[target].ApplyWindowAsync(batch.Slice(applied, count)).ConfigureAwait(false);
                    if (delivered < 1 || delivered > count || (grouped && delivered != count))
                        throw new InvalidDataException("Invalid backing delivery count.");
                    applied += delivered;
                }
        }
        catch (Exception cause)
        {
            var error = new MemoryPersistenceException(targets[target].Name, target, applied,
                options.Mode == MemoryWriteMode.WriteBehind, cause);
            lock (_gate)
            {
                _failure = error;
                _reported = options.Mode == MemoryWriteMode.WriteThrough;
            }
            DatabaseTelemetryScope.Start(telemetry, DatabaseComponent.Repository, DatabaseOperation.Publish, log: true).Fail(error);
            throw error;
        }
    }

    internal async ValueTask FlushAsync(bool disposing, CancellationToken token)
    {
        Guard();
        Task<MemoryPersistenceException?>? barrier;
        MemoryPersistenceException? error;
        lock (_gate)
        {
            error = _failure;
            barrier = error is null ? _tail?.Barrier : null;
        }
        // A later work item can fail before this waiter resumes. Only the captured
        // tail determines whether this particular flush succeeded.
        if (barrier is not null) error = await barrier.WaitAsync(token).ConfigureAwait(false);
        if (error is null) return;
        lock (_gate)
        {
            if (disposing && _reported) return;
            _reported = true;
            throw error;
        }
    }

    // Only the single drain worker touches this reusable, bounded scratch space.
    // It holds references to pending changes, never another copy of the snapshots.
    private sealed class SaveWindow(int limit, long byteLimit)
    {
        private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
        private MemoryChange<T>[]? _items;

        internal static SaveWindow? Create(MemoryRepositoryOptions options, IReadOnlyList<IMemoryBacking<T>> targets)
        {
            if (options.Mode != MemoryWriteMode.WriteBehind || options.MaximumCoalescedSaveBytes == 0
                || targets.Count != 1) return null;
            var capacity = targets[0].QueuedSaveLimits;
            int count = Math.Min(options.MaximumDeliveryBatchSize, capacity.Count);
            // Allow headroom for the backing codec, clock and per-record framing.
            // Actual storage admission still checks the final encoded transaction.
            long bytes = Math.Min(options.MaximumCoalescedSaveBytes, capacity.Bytes / 2);
            return count > 1 && bytes > 0 ? new(count, bytes) : null;
        }

        internal ReadOnlyMemory<MemoryChange<T>> Collect(Queue<Work> queue, Work first)
        {
            var count = 0;
            var remaining = byteLimit;
            foreach (var item in queue)
            {
                if (!item.CanGroup || !ReferenceEquals(first.Origin, item.Origin) || item.Bytes > remaining
                    || !_keys.Add(item.Changes[0].Key)) break;
                (_items ??= new MemoryChange<T>[limit])[count++] = item.Changes[0];
                remaining -= item.Bytes;
                if (count == limit || item.HasWaiter) break;
            }
            _keys.Clear();
            if (count > 1) return _items.AsMemory(0, count);
            if (count == 1) _items![0] = null!;
            return default;
        }

        internal void Release(int count) => Array.Clear(_items!, 0, count);
    }
}
