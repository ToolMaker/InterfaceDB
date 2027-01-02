// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Synchronization;

namespace InterfaceDB.Repositories.Resilient;

public sealed partial class ResilientRepository<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private IResilientCompositionPolicy<TContract>? CompositionOptions { get; }
    private readonly SemaphoreSlim _compositionGate = new(1, 1);
    private static readonly Lazy<bool> RequiresScopedPeer = new(() =>
        InterfaceDB.Contracts.StorageAccessAttribute.Resolve(typeof(TContract)) is not null);
    private string? _compositionIdentity;
    private int _compositionDirty = 1;
    private bool _compositionPending;
    private bool _compositionCacheUsable = true;
    public RepositoryConnection Connection { get; } = new();
    public RepositoryReadPreference? EffectiveReadPreference => CompositionOptions is null ? null
        : !Connection.IsDowntime && !_compositionPending
            ? CompositionOptions.ReadPreference : RepositoryReadPreference.LocalFirst;
    private Exception? _compositionReadFailure;
    private sealed class MergeCapacityException() : InvalidOperationException(
        "The combined remote and queued records exceed the composition record limit. No edits were uploaded.");
    private void PublishCompositionChange() => _compositionChanges.PublishChanged();

    private async ValueTask InitializeCompositionAsync(CancellationToken token)
    {
        ThrowIfDisposed();
        await _compositionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await ValidateCompositionAccessAsync(token).ConfigureAwait(false);
            if (_initialized) return;
            await _preferred.InitializeAsync(token).ConfigureAwait(false);
            RepositoryDataAvailability.RequireComplete(_preferred);
            var local = await CompositionSnapshotAsync(_preferred, true, token).ConfigureAwait(false);
            if (CompositionOptions!.ReadPreference == RepositoryReadPreference.RemoteFirst &&
                CompositionOptions!.RefreshGuard is { } guard && guard.RequiresRefresh(CompositionCursorScope))
                _compositionCacheUsable = false;
            _compositionPending = local.Values.Any(entity => ReadMetadata(entity).HasPendingMutation);

            if (_policy.EnableBackgroundSynchronization)
            {
                if (_preferred is not IRepositoryNotifications<TContract> notifications)
                    throw new NotSupportedException("Enable repository notifications on the dedicated local cache.");
                _compositionLocalSubscription = new(notifications, WakeCompositionAsync, _disposeCancellation.Token);
            }
            _initialized = true;
            if (_policy.EnableBackgroundSynchronization)
                _backgroundWorker = Task.Run(() => RunCompositionWorkerAsync(_disposeCancellation.Token), CancellationToken.None);
        }
        finally { _compositionGate.Release(); }
    }

    private async ValueTask ValidateCompositionAccessAsync(CancellationToken token)
    {
        if (RequiresScopedPeer.Value && _peer is not IRepositoryCachePartition)
            throw new NotSupportedException("A scoped interface requires a remote repository that enforces its access declaration and identifies its cache partition.");
        if (CompositionOptions!.ValidateAccessAsync is { } validate) await validate(token).ConfigureAwait(false);
        if (_peer is IRepositoryCacheIdentity identity)
        {
            var current = await identity.GetCacheIdentityAsync(token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(current) || current.Length > 256) throw new InvalidDataException("Invalid remote cache identity.");
            if (_compositionIdentity is { } prior && prior != current)
                throw new InvalidOperationException("The remote identity changed. Dispose this composition and open that account's separate cache.");
            _compositionIdentity = current;
        }
    }

    private async ValueTask<Dictionary<string, TContract>> CompositionSnapshotAsync(
        IRepository<TContract> endpoint, bool local, CancellationToken token)
    {
        await endpoint.InitializeAsync(token).ConfigureAwait(false);
        RepositoryDataAvailability.RequireComplete(endpoint);
        var generation = local ? LocalGeneration : null;
        var result = new Dictionary<string, TContract>(StringComparer.Ordinal);
        await foreach (var entity in endpoint.QueryManyAsync(_ => true, token).WithCancellation(token).ConfigureAwait(false))
        {
            if (result.Count >= _policy.MaximumSynchronizationScanItems)
                throw new InvalidDataException("The composition snapshot exceeds its configured record limit.");
            var key = GetRequiredStorageKey(entity);
            if (!result.TryAdd(key, entity))
                throw new InvalidDataException("Composition requires exactly one entity per logical storage key.");
            var metadata = ReadMetadata(entity);
            if (entity.Envelope is null || entity.Envelope.RevisionTimestampUtcMicroseconds <= 0)
                throw new InvalidDataException("Composition requires committed envelope revisions.");
            if (local && !metadata.BelongsToCache(CompositionOptions!.CacheScope, _compositionIdentity))
                throw new InvalidDataException("This cache belongs to another scope or requires explicit migration into a new composition cache.");
            if (!local && metadata.HasPendingMutation)
                throw new InvalidDataException("The remote endpoint contains unacknowledged local mutations.");
        }
        if (local)
        {
            PublishLocalInventory(result);
            _localGeneration = generation == LocalGeneration ? generation : null;
        }
        return result;
    }

    // The cache has one composition owner. Never infer a physical key from a logical identifier.
    private Dictionary<string, string>? _localKeys;
    // A provider can certify a committed data snapshot independently of any secondary index.
    // Keep the entire opaque ID. Missing, changing or faulted snapshots force reconciliation.
    private readonly record struct LocalPublication(long? Mutation, Guid? Snapshot);
    private LocalPublication? _localGeneration;
    private LocalPublication? LocalGeneration
    {
        get
        {
            if (_preferred is not ILocalMutationSource source) return null;
            if (source.MutationGeneration is { } mutation) return new(mutation, null);
            return _preferred is IRepositoryReadProfile { SupportsDetachedReads: true, MemorySnapshotId: { } id }
                ? new(null, id) : null;
        }
    }
    private LocalPublication? AfterLocalCommits(int changes)
    {
        var current = LocalGeneration;
        if (_localGeneration is not { } before || current is not { } after) return null;
        if (before.Mutation is not null)
            return LocalIndexGeneration.Advance(before.Mutation, after.Mutation, changes).HasValue ? current : null;
        // Only the dedicated memory owner can attest opaque snapshot transitions.
        // Never substitute a snapshot for a previously observed numeric generation.
        return before.Snapshot.HasValue && after.Snapshot.HasValue && (changes != 0 || before == after) ? current : null;
    }

    private bool HasCurrentLocalInventory => _localKeys is not null && _localGeneration is { } known && LocalGeneration == known;
    private async ValueTask<TContract?> ReadCachedPointAsync(string key, CancellationToken token)
    {
        RepositoryDataAvailability.RequireComplete(_preferred);
        if (_localKeys is null || !HasCurrentLocalInventory)
            return (await CompositionSnapshotAsync(_preferred, true, token).ConfigureAwait(false)).GetValueOrDefault(key);
        if (!_localKeys.TryGetValue(key, out var physical)) return null;
        await foreach (var entity in _preferred.QueryManyByStorageKeyAsync(physical, token).ConfigureAwait(false))
        {
            if (entity.Envelope?.EnvelopeCacheKey != physical) continue;
            var metadata = ReadMetadata(entity);
            if (GetRequiredStorageKey(entity) != key || entity.Envelope.RevisionTimestampUtcMicroseconds <= 0
                || !metadata.BelongsToCache(CompositionOptions!.CacheScope, _compositionIdentity))
                throw new InvalidDataException("Invalid local composition cache entry.");
            return entity;
        }
        // Some providers only expose logical key lookup.
        return (await CompositionSnapshotAsync(_preferred, true, token).ConfigureAwait(false)).GetValueOrDefault(key);
    }

    private async ValueTask<IReadOnlyList<TItem>> ReadCompositionAsync<TItem>(Func<TItem, bool> filter,
        CancellationToken token, string? pointKey = null,
        System.Linq.Expressions.Expression<Func<TItem, bool>>? expression = null, int limit = int.MaxValue,
        CompositionSearch? search = null)
        where TItem : class, TContract
    {
        await InitializeCompositionAsync(token).ConfigureAwait(false);
        await _compositionGate.WaitAsync(token).ConfigureAwait(false);
        bool changed = false;
        try
        {
            ThrowIfDisposed();
            if (search is not null) _trackSearchKeys = true;
            if (search?.Query.Execution is not null) _trackPageReferences = true;
            var ownsLocalReads = _preferred is IReadResultOwnership { TransfersReadOwnership: true };
            Dictionary<string, TContract>? local = null;
            TItem? Match(string key, TContract entity, ResilientEnvelopeMetadata metadata, bool takeOwnership)
            {
                if (metadata.IsTombstone || !ContractInstance<TContract>.TryRead<TItem>(entity, out var typed)) return null;
                var result = ToApplicationResult(typed, key, metadata.RevisionTimestampUtcMicroseconds, takeOwnership);
                return filter(result) ? result : null;
            }

            IReadOnlyList<TItem> Select(Dictionary<string, TContract> items, bool reconciled = false)
            {
                var result = new List<TItem>();
                foreach (var (key, entity) in items)
                {
                    token.ThrowIfCancellationRequested();
                    if (pointKey is not null && key != pointKey) continue;
                    // A reconciliation can introduce peer or write results. Transfer
                    // only the private rows we know came from this local read.
                    var owned = ownsLocalReads && (!reconciled || ReferenceEquals(local?.GetValueOrDefault(key), entity));
                    if (Match(key, entity, ReadMetadata(entity), owned) is not { } match) continue;
                    result.Add(match);
                    if (result.Count == limit) break;
                }
                return result;
            }

            var allowCache = _compositionCacheUsable && _compositionReadFailure is null;
            var offline = Connection.IsDowntime && CompositionOptions!.EnableBackgroundSynchronization;
            var localFirst = CompositionOptions!.ReadPreference == RepositoryReadPreference.LocalFirst;
            var useLocal = offline;
            if (allowCache && localFirst && !offline)
            {
                var invalidation = await _synchronizationStateStore.GetSummaryAsync(_policy.DatasetId, cancellationToken: token).ConfigureAwait(false);
                useLocal = !invalidation.HasPendingChanges;
            }
            // Preparing candidates never invokes the caller's predicate. A provider
            // without a verifiable local publication marker uses normal reconciliation.
            IAsyncEnumerable<TContract>? candidates = null;
            if (allowCache && HasCurrentLocalInventory && _localKeys is { } currentKeys
                && _preferred is IIndexedCandidateSource<TContract> indexed
                && expression is System.Linq.Expressions.Expression<Func<TContract, bool>> predicate)
            {
                RepositoryDataAvailability.RequireComplete(_preferred);
                candidates = indexed.TryQueryCandidates(predicate, currentKeys.Values, token);
            }
            async ValueTask<IReadOnlyList<TItem>?> TrySelectCachedAsync()
            {
                if (pointKey is not null)
                {
                    var point = await ReadCachedPointAsync(pointKey, token).ConfigureAwait(false);
                    return point is not null && Match(pointKey, point, ReadMetadata(point), ownsLocalReads) is { } value
                        ? [value] : [];
                }
                if (search is not null && await TryReadIndexedPageAsync(search, token).ConfigureAwait(false))
                    return [];
                if (candidates is null || !HasCurrentLocalInventory || _localKeys is not { } keys) return null;
                var result = new List<TItem>();
                await foreach (var item in candidates.WithCancellation(token).ConfigureAwait(false))
                {
                    var key = GetRequiredStorageKey(item);
                    var metadata = ReadMetadata(item);
                    if (item.Envelope is null || item.Envelope.RevisionTimestampUtcMicroseconds <= 0
                        || !keys.TryGetValue(key, out var physical) || item.Envelope.EnvelopeCacheKey != physical
                        || !metadata.BelongsToCache(CompositionOptions.CacheScope, _compositionIdentity))
                        throw new InvalidDataException("Invalid local composition candidate.");
                    if (Match(key, item, metadata, ownsLocalReads) is not { } match) continue;
                    result.Add(match);
                    if (result.Count == limit) break;
                }
                return HasCurrentLocalInventory ? result : null;
            }

            IReadOnlyList<TItem>? matches = null;
            if (allowCache && useLocal)
            {
                matches = await TrySelectCachedAsync().ConfigureAwait(false);
                if (matches is null)
                {
                    local = await CompositionSnapshotAsync(_preferred, true, token).ConfigureAwait(false);
                    matches = Select(local);
                }
                if (offline || matches.Count > 0 || search?.Results is not null) return matches;
                // A miss can still consult the peer. Never reconcile an object
                // previously handed to an application predicate.
                if (ownsLocalReads && local is { Count: > 0 }) local = null;
            }

            // An unchanged authorized delta certifies our last reconciled local
            // view. Never skip reconciliation for pending edits or a reset cursor.
            var canCheckDelta = allowCache && !_compositionPending && HasCurrentLocalInventory
                && _compositionCursor is not null && _peer is IRepositoryDeltaSource<TContract>
                && (pointKey is not null || candidates is not null || search is not null);
            if (!canCheckDelta)
                local ??= await CompositionSnapshotAsync(_preferred, true, token).ConfigureAwait(false);
            Dictionary<string, TContract>? selected = null;
            var readingLocal = false;
            try
            {
                RepositoryDelta<TContract>? delta = null;
                ResilientSynchronizationSummary? observed = null;
                if (canCheckDelta && _peer is IRepositoryDeltaSource<TContract> source)
                {
                    observed = await _synchronizationStateStore.GetSummaryAsync(_policy.DatasetId, cancellationToken: token).ConfigureAwait(false);
                    delta = await source.ReadDeltaAsync(_compositionCursor, Array.Empty<string>(), token).ConfigureAwait(false);
                }
                if (delta is not null && !HasCurrentLocalInventory)
                {
                    local = null;
                    delta = null;
                    matches = null;
                }
                if (delta is { IsSnapshot: false, Records.Count: 0, DeletedPhysicalKeys.Count: 0 })
                    await CompleteCompositionReadAsync(observed!.Value, delta.Cursor, token).ConfigureAwait(false);
                else
                {
                    readingLocal = true;
                    local ??= await CompositionSnapshotAsync(_preferred, true, token).ConfigureAwait(false);
                    readingLocal = false;
                    var refreshed = await ReconcileCompositionAsync(local, token, observed, delta).ConfigureAwait(false);
                    changed = refreshed.Result.PreferredRefreshes > 0;
                    _compositionReadFailure = refreshed.Result.Failures.FirstOrDefault(
                        failure => failure.Endpoint == ResilientEndpoint.Peer && !failure.IsTransient)?.Exception;
                    if (_compositionReadFailure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                    selected = refreshed.Visible;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception) when (!readingLocal && IsUnavailable(exception) && _compositionCacheUsable && _compositionReadFailure is null)
            {
                Connection.Set(RepositoryConnectionState.Offline, exception);
                ReportFailure(ResilientEndpoint.Peer, ResilientRepositoryOperation.Read, null, exception);
                return matches ?? Select(local ?? await CompositionSnapshotAsync(_preferred, true, token).ConfigureAwait(false));
            }
            catch (Exception exception) when (!readingLocal)
            {
                if (exception is not MergeCapacityException && !IsUnavailable(exception)) _compositionReadFailure = exception;
                Connection.Set(IsUnavailable(exception) ? RepositoryConnectionState.Offline : RepositoryConnectionState.Faulted, exception);
                throw;
            }
            // Application predicates execute outside the transport failure classifier.
            if (selected is not null)
            {
                if (search is not null && await TryReadIndexedPageAsync(search, token).ConfigureAwait(false)) return [];
                return Select(selected, reconciled: true);
            }
            return matches ?? await TrySelectCachedAsync().ConfigureAwait(false)
                ?? Select(local ?? await CompositionSnapshotAsync(_preferred, true, token).ConfigureAwait(false));
        }
        finally
        {
            _compositionGate.Release();
            if (changed) PublishCompositionChange();
        }
    }

    // Only identifiers survive between writes. The composition gate serializes
    // this inventory. The transport obtains a fresh lease and validates its change
    // window on every call. No lease, application object or grant is retained here.
    private WriteInventory? _remoteWrites;
    private sealed class WriteInventory(IRepositoryWriteSequence<TContract> sequence)
    {
        internal IRepositoryWriteSequence<TContract> Sequence { get; } = sequence;
        internal readonly Dictionary<string, string> ByLogical = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, string> ByPhysical = new(StringComparer.Ordinal);

        internal void Add(string logical, string physical)
        {
            if (!ByLogical.TryAdd(logical, physical) || !ByPhysical.TryAdd(physical, logical))
                throw new InvalidDataException("Composition requires exactly one entity per logical storage key.");
        }

        internal void Reset(Dictionary<string, TContract> snapshot, CancellationToken token)
        {
            ByLogical.Clear();
            ByPhysical.Clear();
            foreach (var (key, entity) in snapshot)
            {
                token.ThrowIfCancellationRequested();
                Add(key, entity.Envelope!.EnvelopeCacheKey);
            }
        }
    }

    private async ValueTask<TContract?> ReadWriteTargetAsync(WriteInventory inventory,
        IEnvelopeMetadataRepository<TContract> endpoint, string key, IReadOnlyCollection<string> changes,
        CancellationToken token)
    {
        RepositoryDataAvailability.RequireComplete(endpoint);
        // Remove first. A single remote commit may swap or move logical keys.
        foreach (var physical in changes)
            if (inventory.ByPhysical.Remove(physical, out var previous)) inventory.ByLogical.Remove(previous);
        TContract? target = null;
        foreach (var physical in changes)
        {
            var entity = await PhysicalAsync(physical).ConfigureAwait(false);
            if (entity is null) continue;
            if (inventory.ByLogical.Count >= _policy.MaximumSynchronizationScanItems)
                throw new InvalidDataException("The composition snapshot exceeds its configured record limit.");
            var logical = GetRequiredStorageKey(entity);
            inventory.Add(logical, physical);
            if (logical == key) target = entity;
        }
        if (target is not null || !inventory.ByLogical.TryGetValue(key, out var stored)) return target;
        target = await PhysicalAsync(stored).ConfigureAwait(false);
        if (target is null || GetRequiredStorageKey(target) != key)
            throw new InvalidDataException("The remote key no longer matches its authorized inventory.");
        return target;

        async ValueTask<TContract?> PhysicalAsync(string physical)
        {
            await foreach (var entity in endpoint.QueryManyByStorageKeyAsync(physical, token).ConfigureAwait(false))
            {
                if (entity.Envelope?.EnvelopeCacheKey != physical) continue;
                if (entity.Envelope.RevisionTimestampUtcMicroseconds <= 0 || ReadMetadata(entity).HasPendingMutation)
                    throw new InvalidDataException("Invalid remote composition change.");
                return entity;
            }
            return null;
        }
    }

    private async ValueTask<(TContract Entity, bool Existed)> WriteCompositionAsync(TContract input, bool deleting,
        CancellationToken token)
    {
        ThrowIfCompositionFeedbackWrite(deleting ? ResilientRepositoryOperation.Delete : ResilientRepositoryOperation.Save);
        await InitializeCompositionAsync(token).ConfigureAwait(false);
        await _compositionGate.WaitAsync(token).ConfigureAwait(false);
        bool changed = false;
        try
        {
            ThrowIfDisposed();
            var key = GetInputStorageKey(input);
            var localFirst = CompositionOptions!.ReadPreference == RepositoryReadPreference.LocalFirst || _compositionPending
                || Connection.IsDowntime;
            if (_compositionReadFailure is { } blocked)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(blocked).Throw();

            var preparing = true;
            WriteInventory? inventory = null;
            async ValueTask<(TContract Entity, bool Existed)> CommitAsync(IEnvelopeMetadataRepository<TContract> endpoint,
                IReadOnlyCollection<string>? changes = null)
            {
                int count;
                TContract? target;
                if (localFirst && HasCurrentLocalInventory && _localKeys is { } keys)
                {
                    count = keys.Count;
                    target = keys.ContainsKey(key)
                        ? await ReadCachedPointAsync(key, token).ConfigureAwait(false)
                            ?? throw new InvalidDataException("The local cache changed outside its owner.")
                        : null;
                }
                else if (!localFirst && inventory is not null && changes is not null)
                {
                    target = await ReadWriteTargetAsync(inventory, endpoint, key, changes, token).ConfigureAwait(false);
                    count = inventory.ByLogical.Count;
                }
                else
                {
                    var snapshot = await CompositionSnapshotAsync(endpoint, localFirst, token).ConfigureAwait(false);
                    count = snapshot.Count;
                    target = snapshot.GetValueOrDefault(key);
                    if (!localFirst && inventory is not null)
                        inventory.Reset(snapshot, token);
                }
                preparing = false;
                if (target is null && count >= _policy.MaximumSynchronizationScanItems)
                    throw new InvalidDataException("The write would exceed the composition record limit.");
                var prior = ReadMetadata(target);
                var existed = target is not null && !prior.IsTombstone;
                if (deleting && prior.IsTombstone) return (input, false);
                var baseRevision = localFirst
                    ? (prior.HasPendingMutation ? prior.BasePeerRevision : prior.BasePeerRevision < 0 ? 0 : prior.BasePeerRevision)
                    : 0;
                var metadata = new ResilientEnvelopeMetadata(ResilientEnvelopeMetadata.CurrentFormatVersion, 0, deleting,
                    localFirst ? Guid.NewGuid() : Guid.Empty,
                    localFirst ? deleting ? PendingMutationKind.Delete : PendingMutationKind.Upsert : PendingMutationKind.None,
                    localFirst ? prior.LastAppliedMutationId : Guid.NewGuid(), baseRevision,
                    localFirst ? CompositionOptions.CacheScope : null, localFirst ? _compositionIdentity : null, prior.RemoteStorageKey);
                var priorEnvelope = target?.Envelope;
                var candidate = deleting
                    ? CreateDetachedCopy(target ?? input, key)
                    : PrepareStagedCopy(input, target, key, ownsTarget: localFirst
                        && endpoint is IReadResultOwnership { TransfersReadOwnership: true });
                var expected = input.Envelope?.RevisionTimestampUtcMicroseconds ?? (prior.IsTombstone ? prior.RevisionTimestampUtcMicroseconds : 0);

                // Dispatch may commit even if its acknowledgement is lost. Until reconciliation,
                // neither an acknowledged nor an uncertain remote write permits stale offline fallback.
                var cacheWasUsable = _compositionCacheUsable;
                if (!localFirst)
                {
                    if (cacheWasUsable && CompositionOptions!.RefreshGuard is { } guard)
                        guard.SetRefreshRequired(CompositionCursorScope, true);
                    _compositionCacheUsable = false;
                }
                var ownedKeys = _localKeys;
                if (localFirst) _localKeys = null;
                var committed = await CompositionSaveAsync(endpoint, candidate, priorEnvelope, key, metadata,
                    new EnvelopeWriteCondition(expected, ExpectedMissing: target is null), token,
                    receiptOnChange: existed && !deleting).ConfigureAwait(false);
                if (EnvelopeWriteOutcome.IsNoChange(committed.Envelope))
                {
                    // Preserve any pending edit and its delivery identity. Only
                    // a confirmed no-op may undo this call's dispatch barrier.
                    if (localFirst) _localKeys = ownedKeys;
                    else if (cacheWasUsable)
                    {
                        CompositionOptions!.RefreshGuard?.SetRefreshRequired(CompositionCursorScope, false);
                        _compositionCacheUsable = true;
                    }
                    return (deleting ? input : CreateApplicationCopy(committed, key), existed);
                }
                changed = localFirst;
                if (localFirst)
                {
                    if (ownedKeys is not null)
                    {
                        var physical = committed.Envelope!.EnvelopeCacheKey;
                        if (_visibleSearchKeys is { } eligible)
                        {
                            if (ownedKeys.TryGetValue(key, out var previous))
                            {
                                eligible.Remove(previous);
                                _pageReferences?.Remove(previous);
                            }
                            if (!deleting)
                            {
                                eligible.Add(physical);
                                if (_pageReferences is not null)
                                    _pageReferences[physical] = (key, ReadMetadata(committed).RevisionTimestampUtcMicroseconds);
                            }
                        }
                        ownedKeys[key] = physical;
                        _localKeys = ownedKeys;
                        _localGeneration = AfterLocalCommits(1);
                    }
                    _compositionPending = true;
                    Interlocked.Exchange(ref _compositionDirty, 1);
                    _synchronizationWakeSignal.Writer.TryWrite(0);
                }
                // Remote-first commands end at the remote commit. The notification/read reconciliation
                // path alone imports remote state and publishes the local change.
                return (deleting ? input : CreateApplicationCopy(committed, key), existed);
            }

            if (!localFirst)
            {
                try
                {
                    if (_peer is IRepositoryWriteSession<TContract> session)
                    {
                        // Publish only a completed window. Cancellation, dispatch
                        // failure or a rejected row must force a fresh inventory.
                        inventory = _remoteWrites;
                        _remoteWrites = null;
                        if (inventory is null && session.BeginWriteSequence() is { } sequence)
                            inventory = new WriteInventory(sequence);
                        if (inventory is null)
                            return await session.ExecuteAsync(endpoint => CommitAsync(endpoint), token).ConfigureAwait(false);

                        var saved = await inventory.Sequence.ExecuteAsync(CommitAsync, token).ConfigureAwait(false);
                        _remoteWrites = inventory;
                        return saved;
                    }
                    return await CommitAsync(_peerMetadataRepository).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception exception) when (preparing && IsUnavailable(exception) && _compositionCacheUsable)
                {
                    Connection.Set(RepositoryConnectionState.Offline, exception);
                    ReportFailure(ResilientEndpoint.Peer, ResilientRepositoryOperation.Save, key, exception);
                    localFirst = true;
                    _synchronizationWakeSignal.Writer.TryWrite(0);
                }
            }
            if (!_compositionCacheUsable)
                throw new InvalidOperationException("Reconcile the remote write before accepting offline edits.");
            return await CommitAsync(_preferredMetadataRepository).ConfigureAwait(false);
        }
        finally
        {
            _compositionGate.Release();
            if (changed) PublishCompositionChange();
        }
    }

    private ValueTask<TContract> CompositionSaveAsync(IEnvelopeMetadataRepository<TContract> endpoint,
        TContract detached, IObjectEnvelope<TContract>? existing, string key, ResilientEnvelopeMetadata metadata,
        EnvelopeWriteCondition condition, CancellationToken token, bool receiptOnChange = false)
    {
        var receipt = ResilientEnvelopeMetadataCodec.Encode(metadata with { RevisionTimestampUtcMicroseconds = 0 });
        if (receiptOnChange && existing is { } prior)
            condition = condition with { ExpectedExtensionMetadata = prior.ExtensionMetadata, ExtensionMetadataOnChange = receipt };
        return endpoint.SaveWithExtensionMetadataAsync(detached, existing?.EnvelopeCacheKey ?? key,
            receipt, condition, token);
    }

    private async ValueTask<TContract> ImportCompositionAsync(TContract remote, TContract? local, string key, CancellationToken token)
    {
        var revision = remote.Envelope!.RevisionTimestampUtcMicroseconds;
        var metadata = ReadMetadata(remote) with
        {
            RevisionTimestampUtcMicroseconds = 0, BasePeerRevision = revision, RemoteStorageKey = remote.Envelope.EnvelopeCacheKey,
            CacheScope = CompositionOptions!.CacheScope, RemoteIdentity = _compositionIdentity, PendingMutationId = Guid.Empty, PendingMutationKind = PendingMutationKind.None
        };
        using var origin = _compositionLocalSubscription?.BeginWriteScope();
        return await CompositionSaveAsync(_preferredMetadataRepository, CreateDetachedCopy(remote, key), local?.Envelope, key, metadata,
            new EnvelopeWriteCondition(local?.Envelope?.RevisionTimestampUtcMicroseconds ?? 0,
                EnvelopeRevisionAction.Import, revision, ExpectedMissing: local is null), token).ConfigureAwait(false);
    }

    private async ValueTask<(Dictionary<string, TContract> Visible, ResilientSynchronizationResult Result)> ReconcileCompositionAsync(
        Dictionary<string, TContract> local, CancellationToken token,
        ResilientSynchronizationSummary? checkpoint = null, RepositoryDelta<TContract>? prefetched = null)
    {
        // Fully enumerate before applying removals: a partial or failed remote scan never means deletion.
        var observed = checkpoint ?? await _synchronizationStateStore.GetSummaryAsync(_policy.DatasetId, cancellationToken: token).ConfigureAwait(false);
        var remote = await ReadRemoteCompositionAsync(local, token, prefetched).ConfigureAwait(false);
        var visible = new Dictionary<string, TContract>(remote, StringComparer.Ordinal);
        // Pending rows are normally sparse. Preserve their scan order and decoded
        // metadata across the capacity check, conflict check and acknowledgement.
        var pendingRows = new List<(string Key, TContract Value, ResilientEnvelopeMetadata Metadata)>();
        foreach (var pair in local)
        {
            token.ThrowIfCancellationRequested();
            var metadata = ReadMetadata(pair.Value);
            if (!metadata.HasPendingMutation) continue;
            pendingRows.Add((pair.Key, pair.Value, metadata));
            visible[pair.Key] = pair.Value;
        }
        if (visible.Count > _policy.MaximumSynchronizationScanItems)
            throw new MergeCapacityException();
        _localKeys = null;
        var result = new SynchronizationAccumulator();
        int localCommits = 0;
        // Retire records only after a complete remote read. Free space before importing
        // replacements so an interrupted sync cannot strand an oversized cache.
        foreach (var pair in local)
        {
            if (visible.ContainsKey(pair.Key)) continue;
            try
            {
                using var origin = _compositionLocalSubscription?.BeginWriteScope();
                if (await _preferred.DeleteAsync(pair.Value, token).ConfigureAwait(false)) localCommits++;
                result.PreferredRefreshes++;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception) { AddCompositionFailure(result, ResilientEndpoint.Preferred, pair.Key, exception); }
        }
        if (result.Failures.Count != 0)
        {
            _compositionCacheUsable = false;
            return (visible, result.ToResult());
        }
        foreach (var pair in pendingRows)
        {
            var key = pair.Key;
            var pending = pair.Metadata;
            result.PendingMutationsExamined++;
            var peer = remote.GetValueOrDefault(key);
            var peerMetadata = ReadMetadata(peer);
            if (peerMetadata.LastAppliedMutationId != pending.PendingMutationId
                    && (peer?.Envelope?.RevisionTimestampUtcMicroseconds ?? 0) != pending.BasePeerRevision)
            {
                result.Conflicts++;
                ReportFailure(ResilientEndpoint.Peer, ResilientRepositoryOperation.Synchronize, key,
                    new ResilientRevisionConflictException(key, pending.BasePeerRevision, peerMetadata.RevisionTimestampUtcMicroseconds));
                continue;
            }
            var failureEndpoint = ResilientEndpoint.Peer;
            try
            {
                if (peerMetadata.LastAppliedMutationId != pending.PendingMutationId)
                {
                    var metadata = pending with
                    {
                        PendingMutationId = Guid.Empty, PendingMutationKind = PendingMutationKind.None,
                        LastAppliedMutationId = pending.PendingMutationId, CacheScope = null, RemoteIdentity = null, BasePeerRevision = 0
                    };
                    peer = await CompositionSaveAsync(_peerMetadataRepository, CreateDetachedCopy(pair.Value, key), peer?.Envelope, key,
                        metadata, new EnvelopeWriteCondition(pending.BasePeerRevision, ExpectedMissing: peer is null), token).ConfigureAwait(false);
                    remote[key] = peer;
                    result.PeerCommits++;
                }
                failureEndpoint = ResilientEndpoint.Preferred;
                var acknowledged = ReadMetadata(peer!) with
                {
                    BasePeerRevision = peer!.Envelope!.RevisionTimestampUtcMicroseconds, RemoteStorageKey = peer.Envelope.EnvelopeCacheKey,
                    CacheScope = CompositionOptions!.CacheScope, RemoteIdentity = _compositionIdentity, PendingMutationId = Guid.Empty, PendingMutationKind = PendingMutationKind.None
                };
                // An endpoint that can normalize fields must supply the acknowledged value. Only a
                // fresh, exact-payload acknowledgement can update just the delivery metadata.
                // After an uncertain earlier commit, an ordinary endpoint writer may have preserved the
                // mutation ID while editing the payload. Import that freshly observed remote state.
                var committed = peerMetadata.LastAppliedMutationId == pending.PendingMutationId
                    || CompositionOptions!.ReadPreference == RepositoryReadPreference.RemoteFirst
                    || _peer is IRepositoryWriteSession<TContract> { ReturnsCanonicalValues: true }
                    ? await ImportCompositionAsync(peer!, pair.Value, key, token).ConfigureAwait(false)
                    : await CompositionSaveAsync(_preferredMetadataRepository,
                        CreateDetachedCopy(pair.Value, key), pair.Value.Envelope, key, acknowledged,
                        new EnvelopeWriteCondition(pair.Value.Envelope!.RevisionTimestampUtcMicroseconds,
                            EnvelopeRevisionAction.MetadataOnly, ExpectedExtensionMetadata: pair.Value.Envelope.ExtensionMetadata), token).ConfigureAwait(false);
                visible[key] = committed;
                if (!EnvelopeWriteOutcome.IsNoChange(committed.Envelope)) localCommits++;
                if (peerMetadata.LastAppliedMutationId == pending.PendingMutationId) result.PreferredRefreshes++;
                result.Acknowledgements++;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                if (exception is WriteConflictException<TContract>)
                {
                    result.Conflicts++;
                    ReportFailure(failureEndpoint, ResilientRepositoryOperation.Synchronize, key, exception);
                }
                else AddCompositionFailure(result, failureEndpoint, key, exception);
                if (IsEndpointWideFailure(exception)) break;
            }
        }
        foreach (var pair in remote)
        {
            var key = pair.Key;
            var cached = local.GetValueOrDefault(key);
            if (ReferenceEquals(cached, pair.Value)) continue;
            var cachedMetadata = ReadMetadata(cached);
            if (cachedMetadata.HasPendingMutation) continue;
            if (cached is not null && cachedMetadata.BasePeerRevision == pair.Value.Envelope!.RevisionTimestampUtcMicroseconds
                && cachedMetadata.IsTombstone == ReadMetadata(pair.Value).IsTombstone)
            {
                visible[key] = cached;
                continue;
            }
            try
            {
                var committed = await ImportCompositionAsync(pair.Value, cached, key, token).ConfigureAwait(false);
                visible[key] = committed;
                if (!EnvelopeWriteOutcome.IsNoChange(committed.Envelope)) localCommits++;
                result.PreferredRefreshes++;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception) { AddCompositionFailure(result, ResilientEndpoint.Preferred, key, exception); }
        }
        _compositionPending = pendingRows.Count > result.Acknowledgements;
        var completed = result.ToResult();
        if (completed.IsSuccessful)
        {
            if (!_compositionCacheUsable && CompositionOptions!.RefreshGuard is { } guard)
                guard.SetRefreshRequired(CompositionCursorScope, false);
            PublishLocalInventory(visible);
            _localGeneration = AfterLocalCommits(localCommits);
            _compositionCacheUsable = true;
        }
        else if (result.Failures.Any(failure => failure.Endpoint == ResilientEndpoint.Preferred))
            _compositionCacheUsable = false;
        if (completed.IsSuccessful)
        {
            await CompleteCompositionReadAsync(observed, _nextCompositionCursor, token).ConfigureAwait(false);
        }
        else if (completed.Failures.Count == 0) Connection.Set(RepositoryConnectionState.Synchronizing);
        return (visible, completed);
    }

    private async ValueTask CompleteCompositionReadAsync(ResilientSynchronizationSummary observed, string? next, CancellationToken token)
    {
        await _synchronizationStateStore.MarkDatasetSynchronizedAsync(_policy.DatasetId, observed.LatestObservedCheckpoint, token).ConfigureAwait(false);
        if (next is not null)
        {
            if (CompositionOptions!.CursorStore is { } store)
                await store.WriteAsync(CompositionCursorScope, next, token).ConfigureAwait(false);
            _compositionCursor = next;
        }
        Connection.Set(RepositoryConnectionState.Online);
    }

    private void AddCompositionFailure(SynchronizationAccumulator result, ResilientEndpoint endpoint, string? key, Exception exception)
    {
        result.AddFailure(new(endpoint, ResilientRepositoryOperation.Synchronize, key, exception, IsUnavailable(exception)));
        ReportFailure(endpoint, ResilientRepositoryOperation.Synchronize, key, exception);
    }

    private async ValueTask<ResilientSynchronizationResult> SynchronizeCompositionAsync(CancellationToken token)
    {
        await InitializeCompositionAsync(token).ConfigureAwait(false);
        await _compositionGate.WaitAsync(token).ConfigureAwait(false);
        ResilientSynchronizationResult? result = null;
        try
        {
            ThrowIfDisposed();
            var local = await CompositionSnapshotAsync(_preferred, true, token).ConfigureAwait(false);
            result = (await ReconcileCompositionAsync(local, token).ConfigureAwait(false)).Result;
            _compositionReadFailure = result.Failures.FirstOrDefault(
                failure => failure.Endpoint == ResilientEndpoint.Peer && !failure.IsTransient)?.Exception;
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            if (exception is not MergeCapacityException && !IsUnavailable(exception)) _compositionReadFailure = exception;
            Connection.Set(IsUnavailable(exception) ? RepositoryConnectionState.Offline : RepositoryConnectionState.Faulted, exception);
            var accumulator = new SynchronizationAccumulator();
            AddCompositionFailure(accumulator, ResilientEndpoint.Peer, null, exception);
            return accumulator.ToResult();
        }
        finally
        {
            _compositionGate.Release();
            if (result is { PreferredRefreshes: > 0 })
                PublishCompositionChange();
        }
    }

    private readonly RepositoryChangePublisher _compositionChanges = new();
    private RepositoryNotificationAdapter<TContract>? _compositionLocalSubscription;

    public IRepositoryChangeSubscription SubscribeChanges(Func<ValueTask> handler, CancellationToken lifetime = default)
    {
        ThrowIfDisposed();
        return _compositionChanges.SubscribeChanges(handler, lifetime);
    }

    private ValueTask WakeCompositionAsync()
    {
        Interlocked.Exchange(ref _compositionDirty, 1);
        _synchronizationWakeSignal.Writer.TryWrite(0);
        return ValueTask.CompletedTask;
    }

    private IRepositoryChangeSubscription SubscribeRemoteComposition(CancellationToken token)
    {
        if (_peer is IRepositoryChangeNotifications remote) return remote.SubscribeChanges(WakeCompositionAsync, token);
        if (_peer is IRepositoryNotifications<TContract> local)
            return new RepositoryNotificationAdapter<TContract>(local, WakeCompositionAsync, token);
        throw new NotSupportedException("Background composition requires a remote repository with disposable change subscriptions.");
    }

    private async Task WaitForCompositionChangeAsync(IRepositoryChangeSubscription subscription, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        var wake = _synchronizationWakeSignal.Reader.WaitToReadAsync(wait.Token).AsTask();
        try
        {
            var localEnded = _compositionLocalSubscription!.Completion;
            if (await Task.WhenAny(wake, subscription.Completion, localEnded).ConfigureAwait(false) == localEnded)
            {
                await localEnded.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("The local cache subscription ended.");
            }
            if (subscription.Completion.IsCompleted)
            {
                await subscription.Completion.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                throw new EndOfStreamException("Repository subscription ended; reconnect and catch up.");
            }
            if (!await wake.ConfigureAwait(false)) token.ThrowIfCancellationRequested();
        }
        finally
        {
            await wait.CancelAsync().ConfigureAwait(false);
            try { await wake.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    private async Task RunCompositionWorkerAsync(CancellationToken token)
    {
        var retry = new RepositoryRetryBackoff(_policy.BackgroundRetryDelay);
        while (!token.IsCancellationRequested)
        {
            IRepositoryChangeSubscription? subscription = null;
            try
            {
                if (_compositionLocalSubscription!.IsDisposed)
                {
                    await _compositionGate.WaitAsync(token).ConfigureAwait(false);
                    try { _compositionLocalSubscription = new((IRepositoryNotifications<TContract>)_preferred, WakeCompositionAsync, token); }
                    finally { _compositionGate.Release(); }
                }
                Connection.Set(RepositoryConnectionState.Reconnecting);
                subscription = SubscribeRemoteComposition(token);
                await subscription.Ready.WaitAsync(token).ConfigureAwait(false);
                await _compositionLocalSubscription.Ready.WaitAsync(token).ConfigureAwait(false);
                Connection.Set(RepositoryConnectionState.Synchronizing);
                // Subscribe first, then catch up. Any concurrent commit leaves another wake queued.
                await WakeCompositionAsync().ConfigureAwait(false);
                while (!token.IsCancellationRequested)
                {
                    while (_synchronizationWakeSignal.Reader.TryRead(out _)) { }
                    Interlocked.Exchange(ref _compositionDirty, 0);
                    var result = await SynchronizeCompositionAsync(token).ConfigureAwait(false);
                    var failure = result.Failures.FirstOrDefault();
                    if (failure is not null)
                    {
                        if (failure.IsTransient || failure.Exception is RepositoryAccessRenewalRequiredException) throw failure.Exception;
                        // Non-transient errors are surfaced; a future change or explicit sync can recover.
                    }
                    else retry.Reset();
                    await WaitForCompositionChangeAsync(subscription, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                if (token.IsCancellationRequested) break;
                if (!IsUnavailable(exception) && exception is not RepositoryAccessRenewalRequiredException)
                {
                    _compositionReadFailure = exception;
                    Connection.Set(RepositoryConnectionState.Faulted, exception);
                    ReportFailure(ResilientEndpoint.Peer, ResilientRepositoryOperation.Synchronize, null, exception);
                    break;
                }
                ReportFailure(ResilientEndpoint.Peer, ResilientRepositoryOperation.Synchronize, null, exception);
                Connection.Set(exception is RepositoryAccessRenewalRequiredException
                    ? RepositoryConnectionState.Faulted : RepositoryConnectionState.Offline, exception);
                // Only failed work / disconnected subscriptions are retried. Healthy idle sources never poll.
                try { await Task.Delay(retry.NextDelay(), token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            }
            finally
            {
                if (subscription is not null)
                {
                    subscription.Dispose();
                    try { await subscription.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception exception) when (!token.IsCancellationRequested)
                    { ReportFailure(ResilientEndpoint.Peer, ResilientRepositoryOperation.Synchronize, null, exception); }
                    catch (Exception) when (token.IsCancellationRequested) { }
                }
            }
        }
    }
}
