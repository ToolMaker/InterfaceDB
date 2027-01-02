// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Repositories.Envelopes;

namespace InterfaceDB.Repositories.Notifications;

internal enum RepositoryEventKind { Created, Changed, Deleted }
internal sealed class RepositoryEvent<T> where T : class, IStoredContract<T>
{
    internal readonly ICommittedEnvelopeSnapshot<T> Snapshot;
    internal readonly Task Released;
    internal readonly NotificationWriteContext.Origin? Origin;
    internal readonly long ByteLength;
    private readonly Lazy<IReadOnlyList<string>>? _changes;

    internal RepositoryEvent(ICommittedEnvelopeSnapshot<T> snapshot, ICommittedEnvelopeSnapshot<T>? before,
        NotificationComparison<T>? comparison, Task released, NotificationWriteContext.Origin? origin)
    {
        Snapshot = snapshot; Released = released; Origin = origin;
        ByteLength = (long)snapshot.ByteLength + (before?.ByteLength ?? 0);
        if (comparison is not null)
            _changes = new(() =>
            {
                NotificationWriteContext.Comparing.Value = true;
                try
                {
                    return before is IScalarNotificationValues prior && snapshot is IScalarNotificationValues current
                        ? comparison.ScalarChanges(prior.Values, current.Values)
                        : comparison.Changes(before!.Materialize(false), snapshot.Materialize(false));
                }
                finally { NotificationWriteContext.Comparing.Value = false; }
            }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    // Executed once per committed event by a background dispatcher, never by the writer.
    internal IReadOnlyList<string> Changes() => _changes?.Value ?? Array.Empty<string>();
}

internal sealed class RepositoryNotificationSubscription<T> : IRepositorySubscription where T : class, IStoredContract<T>
{
    private readonly object _gate = new();
    private readonly Queue<RepositoryEvent<T>> _queue = new();
    private readonly TaskCompletionSource<RepositorySubscriptionEndReason> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _concurrency;
    private readonly int _capacity;
    private readonly int _byteCapacity;
    private readonly CancellationTokenSource _stop = new();
    private long _queuedBytes;
    private Action<RepositoryNotificationSubscription<T>>? _remove;
    private Func<T, bool>? _filter;
    private Func<T, IReadOnlyList<string>, ValueTask>? _handler;
    private Func<ValueTask<bool>>? _keepAlive;
    private CancellationToken _lifetime;
    private CancellationTokenRegistration _registration;
    private TaskCompletionSource? _idle;
    private bool _running;
    private int _disposed;
    private long _delivered, _filtered;
    private readonly Guid _id = Guid.NewGuid();
    private readonly bool _receiveOwnWrites;
    private readonly int _maximumCausalDepth;
    private readonly IDatabaseTelemetry? _telemetry;

    internal RepositoryNotificationSubscription(RepositoryEventKind kind, Func<T, IReadOnlyList<string>, ValueTask> handler,
        Func<T, bool>? filter, Func<ValueTask<bool>>? keepAlive, RepositoryNotificationOptions options,
        SemaphoreSlim concurrency, Action<RepositoryNotificationSubscription<T>> remove, bool receiveOwnWrites,
        IDatabaseTelemetry? telemetry = null, CancellationToken lifetime = default)
    {
        Kind = kind; _handler = handler; _filter = filter; _keepAlive = keepAlive;
        _capacity = options.QueueCapacity; _byteCapacity = options.MaximumQueuedBytesPerSubscriber;
        _concurrency = concurrency; _remove = remove;
        _receiveOwnWrites = receiveOwnWrites; _maximumCausalDepth = options.MaximumCausalDepth;
        _telemetry = telemetry;
        _lifetime = lifetime;
    }

    internal RepositoryEventKind Kind { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    public Task Ready { get; internal set; } = Task.CompletedTask;
    public Task<RepositorySubscriptionEndReason> Completion => _completion.Task;
    public long DeliveredCount => Interlocked.Read(ref _delivered);
    public long FilteredCount => Interlocked.Read(ref _filtered);

    internal bool Accepts(NotificationWriteContext.Origin? origin)
        => !IsDisposed && (_receiveOwnWrites || origin?.Contains(_id) != true);

    public IDisposable BeginWriteScope()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if ((NotificationWriteContext.Current?.Depth ?? 0) >= _maximumCausalDepth)
            throw new InvalidOperationException("Notification write scope depth limit reached.");
        return NotificationWriteContext.Enter(_id, NotificationWriteContext.Current);
    }

    internal void RegisterCancellation()
    {
        // Stop may have detached this subscription since the owner published it.
        CancellationToken lifetime;
        lock (_gate) lifetime = _lifetime;
        if (!lifetime.CanBeCanceled) return;
        var registration = lifetime.UnsafeRegister(static state =>
            ((RepositoryNotificationSubscription<T>)state!).Stop(RepositorySubscriptionEndReason.Cancelled), this);
        lock (_gate)
        {
            if (!IsDisposed) { _registration = registration; return; }
        }
        registration.Unregister();
    }

    internal void Enqueue(RepositoryEvent<T> item)
    {
        var start = false;
        lock (_gate)
        {
            if (!Accepts(item.Origin)) return;
            if (_queue.Count < _capacity && _queuedBytes + item.ByteLength <= _byteCapacity)
            {
                _queue.Enqueue(item);
                _queuedBytes += item.ByteLength;
                if (!_running) { _running = true; start = true; }
            }
            else { Stop(RepositorySubscriptionEndReason.QueueOverflow); return; }
        }
        if (start) _ = Task.Run(DispatchAsync);
    }

    private async Task DispatchAsync()
    {
        while (true)
        {
            RepositoryEvent<T> item;
            Func<T, IReadOnlyList<string>, ValueTask>? handler;
            Func<T, bool>? filter;
            Func<ValueTask<bool>>? keepAlive;
            CancellationToken lifetime = default;
            lock (_gate)
            {
                if (IsDisposed || !_queue.TryDequeue(out item!))
                {
                    _running = false; _idle?.TrySetResult(); _idle = null; return;
                }
                _queuedBytes -= item.ByteLength;
            }
            await item.Released.ConfigureAwait(false);
            if (IsDisposed) continue;
            try { await _concurrency.WaitAsync(_stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { continue; }
            try
            {
                lock (_gate)
                {
                    if (IsDisposed) continue;
                    handler = _handler; filter = _filter; keepAlive = _keepAlive;
                    lifetime = _lifetime;
                }
                NotificationWriteContext.ExecutingSubscription.Value = this;
                // Cancellation can be visible before the token source reaches our callback.
                if (lifetime.IsCancellationRequested)
                { Stop(RepositorySubscriptionEndReason.Cancelled); continue; }
                if ((item.Origin?.Depth ?? 0) >= _maximumCausalDepth)
                { Stop(RepositorySubscriptionEndReason.CausalDepthExceeded); continue; }
                using var originScope = NotificationWriteContext.Enter(_id, item.Origin);
                if (keepAlive is not null && !await keepAlive().ConfigureAwait(false))
                { Stop(RepositorySubscriptionEndReason.KeepAliveExpired); continue; }
                if (IsDisposed) continue;
                IReadOnlyList<string> changes;
                T entity;
                try
                {
                    changes = item.Changes();
                    if (Kind == RepositoryEventKind.Changed && changes.Count == 0) continue;
                    entity = item.Snapshot.Materialize(attachEnvelope: Kind != RepositoryEventKind.Deleted);
                }
                catch (Exception exception) { Report(exception); Stop(RepositorySubscriptionEndReason.ObservationFailed); continue; }
                if (filter is not null && !filter(entity)) { Interlocked.Increment(ref _filtered); continue; }
                if (IsDisposed) continue;
                if (lifetime.IsCancellationRequested)
                { Stop(RepositorySubscriptionEndReason.Cancelled); continue; }
                await handler!(entity, changes).ConfigureAwait(false);
                Interlocked.Increment(ref _delivered);
            }
            catch (OperationCanceledException error) when (lifetime.IsCancellationRequested && error.CancellationToken == lifetime)
            { Stop(RepositorySubscriptionEndReason.Cancelled); }
            catch (Exception exception) { Report(exception); Stop(RepositorySubscriptionEndReason.CallbackFailed); }
            finally { NotificationWriteContext.ExecutingSubscription.Value = null; _concurrency.Release(); }
        }
    }

    private void Report(Exception exception)
        => DatabaseTelemetryScope.Start(_telemetry, DatabaseComponent.Repository, DatabaseOperation.Publish, log: true).Fail(exception);

    public ValueTask WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        if (NotificationWriteContext.ExecutingSubscription.Value is not null)
            throw new InvalidOperationException("Do not drain notification mailboxes from a callback; that can deadlock callback scheduling.");
        lock (_gate)
        {
            if (!_running) return ValueTask.CompletedTask;
            _idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new(_idle.Task.WaitAsync(cancellationToken));
        }
    }

    public void Dispose() => Stop(RepositorySubscriptionEndReason.Disposed);

    internal void Stop(RepositorySubscriptionEndReason reason)
    {
        Action<RepositoryNotificationSubscription<T>>? remove;
        CancellationTokenRegistration registration;
        lock (_gate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _queue.Clear(); _queuedBytes = 0; _handler = null; _filter = null; _keepAlive = null;
            remove = _remove; _remove = null; registration = _registration; _registration = default;
            _lifetime = default;
        }
        registration.Unregister();
        _stop.Cancel();
        remove?.Invoke(this);
        _completion.TrySetResult(reason);
    }
}
