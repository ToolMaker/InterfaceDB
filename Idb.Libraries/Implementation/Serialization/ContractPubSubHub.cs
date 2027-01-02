// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Diagnostics;

namespace InterfaceDB.Repositories.Notifications;

internal enum ContractEvent
{
    Added,
    Removed,
    Stored,
    Deleted
}

internal sealed class ContractPubSubHub<TContract>(IDatabaseTelemetry? telemetry, Guid? origin = null) : IDisposable
    where TContract : class, IStoredContract<TContract>
{
    private readonly ConcurrentDictionary<ContractEvent, ConcurrentDictionary<Guid, Subscription>> _subscriptions = new();
    private volatile bool _disposed;

    public void Dispose()
    {
        _disposed = true;
        foreach (var bucket in _subscriptions.Values)
            foreach (var entry in bucket.Values) entry.Dispose();
    }

    public IContractSubscription Subscribe(
        ContractEvent eventType,
        Func<IObjectEnvelope<TContract>, ValueTask> handler,
        Func<ValueTask<bool>>? keepAlive)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var bucket = _subscriptions.GetOrAdd(eventType, static _ => new());
        var subscription = new Subscription(bucket, handler, keepAlive);
        bucket[subscription.Id] = subscription;
        if (_disposed) subscription.Dispose();
        return subscription;
    }

    public ValueTask PublishAsync(
        ContractEvent eventType,
        IObjectEnvelope<TContract> payload,
        CancellationToken cancellationToken)
        => PublishAsync(eventType, payload, null, false, cancellationToken);

    internal ValueTask PublishSnapshotAsync(ContractEvent eventType, ICommittedEnvelopeSnapshot<TContract> snapshot, bool deleted)
        => PublishAsync(eventType, null, snapshot, deleted, CancellationToken.None);

    private async ValueTask PublishAsync(ContractEvent eventType, IObjectEnvelope<TContract>? payload,
        ICommittedEnvelopeSnapshot<TContract>? snapshot, bool deleted, CancellationToken cancellationToken)
    {
        if (!_subscriptions.TryGetValue(eventType, out var bucket))
        {
            return;
        }

        if (origin is { } id && NotificationWriteContext.Current?.Contains(id) == true) return;
        using var scope = origin is { } source ? NotificationWriteContext.Enter(source, NotificationWriteContext.Current) : null;
        // ConcurrentDictionary.Values already captures membership before callbacks run.
        foreach (var subscription in bucket.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (subscription.IsDisposed) continue;
            try
            {
                if (subscription.KeepAlive is not null
                    && !await subscription.KeepAlive().ConfigureAwait(false))
                {
                    subscription.Dispose();
                    continue;
                }

                if (subscription.IsDisposed) continue;
                var item = snapshot is null ? payload! : snapshot.Materialize().Envelope!;
                if (deleted) item.State = StorageObjectState.Deleted;
                await subscription.Handler(item).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                subscription.Dispose();
                DatabaseTelemetryScope.Start(telemetry, DatabaseComponent.Repository, DatabaseOperation.Publish, log: true).Fail(error);
            }
        }
    }

    private sealed class Subscription(
        ConcurrentDictionary<Guid, Subscription> bucket,
        Func<IObjectEnvelope<TContract>, ValueTask> handler,
        Func<ValueTask<bool>>? keepAlive) : IContractSubscription
    {
        private int _disposed;

        public Guid Id { get; } = Guid.NewGuid();

        public Func<IObjectEnvelope<TContract>, ValueTask> Handler { get; } = handler;

        public Func<ValueTask<bool>>? KeepAlive { get; } = keepAlive;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                bucket.TryRemove(Id, out _);
            }
        }
    }
}
