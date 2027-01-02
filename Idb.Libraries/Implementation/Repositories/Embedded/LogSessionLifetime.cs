// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Maintenance;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Records;

namespace InterfaceDB.Repositories.Adapters.Embedded;

internal interface ILogRepositoryState : IDisposable
{
    long TotalMutations { get; }
    void ThrowIfFaulted();
    void Populate(KeyInventory inventory);
    Task HydrateAsync();
}

// The one owner of the open, optional hydration, scheduler and shutdown tasks.
// A cancelled waiter never cancels another caller's open or hydration.
internal sealed class LogSessionLifetime<TSession, TCheckpoint>(
    string provider, ILogRepositoryState state, LogMaintenance maintenance,
    Func<ValueTask<TSession>> open, Func<CompactionScheduler> createScheduler,
    Func<bool, CancellationToken, ValueTask> compact)
    : IAsyncDisposable, IStorageCommitBarrier, ICheckpointStore<TCheckpoint>
    where TSession : class, IEmbeddedSessionState, ICheckpointStore<TCheckpoint>, IAsyncDisposable
{
    private readonly object _initializationGate = new();
    private readonly CancellationTokenSource _maintenanceCancellation = new();
    private Task? _initializationTask;
    private Task? _hydrationTask;
    private Task? _maintenanceTask;
    private CompactionScheduler? _compactionScheduler;
    private Task? _disposalTask;
    private int _initialized;
    private int _hydrated;
    private int _disposed;

    private TSession? _store;
    internal TSession? Current => Volatile.Read(ref _store);
    internal TSession Store => Current ?? throw new InvalidOperationException($"{provider} repository has not been initialized.");
    internal CompactionScheduler? Scheduler => Volatile.Read(ref _compactionScheduler);

    internal RetainedVersionStatistics RetentionStatistics => Current?.RetentionStatistics ?? new(0, 0, 0, 0, 0, 0, 0);

    internal async ValueTask<SearchIndexStorageIdentity> IdentityAsync(CancellationToken token)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, token).ConfigureAwait(false);
        return await Store.GetSearchIndexStorageIdentityAsync(token).ConfigureAwait(false);
    }

    internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    internal CompactionScheduler GetScheduler()
    {
        lock (_initializationGate)
        {
            ThrowIfDisposed();
            return _compactionScheduler ??= createScheduler();
        }
    }

    internal ValueTask EnsureInitializedAsync(
        bool hydrateOnInitialize,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        state.ThrowIfFaulted();
        if (Volatile.Read(ref _initialized) != 0
            && (!hydrateOnInitialize || Volatile.Read(ref _hydrated) != 0))
        {
            return ValueTask.CompletedTask;
        }

        Task initialization;
        lock (_initializationGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var storageInitialization = _initializationTask ??= InitializeCoreAsync();
            if (hydrateOnInitialize)
            {
                _hydrationTask ??= HydrateAfterInitializationAsync(storageInitialization);
            }

            initialization = hydrateOnInitialize ? _hydrationTask! : storageInitialization;
        }

        return new ValueTask(initialization.WaitAsync(cancellationToken));
    }


    private async Task InitializeCoreAsync()
    {
        var store = await open().ConfigureAwait(false);
        try
        {
            state.Populate(await store.GetKeyInventoryAsync().ConfigureAwait(false));
            Volatile.Write(ref _store, store);
            if (maintenance.Enabled)
                _maintenanceTask = maintenance.RunAsync(state, BackgroundCheckpointAsync, compact, _maintenanceCancellation.Token);
            Volatile.Write(ref _initialized, 1);
        }
        catch
        {
            Interlocked.CompareExchange(ref _store, null, store);
            await store.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask BackgroundCheckpointAsync(CancellationToken token)
        => _ = await CheckpointAsync(token).ConfigureAwait(false);

    private async Task HydrateAfterInitializationAsync(Task initialization)
    {
        await initialization.ConfigureAwait(false);
        await state.HydrateAsync().ConfigureAwait(false);
        Volatile.Write(ref _hydrated, 1);
    }

    public async ValueTask FlushCommitsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var session = Store;
        if (session is IStorageCommitBarrier barrier)
            await barrier.FlushCommitsAsync(cancellationToken).ConfigureAwait(false);
        else
            await session.CheckpointAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<TCheckpoint> CheckpointAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        var mutationWatermark = state.TotalMutations;
        var result = await Store.CheckpointAsync(cancellationToken).ConfigureAwait(false);
        maintenance.Checkpointed(mutationWatermark);
        return result;
    }

    public ValueTask DisposeAsync()
    {
        Task disposal;
        lock (_initializationGate)
        {
            if (_disposalTask is null)
            {
                Volatile.Write(ref _disposed, 1);
                _disposalTask = DisposeCoreAsync(_initializationTask, _hydrationTask);
            }

            disposal = _disposalTask;
        }

        return new ValueTask(disposal);
    }

    private async Task DisposeCoreAsync(Task? initialization, Task? hydration)
    {
        List<Exception>? failures = null;
        try
        {
            await _maintenanceCancellation.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }

        if (initialization is not null)
        {
            try
            {
                await initialization.ConfigureAwait(false);
            }
            catch
            {
                // Initialization failure remains observable to its callers; disposal still owns cleanup.
            }
        }

        if (hydration is not null && !ReferenceEquals(hydration, initialization))
        {
            try
            {
                await hydration.ConfigureAwait(false);
            }
            catch
            {
                // Hydration failure remains observable to its callers; disposal still owns cleanup.
            }
        }

        var background = Volatile.Read(ref _maintenanceTask);
        if (background is not null)
        {
            try
            {
                await background.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_maintenanceCancellation.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (_compactionScheduler is { } scheduler)
        {
            try { await scheduler.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { (failures ??= []).Add(exception); }
        }

        var store = Interlocked.Exchange(ref _store, null);
        if (store is not null)
        {
            if (maintenance.ShouldCheckpoint(state.TotalMutations))
            {
                try
                {
                    await store.CheckpointAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    (failures ??= []).Add(exception);
                }
            }

            try
            {
                await store.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        try
        {
            _maintenanceCancellation.Dispose();
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }

        try
        {
            state.Dispose();
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }

        if (failures is not null)
        {
            throw new AggregateException($"{provider} repository disposal encountered one or more failures.", failures);
        }
    }

}
