using Idb.Diagnostics;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Exceptions;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Implementation.Serialization;

namespace Idb.Libraries.Implementation.Repositories.Memory;

/// <summary>One ordered delivery stream per repository. No timers and no work when idle.
/// Only immutable snapshots cross the process-local queue. Each target receives its own graph.</summary>
internal sealed class MemoryDelivery<T>(MemoryRepositoryOptions options, IReadOnlyList<IMemoryBacking<T>> targets,
    IDatabaseTelemetry? telemetry) where T : class, IStoredContract<T>
{
    internal sealed class Work(MemoryChange<T>[] changes, long bytes, NotificationWriteContext.Origin? origin)
    {
        internal MemoryChange<T>[] Changes => changes;
        internal long Bytes => bytes;
        internal NotificationWriteContext.Origin? Origin => origin;

        // Both operations run under _gate. Most changes never have a flush waiter.
        private TaskCompletionSource? _barrier;
        internal Task Barrier => (_barrier ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        internal void Complete() => _barrier?.TrySetResult();
    }
    private readonly object _gate = new();
    private readonly Guid _origin = Guid.NewGuid();
    internal Guid Origin => _origin;
    private readonly Queue<Work> _queue = new();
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
    internal async ValueTask<Work?> AcceptAsync(MemoryChange<T>[] batch, long bytes)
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
            var work = new Work(batch, bytes, NotificationWriteContext.Current);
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
            if (_failure is not null) { work.Complete(); return; }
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
            lock (_gate)
            {
                if (!_queue.TryPeek(out work!)) { _running = false; return; }
            }
            try { await DeliverAsync(work.Changes, work.Origin).ConfigureAwait(false); }
            catch (MemoryPersistenceException)
            {
                lock (_gate)
                {
                    _running = false;
                    foreach (var item in _queue) item.Complete();
                }
                return;
            }
            lock (_gate)
            {
                _queue.Dequeue();
                _pending -= work.Changes.Length;
                _bytes -= work.Bytes;
                if (ReferenceEquals(_tail, work)) _tail = null;
                work.Complete();
            }
        }
    }

    private async ValueTask DeliverAsync(MemoryChange<T>[] batch, NotificationWriteContext.Origin? parent)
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
                    var delivered = await targets[target].ApplyWindowAsync(batch.AsMemory(applied, count)).ConfigureAwait(false);
                    if (delivered < 1 || delivered > count)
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
        Task barrier;
        lock (_gate) barrier = _failure is null && _tail is { } tail ? tail.Barrier : Task.CompletedTask;
        await barrier.WaitAsync(token).ConfigureAwait(false);
        lock (_gate)
        {
            if (_failure is not { } error || (disposing && _reported)) return;
            _reported = true;
            throw error;
        }
    }
}
