// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Revisions;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Repositories;

public static class ChangeTrackingRegistration
{
    /// <summary>Choose the strategy for a contract, or for one named repository.</summary>
    public static IServiceCollection AddObjectChangeTracking<T>(this IServiceCollection services,
        ChangeTrackingMode mode, string? repositoryKey = null) where T : class, IStoredContract<T>
    {
        ArgumentNullException.ThrowIfNull(services);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        var factory = new ObjectChangeTrackerFactory<T>(mode);
        return repositoryKey is null
            ? services.AddSingleton<IObjectChangeTrackerFactory<T>>(factory)
            : services.AddKeyedSingleton<IObjectChangeTrackerFactory<T>>(repositoryKey, factory);
    }

    internal static IObjectChangeTrackerFactory<T> ChangeFactory<T>(this IServiceProvider provider, object? key)
        where T : class, IStoredContract<T> =>
        provider.GetKeyedService<IObjectChangeTrackerFactory<T>>(key)
        ?? provider.GetService<IObjectChangeTrackerFactory<T>>() ?? ObjectChangeTrackerFactory<T>.Default;
}

// Bind only application results. The owner is the public repository, never a
// connection lease, a cache entry, or an endpoint hidden behind a logical store.
internal sealed class RepositoryChanges<T>(IRepository<T> repository, IObjectChangeTrackerFactory<T>? factory)
    where T : class, IStoredContract<T>
{
    internal TItem Attach<TItem>(TItem entity) where TItem : class, T
    {
        if (factory is null || entity.Envelope is not { } envelope) return entity;
        if (StoredContractChangeTracking.Find<T>(entity, envelope, out var host) is Binding prior &&
            prior.Matches(this, envelope)) return entity;
        // Only generated bindings can defer. Avoid an extra model inspection
        // for ordinary classes, which still need their original values now.
        bool defer = host is not null && factory is ITrackerDeferral<T> policy && policy.CanDefer(entity);
        var binding = new Binding(this, entity, envelope, defer);
        StoredContractChangeTracking.Attach<T>(entity, binding, host, envelope);
        return entity;
    }

    internal TItem? Optional<TItem>(TItem? entity) where TItem : class, T => entity is null ? null : Attach(entity);

    internal async ValueTask<T> SavedAsync(ValueTask<T> pending)
        => Attach(await pending.ConfigureAwait(false));

    internal IReadOnlyList<T> SavedMany(IReadOnlyList<T> items)
    {
        if (factory is not null)
            for (int i = 0; i < items.Count; i++) Attach(items[i]);
        return items;
    }

    internal IAsyncEnumerable<TItem> Stream<TItem>(IAsyncEnumerable<TItem> source) where TItem : class, T
        => factory is null ? source : AttachStream(source);

    private async IAsyncEnumerable<TItem> AttachStream<TItem>(IAsyncEnumerable<TItem> source,
        [EnumeratorCancellation] CancellationToken token = default) where TItem : class, T
    {
        await foreach (var item in source.WithCancellation(token).ConfigureAwait(false))
            yield return Attach(item);
    }

    internal IAsyncMultiIndexEnumerable<T> Page(IAsyncMultiIndexEnumerable<T> source)
        => factory is null ? source : new MultiIndexStream<T>(source.RequestedIndexes, source.Plan, AttachPage(source));

    private async IAsyncEnumerable<IMultiIndexResult<T>> AttachPage(IAsyncMultiIndexEnumerable<T> source,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        await foreach (var item in source.WithCancellation(token).ConfigureAwait(false))
        {
            Attach(item.Entity);
            yield return item;
        }
    }

    internal TResult Result<TResult>(TResult result)
    {
        // A remote operation can return a scalar, one record, a batch or a
        // materialized page. Do not enumerate a deferred query or a session.
        if (result is T item) Attach(item);
        else if (result is IPage<T> queryPage)
            for (int i = 0; i < queryPage.Items.Count; i++) Attach(queryPage.Items[i]);
        else if (result is IReadOnlyList<T?> records)
            for (int i = 0; i < records.Count; i++) Optional(records[i]);
        else if (result is IReadOnlyList<IMultiIndexResult<T>> page)
            for (int i = 0; i < page.Count; i++) Attach(page[i].Entity);
        return result;
    }

    private async ValueTask<T> ReloadAsync(string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Physical readers never expand a logical key group. Composed repositories
        // issue their own logical identity and must apply their normal read policy.
        var result = repository is IRecordBatchReader<T> reader
            ? (await reader.GetByRecordIdsAsync([id], token).ConfigureAwait(false))[0]
            : await repository.QueryFirstByStorageKeyAsync(id, token).ConfigureAwait(false);
        if (result?.Envelope?.RecordId != id)
            throw new KeyNotFoundException("The original record is no longer available through this repository.");
        return Attach(result);
    }

    private IObjectChangeTracker<T> CreateTracker(IObjectChangeContext<T> context)
    {
        var tracker = factory!.Create(context)
            ?? throw new InvalidOperationException("The change tracker factory returned null.");
        tracker.AcceptChanges();
        return tracker;
    }

    private sealed class Binding : IObjectBinding<T>, IObjectChangeContext<T>
    {
        private readonly RepositoryChanges<T> _owner;
        private readonly string _id;
        private IObjectChangeTracker<T>? _tracker;
        private readonly IObjectEnvelope<T> _envelope;
        private readonly long _revision;
        private readonly string _version;
        private int _busy;
        private readonly byte[]? _metadata;
        // Suppress generated setters only inside a tracker's own rollback. An
        // unrelated caller editing while a reload is in flight must still fail.
        private static readonly AsyncLocal<Binding?> Restoring = new();

        internal Binding(RepositoryChanges<T> owner, T entity, IObjectEnvelope<T> envelope, bool defer)
        {
            _owner = owner;
            Entity = entity;
            _envelope = envelope;
            _id = envelope.RecordId;
            _revision = envelope.Revision;
            _version = envelope.VersionTag;
            _metadata = envelope.ExtensionMetadata?.ToArray();
            if (!defer) _tracker = owner.CreateTracker(this);
        }

        private IObjectChangeTracker<T> Tracker => Volatile.Read(ref _tracker) ?? InitializeTracker();

        private IObjectChangeTracker<T> InitializeTracker()
        {
            // Only the stateless built-in initialization can race. Always
            // notify the winner so a concurrent first read cannot erase an edit.
            var created = _owner.CreateTracker(this);
            return Interlocked.CompareExchange(ref _tracker, created, null) ?? created;
        }

        object IObjectBinding.Target => Entity;
        public T Entity { get; }
        public bool IsChanged => Tracker.IsChanged || EnvelopeChanged;
        private bool EnvelopeChanged => _revision <= 0 || !Matches(_owner, Entity.Envelope)
            || _envelope.State != StorageObjectState.Active || _envelope.VersionTag != _version
            || (_metadata is null ? _envelope.ExtensionMetadata is not null
                : _envelope.ExtensionMetadata is not { } current || !_metadata.AsSpan().SequenceEqual(current));

        internal bool Matches(RepositoryChanges<T> owner, IObjectEnvelope<T>? envelope) =>
            ReferenceEquals(_owner, owner) && ReferenceEquals(_envelope, envelope)
            && _revision == _envelope.Revision && _id == _envelope.RecordId;

        public void PropertyChanging(string propertyName)
        {
            if (Volatile.Read(ref _busy) != 0)
            {
                if (ReferenceEquals(Restoring.Value, this)) return;
                throw new InvalidOperationException("Await the pending edit operation before changing this object.");
            }
            Tracker.PropertyChanging(propertyName);
        }

        public ValueTask<T> ReloadAsync(CancellationToken cancellationToken)
            => _owner.ReloadAsync(_id, cancellationToken);

        public async ValueTask<PersistChangesResult<T>> PersistAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
                return new(Entity, false, new InvalidOperationException("An edit operation is already pending."));
            try
            {
                if (!IsChanged) return new(Entity, false);
                if (Entity.Envelope?.RecordId != _id)
                    throw new InvalidOperationException("The draft no longer has its original identity.");
                var saved = await _owner.SaveAsync(Entity, cancellationToken).ConfigureAwait(false);
                if (saved.Envelope is { } accepted && accepted.RecordId == _id &&
                    Entity.Envelope?.Revision == accepted.Revision)
                {
                    // An unchanged write can return a fresh result without replacing
                    // the draft envelope. A committed write can give it a new token.
                    if (Matches(_owner, Entity.Envelope)) Tracker.AcceptChanges();
                    else if (!ReferenceEquals(saved, Entity)) _owner.Attach(Entity);
                }
                return new(saved, !EnvelopeWriteOutcome.IsNoChange(saved.Envelope));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                return new(Entity, false, error);
            }
            finally { Volatile.Write(ref _busy, 0); }
        }

        public async ValueTask<T> RejectAsync(bool reloadFromStore, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
                throw new InvalidOperationException("An edit operation is already pending.");
            try
            {
                if (reloadFromStore || EnvelopeChanged)
                    return await ReloadAsync(cancellationToken).ConfigureAwait(false);

                var previous = Restoring.Value;
                Restoring.Value = this;
                T restored;
                try { restored = await Tracker.RejectChangesAsync(cancellationToken).ConfigureAwait(false); }
                finally { Restoring.Value = previous; }
                if (restored?.Envelope?.RecordId != _id)
                    throw new InvalidOperationException("The tracker must return the same record.");
                if (ReferenceEquals(restored, Entity)) Tracker.AcceptChanges();
                return _owner.Attach(restored);
            }
            finally { Volatile.Write(ref _busy, 0); }
        }
    }

    private async ValueTask<T> SaveAsync(T entity, CancellationToken token)
        => Attach(await repository.SaveAsync(entity, token).ConfigureAwait(false));
}
