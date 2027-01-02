// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Queries;

namespace InterfaceDB.Repositories.Resilient;

// A non-null operation transfers the complete, authorized application list to
// the lease owner. A provider that needs streaming keeps the normal query path.
internal interface ICompositionQuerySnapshot<TContract> where TContract : class, IStoredContract<TContract>
{
    ValueTask<IReadOnlyList<TItem>>? TryReadSnapshotAsync<TItem>(
        Expression<Func<TItem, bool>> expression, CancellationToken token) where TItem : class, TContract;
}

public sealed partial class ResilientRepository<TContract> : ICompositionQuerySnapshot<TContract>
    where TContract : class, IStoredContract<TContract>
{
    public async ValueTask<TContract?> QueryAsync(
        Expression<Func<TContract, bool>> filterFunction,
        CancellationToken cancellationToken = default)
        => await QueryFirstAsync(filterFunction, cancellationToken).ConfigureAwait(false);

    public async ValueTask<TImplementation?> QueryAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterFunction,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract
        => await QueryFirstAsync(filterFunction, cancellationToken).ConfigureAwait(false);

    public IAsyncEnumerable<TContract> QueryManyAsync(
        Expression<Func<TContract, bool>> filterFunction,
        CancellationToken cancellationToken = default)
        => QueryManyInternalAsync(filterFunction,
            (repository, token) => repository.QueryManyAsync(filterFunction, token), cancellationToken);

    public IAsyncEnumerable<TImplementation> QueryManyAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterFunction,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract
        => QueryManyInternalAsync(filterFunction,
            (repository, token) => repository.QueryManyAsync(filterFunction, token), cancellationToken);

    public IAsyncEnumerable<TContract> SearchManyAsync(
        Expression<Func<TContract, bool>> filterExpression,
        CancellationToken cancellationToken = default)
        => QueryManyInternalAsync(filterExpression,
            (repository, token) => repository.SearchManyAsync(filterExpression, token), cancellationToken);

    public IAsyncEnumerable<TImplementation> SearchManyAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterExpression,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract
        => QueryManyInternalAsync(filterExpression,
            (repository, token) => repository.SearchManyAsync(filterExpression, token), cancellationToken);

    public async IAsyncEnumerable<TContract> QueryManyByStorageKeyAsync(
        string storageKey,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ValidateStorageKey(storageKey);
        var entity = await QueryFirstByStorageKeyAsync(storageKey, cancellationToken).ConfigureAwait(false);
        if (entity is not null)
        {
            yield return entity;
        }
    }

    public async ValueTask<TContract?> QueryFirstAsync(
        Expression<Func<TContract, bool>> filterFunction,
        CancellationToken cancellationToken = default)
        => await QueryFirstInternalAsync(filterFunction,
            (repository, token) => repository.QueryFirstAsync(filterFunction, token),
            (repository, token) => repository.QueryManyAsync(filterFunction, token),
            cancellationToken).ConfigureAwait(false);

    public async ValueTask<TImplementation?> QueryFirstAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterFunction,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract
        => await QueryFirstInternalAsync(filterFunction,
            (repository, token) => repository.QueryFirstAsync(filterFunction, token),
            (repository, token) => repository.QueryManyAsync(filterFunction, token),
            cancellationToken).ConfigureAwait(false);

    public async ValueTask<TContract?> SearchFirstAsync(
        Expression<Func<TContract, bool>> filterExpression,
        CancellationToken cancellationToken = default)
        => await QueryFirstInternalAsync(filterExpression,
            (repository, token) => repository.SearchFirstAsync(filterExpression, token),
            (repository, token) => repository.SearchManyAsync(filterExpression, token),
            cancellationToken).ConfigureAwait(false);

    public async ValueTask<TImplementation?> SearchFirstAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterExpression,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract
        => await QueryFirstInternalAsync(filterExpression,
            (repository, token) => repository.SearchFirstAsync(filterExpression, token),
            (repository, token) => repository.SearchManyAsync(filterExpression, token),
            cancellationToken).ConfigureAwait(false);

    public async ValueTask<TContract?> QueryFirstByStorageKeyAsync(
        string storageKey,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ValidateStorageKey(storageKey);
        ((ISearchContext<TContract>)this).ValidateRead();
        if (CompositionOptions is not null) return (await ReadCompositionAsync<TContract>(static _ => true, cancellationToken, storageKey).ConfigureAwait(false)).FirstOrDefault();

        var synchronizationState = await _synchronizationStateStore
            .GetSummaryAsync(_policy.DatasetId, storageKey, cancellationToken)
            .ConfigureAwait(false);
        var dirtyKey = synchronizationState.DirtyKey;
        var revisionCheckMode = GetRevisionCheckMode(storageKey);
        var forcePeerRead = revisionCheckMode == RevisionCheckMode.AlwaysCompare
            || (revisionCheckMode == RevisionCheckMode.WhenInvalidated
                && (synchronizationState.IsDatasetDirty || dirtyKey is not null));

        var selected = await ReadExactCoreAsync(
                storageKey,
                forcePeerRead,
                synchronizationState.IsDatasetDirty,
                dirtyKey,
                cancellationToken)
            .ConfigureAwait(false);
        return selected is null
            ? null
            : CreateApplicationCopy(selected, storageKey);
    }

    public async ValueTask<TContract> QuerySingleAsync(
        Expression<Func<TContract, bool>> filterFunction,
        CancellationToken cancellationToken = default,
        Func<Exception>? noneExceptionFactory = null,
        Func<Exception>? multipleExceptionFactory = null)
        => (await ReadSingleAsync(filterFunction,
            (repository, token) => repository.QueryManyAsync(filterFunction, token),
            cancellationToken, true, noneExceptionFactory, multipleExceptionFactory).ConfigureAwait(false))!;

    public async ValueTask<TImplementation> QuerySingleAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterFunction,
        CancellationToken cancellationToken = default,
        Func<Exception>? noneExceptionFactory = null,
        Func<Exception>? multipleExceptionFactory = null)
        where TImplementation : class, TContract
        => (await ReadSingleAsync(filterFunction,
            (repository, token) => repository.QueryManyAsync(filterFunction, token),
            cancellationToken, true, noneExceptionFactory, multipleExceptionFactory).ConfigureAwait(false))!;

    public ValueTask<TContract?> QuerySingleOrDefaultAsync(
        Expression<Func<TContract, bool>> filterFunction,
        CancellationToken cancellationToken = default,
        Func<Exception>? multipleExceptionFactory = null)
        => ReadSingleAsync(filterFunction,
            (repository, token) => repository.QueryManyAsync(filterFunction, token),
            cancellationToken, false, null, multipleExceptionFactory);

    public ValueTask<TImplementation?> QuerySingleOrDefaultAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterFunction,
        CancellationToken cancellationToken = default,
        Func<Exception>? multipleExceptionFactory = null)
        where TImplementation : class, TContract
        => ReadSingleAsync(filterFunction,
            (repository, token) => repository.QueryManyAsync(filterFunction, token),
            cancellationToken, false, null, multipleExceptionFactory);

    private async ValueTask<TItem?> ReadSingleAsync<TItem>(Expression<Func<TItem, bool>> expression,
        Func<IRepository<TContract>, CancellationToken, IAsyncEnumerable<TItem>> endpointQuery,
        CancellationToken cancellationToken, bool required,
        Func<Exception>? noneExceptionFactory, Func<Exception>? multipleExceptionFactory)
        where TItem : class, TContract
    {
        await using var enumerator = QueryManyInternalAsync(expression, endpointQuery, cancellationToken, limit: 2)
            .GetAsyncEnumerator(cancellationToken);
        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
        {
            if (!required) return null;
            throw CreateCardinalityException(noneExceptionFactory, RepositoryQueryCardinalityException.NoMatches);
        }

        var single = enumerator.Current;
        if (await enumerator.MoveNextAsync().ConfigureAwait(false))
            throw CreateCardinalityException(multipleExceptionFactory, RepositoryQueryCardinalityException.MultipleMatches);
        return single;
    }

    private async ValueTask<TContract?> ReadExactCoreAsync(
        string storageKey,
        bool forcePeerRead,
        bool datasetIsDirty,
        ResilientDirtyKey? dirtyKey,
        CancellationToken cancellationToken)
    {
        EndpointReadResult preferredRead;
        ResilientEnvelopeMetadata preferredMetadata;
        var preferredGate = GetKeyGate(storageKey);
        await preferredGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            preferredRead = await ReadEndpointByStorageKeyAsync(
                    _preferred,
                    ResilientEndpoint.Preferred,
                    storageKey,
                    cancellationToken)
                .ConfigureAwait(false);
            preferredMetadata = ReadMetadata(preferredRead.Entity);
        }
        finally
        {
            preferredGate.Release();
        }

        if (forcePeerRead
            && GetMutationAuthority(storageKey) == MutationAuthority.PreferredWritable
            && !datasetIsDirty
            && dirtyKey is not null
            && dirtyKey.RevisionTimestampUtcMicroseconds > 0
            && preferredRead.State == EndpointReadState.Found
            && preferredMetadata.RevisionTimestampUtcMicroseconds
                >= dirtyKey.RevisionTimestampUtcMicroseconds)
        {
            await _synchronizationStateStore.MarkStorageKeySynchronizedAsync(
                    _policy.DatasetId,
                    storageKey,
                    dirtyKey.Checkpoint,
                    cancellationToken)
                .ConfigureAwait(false);
            return preferredMetadata.IsTombstone ? null : preferredRead.Entity;
        }

        if (!forcePeerRead && preferredRead.State == EndpointReadState.Found)
        {
            return preferredMetadata.IsTombstone ? null : preferredRead.Entity;
        }

        var peerRead = await ReadEndpointByStorageKeyAsync(
                _peer,
                ResilientEndpoint.Peer,
                storageKey,
                cancellationToken)
            .ConfigureAwait(false);
        if (preferredRead.State == EndpointReadState.Unavailable
            && peerRead.State == EndpointReadState.Unavailable)
        {
            throw new ResilientRepositoryAvailabilityException(
                ResilientRepositoryOperation.Read,
                storageKey,
                isPartialResult: false,
                preferredRead.Failure,
                peerRead.Failure);
        }

        TContract? selected;
        var preferredIsCurrent = preferredRead.State != EndpointReadState.Unavailable;
        if (peerRead.State != EndpointReadState.Found)
        {
            selected = preferredRead.State == EndpointReadState.Found && !preferredMetadata.IsTombstone
                ? preferredRead.Entity
                : null;
            if (peerRead.State == EndpointReadState.Missing
                && preferredRead.State == EndpointReadState.Found
                && GetMutationAuthority(storageKey) == MutationAuthority.PeerAuthoritativeReadOnly)
            {
                preferredIsCurrent = false;
                ReportPeerAuthorityInvariant(
                    storageKey,
                    preferredMetadata,
                    peerRead.State,
                    ResilientEnvelopeMetadata.Empty,
                    ResilientRepositoryOperation.Read);
            }
        }
        else if (preferredRead.State != EndpointReadState.Found)
        {
            var restored = await RestorePreferredOrDetachAsync(
                    peerRead.Entity!,
                    ReadMetadata(peerRead.Entity),
                    storageKey,
                    cancellationToken)
                .ConfigureAwait(false);
            selected = restored.Entity;
            preferredIsCurrent = restored.PreferredIsCurrent;
        }
        else
        {
            var peerMetadata = ReadMetadata(peerRead.Entity);
            if (preferredMetadata.RevisionTimestampUtcMicroseconds
                == peerMetadata.RevisionTimestampUtcMicroseconds
                && preferredMetadata.IsTombstone != peerMetadata.IsTombstone)
            {
                throw new InvalidDataException(
                    $"Storage key '{storageKey}' has the same revision timestamp with conflicting tombstone state.");
            }

            if (peerMetadata.RevisionTimestampUtcMicroseconds
                > preferredMetadata.RevisionTimestampUtcMicroseconds)
            {
                var restored = await RestorePreferredOrDetachAsync(
                        peerRead.Entity!,
                        peerMetadata,
                        storageKey,
                        cancellationToken)
                    .ConfigureAwait(false);
                selected = restored.Entity;
                preferredIsCurrent = restored.PreferredIsCurrent;
            }
            else
            {
                selected = preferredMetadata.IsTombstone ? null : preferredRead.Entity;
                if (preferredMetadata.RevisionTimestampUtcMicroseconds
                        > peerMetadata.RevisionTimestampUtcMicroseconds
                    && GetMutationAuthority(storageKey) == MutationAuthority.PeerAuthoritativeReadOnly)
                {
                    preferredIsCurrent = false;
                    ReportPeerAuthorityInvariant(
                        storageKey,
                        preferredMetadata,
                        peerRead.State,
                        peerMetadata,
                        ResilientRepositoryOperation.Read);
                }
            }
        }

        if (dirtyKey is not null
            && peerRead.State != EndpointReadState.Unavailable
            && preferredIsCurrent)
        {
            await _synchronizationStateStore.MarkStorageKeySynchronizedAsync(
                    _policy.DatasetId,
                    storageKey,
                    dirtyKey.Checkpoint,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return selected;
    }

    private async ValueTask<PreferredRestoreResult> RestorePreferredOrDetachAsync(
        TContract peerEntity,
        ResilientEnvelopeMetadata peerMetadata,
        string storageKey,
        CancellationToken cancellationToken)
    {
        var preferredGate = GetKeyGate(storageKey);
        await preferredGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var preferredRead = await ReadEndpointByStorageKeyAsync(
                    _preferred,
                    ResilientEndpoint.Preferred,
                    storageKey,
                    cancellationToken)
                .ConfigureAwait(false);
            if (preferredRead.State == EndpointReadState.Unavailable)
            {
                return new PreferredRestoreResult(
                    peerMetadata.IsTombstone ? null : CreateApplicationCopy(peerEntity, storageKey),
                    PreferredIsCurrent: false);
            }

            if (preferredRead.State == EndpointReadState.Found)
            {
                var currentMetadata = ReadMetadata(preferredRead.Entity);
                if (currentMetadata.RevisionTimestampUtcMicroseconds
                    >= peerMetadata.RevisionTimestampUtcMicroseconds)
                {
                    if (currentMetadata.RevisionTimestampUtcMicroseconds
                            == peerMetadata.RevisionTimestampUtcMicroseconds
                        && currentMetadata.IsTombstone != peerMetadata.IsTombstone)
                    {
                        throw new InvalidDataException(
                            $"Storage key '{storageKey}' has the same revision timestamp with conflicting tombstone state.");
                    }

                    return new PreferredRestoreResult(
                        currentMetadata.IsTombstone ? null : preferredRead.Entity,
                        PreferredIsCurrent: true);
                }

                if (GetMutationAuthority(storageKey) == MutationAuthority.PreferredWritable)
                {
                    throw new ResilientRevisionConflictException(
                        storageKey,
                        currentMetadata.RevisionTimestampUtcMicroseconds,
                        peerMetadata.RevisionTimestampUtcMicroseconds);
                }
            }

            if (!_policy.RestorePreferredOnFallback)
            {
                return new PreferredRestoreResult(
                    peerMetadata.IsTombstone ? null : CreateApplicationCopy(peerEntity, storageKey),
                    PreferredIsCurrent: false);
            }

            var candidate = PrepareStagedCopy(peerEntity, preferredRead.Entity, storageKey);
            var inboundMetadata = peerMetadata with
            {
                PendingMutationId = Guid.Empty,
                PendingMutationKind = PendingMutationKind.None
            };
            var canonical = await SaveWithMetadataAsync(
                    _preferredMetadataRepository,
                    candidate,
                    GetExistingEnvelopeCacheKey(
                        preferredRead.Entity,
                        ResilientEndpoint.Preferred,
                        storageKey),
                    inboundMetadata,
                    ResilientEndpoint.Preferred,
                    ResilientRepositoryOperation.Synchronize,
                    storageKey,
                    cancellationToken,
                    new InterfaceDB.Repositories.Envelopes.EnvelopeWriteCondition(
                        preferredRead.Entity?.Envelope?.RevisionTimestampUtcMicroseconds ?? 0,
                        InterfaceDB.Repositories.Envelopes.EnvelopeRevisionAction.Import,
                        peerMetadata.RevisionTimestampUtcMicroseconds))
                .ConfigureAwait(false);
            return new PreferredRestoreResult(
                inboundMetadata.IsTombstone ? null : canonical,
                PreferredIsCurrent: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            ReportFailure(
                ResilientEndpoint.Preferred,
                ResilientRepositoryOperation.Synchronize,
                storageKey,
                exception);
            return new PreferredRestoreResult(
                peerMetadata.IsTombstone ? null : CreateApplicationCopy(peerEntity, storageKey),
                PreferredIsCurrent: false);
        }
        finally
        {
            preferredGate.Release();
        }
    }

    private IAsyncEnumerable<TItem> QueryManyInternalAsync<TItem>(Expression<Func<TItem, bool>> expression,
        Func<IRepository<TContract>, CancellationToken, IAsyncEnumerable<TItem>> endpointQuery,
        CancellationToken cancellationToken, int limit = int.MaxValue)
        where TItem : class, TContract
    {
        if (MarkerQueries<TContract>.IsSearch(expression))
            return MarkerQueries<TContract>.Stream(this, expression, cancellationToken, limit);
        SearchIndexMetadata.ValidateFilter<TContract, TItem>(expression);
        return ReadMatchesAsync(expression, endpointQuery, limit, cancellationToken);
    }

    ValueTask<IReadOnlyList<TItem>>? ICompositionQuerySnapshot<TContract>.TryReadSnapshotAsync<TItem>(
        Expression<Func<TItem, bool>> expression, CancellationToken token)
    {
        if (CompositionOptions is null || MarkerQueries<TContract>.IsSearch(expression)) return null;
        SearchIndexMetadata.ValidateFilter<TContract, TItem>(expression);
        return ReadCompositionAsync(PrepareFilter(expression), token, expression: expression);
    }

    private Func<TItem, bool> PrepareFilter<TItem>(Expression<Func<TItem, bool>> expression)
        where TItem : class, TContract
    {
        ThrowIfDisposed();
        ValidatePredicate(expression);
        ((ISearchContext<TContract>)this).ValidateRead(typeof(TItem));
        return SearchPredicateCompiler<TItem>.Compile(expression);
    }

    private async IAsyncEnumerable<TItem> ReadMatchesAsync<TItem>(Expression<Func<TItem, bool>> expression,
        Func<IRepository<TContract>, CancellationToken, IAsyncEnumerable<TItem>> endpointQuery,
        int limit, [EnumeratorCancellation] CancellationToken cancellationToken)
        where TItem : class, TContract
    {
        var filter = PrepareFilter(expression);
        if (CompositionOptions is not null)
        {
            foreach (var item in await ReadCompositionAsync(filter, cancellationToken, expression: expression, limit: limit).ConfigureAwait(false))
            { cancellationToken.ThrowIfCancellationRequested(); yield return item; }
            yield break;
        }
        var revisionCheckMode = GetRevisionCheckMode(storageKey: null);
        var compareAll = revisionCheckMode == RevisionCheckMode.AlwaysCompare;
        if (revisionCheckMode == RevisionCheckMode.WhenInvalidated)
        {
            // Only this policy needs the stable list of keys across asynchronous refreshes.
            var pending = await _synchronizationStateStore
                .GetAsync(_policy.DatasetId, cancellationToken).ConfigureAwait(false);
            compareAll = pending.IsDatasetDirty;
            if (!compareAll)
            {
                foreach (var key in pending.DirtyStorageKeys.Keys)
                    await QueryFirstByStorageKeyAsync(key, cancellationToken).ConfigureAwait(false);
            }
        }

        if (!compareAll)
        {
            var preferred = await ReadEndpointQueryListAsync(
                    _preferred,
                    ResilientEndpoint.Preferred,
                    endpointQuery,
                    cancellationToken)
                .ConfigureAwait(false);
            if (preferred.Failure is null)
            {
                var yieldedPreferred = false;
                foreach (var item in preferred.Items)
                {
                    if (!ReadMetadata(item).IsTombstone && filter(item))
                    {
                        yieldedPreferred = true;
                        var storageKey = GetRequiredStorageKey(item);
                        yield return CreateApplicationCopy(item, storageKey);
                    }
                }

                if (yieldedPreferred)
                {
                    yield break;
                }
            }

            var peer = await ReadEndpointQueryListAsync(
                    _peer,
                    ResilientEndpoint.Peer,
                    endpointQuery,
                    cancellationToken)
                .ConfigureAwait(false);
            if (peer.Failure is not null)
            {
                if (preferred.Failure is null)
                {
                    // The preferred endpoint produced a complete (empty) result. Preserve
                    // offline continuity when the peer cannot be consulted for fallbacks.
                    yield break;
                }

                throw new ResilientRepositoryAvailabilityException(
                    ResilientRepositoryOperation.Read,
                    storageKey: null,
                    isPartialResult: preferred.Items.Count > 0 || peer.Items.Count > 0,
                    preferred.Failure,
                    peer.Failure);
            }

            var seenStorageKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in peer.Items)
            {
                var storageKey = GetRequiredStorageKey(item);
                if (!seenStorageKeys.Add(storageKey))
                {
                    continue;
                }

                if (preferred.Failure is null)
                {
                    var reconciled = await QueryFirstByStorageKeyAsync(storageKey, cancellationToken)
                        .ConfigureAwait(false);
                    if (reconciled is TItem typedReconciled && filter(typedReconciled))
                    {
                        yield return typedReconciled;
                    }

                    continue;
                }

                if (!ReadMetadata(item).IsTombstone && filter(item))
                {
                    yield return CreateApplicationCopy(item, storageKey);
                }
            }

            yield break;
        }

        var preferredCandidates = await ReadEndpointListAsync<TContract>(
                _preferred,
                ResilientEndpoint.Preferred,
                cancellationToken)
            .ConfigureAwait(false);
        var peerCandidates = await ReadEndpointListAsync<TContract>(
                _peer,
                ResilientEndpoint.Peer,
                cancellationToken)
            .ConfigureAwait(false);
        if (preferredCandidates.Failure is not null && peerCandidates.Failure is not null)
        {
            throw new ResilientRepositoryAvailabilityException(
                ResilientRepositoryOperation.Read,
                storageKey: null,
                isPartialResult: preferredCandidates.Items.Count > 0 || peerCandidates.Items.Count > 0,
                preferredCandidates.Failure,
                peerCandidates.Failure);
        }

        var storageKeys = preferredCandidates.Items
            .Concat(peerCandidates.Items)
            .Select(GetRequiredStorageKey)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        foreach (var storageKey in storageKeys)
        {
            var selected = await QueryFirstByStorageKeyAsync(storageKey, cancellationToken)
                .ConfigureAwait(false);
            if (selected is TItem typed && filter(typed))
            {
                yield return typed;
            }
        }

        // Broad reads may serve a complete preferred cache while the peer is offline. Only an
        // explicit successful synchronization pass clears a dataset-wide invalidation.
    }

    private async ValueTask<TItem?> QueryFirstInternalAsync<TItem>(Expression<Func<TItem, bool>> expression,
        Func<IRepository<TContract>, CancellationToken, ValueTask<TItem?>> preferredQuery,
        Func<IRepository<TContract>, CancellationToken, IAsyncEnumerable<TItem>> endpointQuery,
        CancellationToken cancellationToken)
        where TItem : class, TContract
    {
        ThrowIfDisposed();
        if (MarkerQueries<TContract>.IsSearch(expression))
            return await MarkerQueries<TContract>.FirstAsync(this, expression, cancellationToken).ConfigureAwait(false);
        ValidatePredicate(expression);
        ((ISearchContext<TContract>)this).ValidateRead(typeof(TItem));
        var revisionCheckMode = GetRevisionCheckMode(storageKey: null);
        var usePreferredFirstFastPath = CompositionOptions is null && revisionCheckMode == RevisionCheckMode.PreferredOnly;
        if (CompositionOptions is null && revisionCheckMode == RevisionCheckMode.WhenInvalidated)
        {
            var summary = await _synchronizationStateStore
                .GetSummaryAsync(_policy.DatasetId, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            usePreferredFirstFastPath = !summary.HasPendingChanges;
        }

        if (usePreferredFirstFastPath)
        {
            var preferred = await ReadEndpointFirstAsync(
                    _preferred,
                    ResilientEndpoint.Preferred,
                    preferredQuery,
                    cancellationToken)
                .ConfigureAwait(false);
            if (preferred.Failure is null
                && preferred.Item is not null
                && !ReadMetadata(preferred.Item).IsTombstone)
            {
                var storageKey = GetRequiredStorageKey(preferred.Item);
                return CreateApplicationCopy(preferred.Item, storageKey);
            }
        }

        // Missing/tombstoned preferred results still need normal peer fallback. Dirty and
        // always-compare modes retain the complete reconciliation path by design.
        await foreach (var item in ReadMatchesAsync(expression, endpointQuery, 1, cancellationToken).ConfigureAwait(false))
        {
            return item;
        }

        return null;
    }

    private async ValueTask<EndpointReadResult> ReadEndpointByStorageKeyAsync(
        IRepository<TContract> repository,
        ResilientEndpoint endpoint,
        string storageKey,
        CancellationToken cancellationToken)
    {
        try
        {
            var entity = await repository
                .QueryFirstByStorageKeyAsync(storageKey, cancellationToken)
                .ConfigureAwait(false);
            if (entity is null)
            {
                return new EndpointReadResult(EndpointReadState.Missing, null, null);
            }

            var actualStorageKey = GetRequiredStorageKey(entity);
            if (!string.Equals(actualStorageKey, storageKey, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"The {endpoint} endpoint returned logical key '{actualStorageKey}' "
                    + $"for requested key '{storageKey}'.");
            }

            return new EndpointReadResult(EndpointReadState.Found, entity, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            ReportFailure(endpoint, ResilientRepositoryOperation.Read, storageKey, exception);
            return new EndpointReadResult(EndpointReadState.Unavailable, null, exception);
        }
    }

    private async ValueTask<EndpointListResult<TItem>> ReadEndpointListAsync<TItem>(
        IRepository<TContract> repository,
        ResilientEndpoint endpoint,
        CancellationToken cancellationToken)
        where TItem : class, TContract
    {
        var items = new List<TItem>();
        try
        {
            await foreach (var item in repository
                               .QueryManyAsync<TItem>(static _ => true, cancellationToken)
                               .ConfigureAwait(false))
            {
                if (items.Count >= _policy.MaximumSynchronizationScanItems)
                {
                    throw new InvalidDataException(
                        $"The endpoint scan exceeded {_policy.MaximumSynchronizationScanItems} items.");
                }

                items.Add(item);
            }

            return new EndpointListResult<TItem>(items, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            ReportFailure(endpoint, ResilientRepositoryOperation.Read, storageKey: null, exception);
            return new EndpointListResult<TItem>(items, exception);
        }
    }

    private async ValueTask<EndpointFirstResult<TItem>> ReadEndpointFirstAsync<TItem>(
        IRepository<TContract> repository,
        ResilientEndpoint endpoint,
        Func<IRepository<TContract>, CancellationToken, ValueTask<TItem?>> query,
        CancellationToken cancellationToken)
        where TItem : class, TContract
    {
        try
        {
            var item = await query(repository, cancellationToken).ConfigureAwait(false);
            return new EndpointFirstResult<TItem>(item, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            ReportFailure(endpoint, ResilientRepositoryOperation.Read, storageKey: null, exception);
            return new EndpointFirstResult<TItem>(null, exception);
        }
    }

    private async ValueTask<EndpointListResult<TItem>> ReadEndpointQueryListAsync<TItem>(
        IRepository<TContract> repository,
        ResilientEndpoint endpoint,
        Func<IRepository<TContract>, CancellationToken, IAsyncEnumerable<TItem>> query,
        CancellationToken cancellationToken)
        where TItem : class, TContract
    {
        var items = new List<TItem>();
        try
        {
            await foreach (var item in query(repository, cancellationToken).ConfigureAwait(false))
            {
                if (items.Count >= _policy.MaximumSynchronizationScanItems)
                {
                    throw new InvalidDataException(
                        $"The endpoint query exceeded {_policy.MaximumSynchronizationScanItems} items.");
                }

                items.Add(item);
            }

            return new EndpointListResult<TItem>(items, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            ReportFailure(endpoint, ResilientRepositoryOperation.Read, storageKey: null, exception);
            return new EndpointListResult<TItem>(items, exception);
        }
    }

    private RevisionCheckMode GetRevisionCheckMode(string? storageKey)
    {
        var mode = _policy.GetRevisionCheckMode(storageKey);
        return Enum.IsDefined(mode)
            ? mode
            : throw new InvalidOperationException(
                "The resilient repository policy returned an invalid revision-check mode.");
    }

    private static void ValidateStorageKey(string storageKey)
    {
        if (string.IsNullOrWhiteSpace(storageKey) || storageKey.Length > MaximumStorageKeyLength)
        {
            throw new ArgumentException(
                $"A storage key between 1 and {MaximumStorageKeyLength} characters is required.",
                nameof(storageKey));
        }
    }

    private static Exception CreateCardinalityException(
        Func<Exception>? exceptionFactory,
        Func<Exception> defaultFactory)
    {
        var exception = (exceptionFactory ?? defaultFactory)();
        return exception
            ?? throw new InvalidOperationException("A repository query exception factory returned null.");
    }

    private enum EndpointReadState
    {
        Found,
        Missing,
        Unavailable
    }

    private readonly record struct EndpointReadResult(
        EndpointReadState State,
        TContract? Entity,
        Exception? Failure);

    private readonly record struct EndpointListResult<TItem>(
        IReadOnlyList<TItem> Items,
        Exception? Failure);

    private readonly record struct EndpointFirstResult<TItem>(
        TItem? Item,
        Exception? Failure);

    private readonly record struct PreferredRestoreResult(
        TContract? Entity,
        bool PreferredIsCurrent);
}
