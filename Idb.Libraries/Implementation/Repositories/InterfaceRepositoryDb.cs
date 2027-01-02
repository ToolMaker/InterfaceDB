// Copyright (c) 2025-2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Repositories.Reporting;

namespace InterfaceDB.Repositories;

/// <summary>
/// Repository facade that delegates persistence operations to the injected <see cref="IIndexManager{TContract}"/>.
/// </summary>
/// <typeparam name="TContract">Contract interface serviced by this repository.</typeparam>
public sealed partial class InterfaceRepositoryDb<TContract> : IMultiIndexSource<TContract>, ISearchContext<TContract>, IPageViewSource, IVisibleIndexPageSource<TContract>, IEnvelopeMetadataRepository<TContract>, IConditionalBatchStager<TContract>, IEnvelopeImportRepository<TContract>, IRepositoryNotifications<TContract>, IRevisionEditingRepository<TContract>, IRelationshipParticipant<TContract>, IReportSource<TContract>, IRepositoryReadProfile, IReadResultOwnership, IIndexedCandidateSource<TContract>, ILocalMutationSource, IRevisionFloor, IDisposable
    where TContract : class, IStoredContract<TContract>
{
    private readonly IIndexManager<TContract> _indexManager;
    private readonly RepositoryChanges<TContract> _changes;
    private readonly IMultiIndexSource<TContract>? _multiIndex;
    bool ISearchContext<TContract>.HasSelectiveAccess(Expression<Func<TContract, bool>> predicate, int limit)
        => _multiIndex is ISearchContext<TContract> context && context.HasSelectiveAccess(predicate, limit);
    bool ISearchContext<TContract>.HasDenseWord(string property, string word, OrderField[] order, int size, int maximum)
        => _multiIndex is ISearchContext<TContract> context && context.HasDenseWord(property, word, order, size, maximum);
    bool IPageViewSource.HasOrderedView => _multiIndex is IPageViewSource { HasOrderedView: true };
    PageView IPageViewSource.CurrentView() => (_multiIndex as IPageViewSource
        ?? throw new NotSupportedException("No committed index view is available.")).CurrentView();
    SearchIndexServices ISearchContext<TContract>.SearchServices
        => (_indexManager as ISearchContext<TContract>)?.SearchServices ?? SearchIndexServices.Default;

    IAsyncEnumerable<IMultiIndexResult<TContract>>? IVisibleIndexPageSource<TContract>.TryReadPage(
        MultiIndexQuery<TContract> query, IReadOnlySet<string> visible, int inventoryCount,
        Func<bool> isCurrent, CancellationToken token)
        => ((IRepositoryReadProfile)this).SupportsDetachedReads
            ? (_multiIndex as IVisibleIndexPageSource<TContract>)?.TryReadPage(query, visible, inventoryCount, isCurrent, token)
            : null;

    public IAsyncMultiIndexEnumerable<TContract> SearchIndexesAsync(MultiIndexQuery<TContract> query,
        CancellationToken cancellationToken = default) =>
        _changes.Page((_multiIndex ?? throw new NotSupportedException("This index manager does not support multi-index queries."))
            .SearchIndexesAsync(query, cancellationToken));
    private readonly IRelationshipIndexProvider<TContract>? _relationshipIndexes;
    private readonly string _registration;

    RelationshipEndpoint<TContract> IRelationshipParticipant<TContract>.Bind(string registration)
    {
        if (!string.Equals(_registration, registration, StringComparison.Ordinal)
            || _relationshipIndexes is null || !ReferenceEquals(_relationshipIndexes.Owner, _envelopeRepository))
            throw new NotSupportedException("The selected registration does not expose a matching local relationship owner.");
        return new(_relationshipIndexes, _storagePolicy);
    }

    private readonly ContractRepositoryType _repositoryType;
    private readonly StoragePolicy _storagePolicy;
    private readonly IEnvelopeMetadataStager<TContract> _envelopeMetadataStager;
    private readonly IEnvelopeRepository<TContract> _envelopeRepository;
    private readonly RepositoryNotificationHub<TContract>? _notifications;
    private readonly Func<TContract, CancellationToken, ValueTask<TContract>>? _observedSave;
    private readonly Func<IEnumerable<TContract>, CancellationToken, ValueTask<IReadOnlyList<TContract>>>? _observedBatch;
    private readonly Func<TContract, CancellationToken, ValueTask<bool>>? _observedDelete;

    public InterfaceRepositoryDb(
        IIndexManager<TContract> indexManager,
        IDbContractConfigDto<TContract> contractConfig,
        StoragePolicy storagePolicy,
        IEnvelopeLifecycle<TContract> envelopeLifecycle,
        IEnvelopeRepository<TContract> envelopeRepository,
        StorageDurabilityMode commitDurability)
        : this(indexManager, contractConfig, storagePolicy, envelopeLifecycle, envelopeRepository, commitDurability,
            ObjectChangeTrackerFactory<TContract>.Default) { }

    internal InterfaceRepositoryDb(
        IIndexManager<TContract> indexManager,
        IDbContractConfigDto<TContract> contractConfig,
        StoragePolicy storagePolicy,
        IEnvelopeLifecycle<TContract> envelopeLifecycle,
        IEnvelopeRepository<TContract> envelopeRepository,
        StorageDurabilityMode commitDurability,
        IObjectChangeTrackerFactory<TContract>? changes)
    {
        _changes = new(this, changes);
        _indexManager = indexManager ?? throw new ArgumentNullException(nameof(indexManager));
        if (contractConfig is null)
        {
            throw new ArgumentNullException(nameof(contractConfig));
        }

        _multiIndex = indexManager as IMultiIndexSource<TContract>;
        _relationshipIndexes = indexManager as IRelationshipIndexProvider<TContract>;
        _registration = (string.IsNullOrWhiteSpace(contractConfig.EnvelopeDICacheKey)
            ? contractConfig.ContractName : contractConfig.EnvelopeDICacheKey)?.Trim() ?? string.Empty;
        RunningVersion = contractConfig.ActiveVersion;
        _repositoryType = contractConfig.RepositoryType is ContractRepositoryType.None
            ? ContractRepositoryType.FileSystem
            : contractConfig.RepositoryType;
        _storagePolicy = storagePolicy ?? throw new ArgumentNullException(nameof(storagePolicy));
        if (InterfaceDB.Engine.Diagnostics.DatabaseTelemetryOperation.IsEnabled(storagePolicy.Telemetry))
            _indexManager = new InterfaceDB.Engine.Diagnostics.TelemetryIndexManager<TContract>(_indexManager, storagePolicy.Telemetry!);
        ArgumentNullException.ThrowIfNull(envelopeLifecycle);
        _envelopeMetadataStager = envelopeLifecycle as IEnvelopeMetadataStager<TContract>
            ?? throw new InvalidOperationException(
                $"The configured envelope lifecycle for '{typeof(TContract).FullName}' does not support internal metadata staging.");
        _envelopeRepository = envelopeRepository ?? throw new ArgumentNullException(nameof(envelopeRepository));
        if (storagePolicy.RepositoryNotifications is { } notificationOptions)
        {
            _notifications = new(envelopeRepository, notificationOptions, _indexManager.InitializeAsync,
                storagePolicy.Telemetry, storagePolicy.CaptureSerializedIndexValues);
            _observedSave = _indexManager.SaveAsync;
            _observedBatch = _indexManager.SaveManyAsync;
            _observedDelete = _indexManager.DeleteAsync;
        }
        if (!Enum.IsDefined(commitDurability))
        {
            throw new ArgumentOutOfRangeException(nameof(commitDurability));
        }

        CommitDurability = commitDurability;

        var contractType = typeof(TContract);
        if (!contractType.IsInterface)
        {
            throw new InvalidOperationException($"InterfaceDb requires TContract to be an interface. Found '{contractType.FullName}'.");
        }

        if (!Attribute.IsDefined(contractType, typeof(StorageScopeAttribute), inherit: false))
        {
            throw new InvalidOperationException($"Contract '{contractType.FullName}' must be decorated with [StorageScope].");
        }
    }

    public ContractRepositoryType RepositoryType => _repositoryType;
    RepositoryPlacement IRepositoryReadProfile.Placement => RepositoryType == ContractRepositoryType.Remote
        ? RepositoryPlacement.Remote : RepositoryPlacement.Local;
    StorageObjectCacheMode? IRepositoryReadProfile.ObjectCacheMode => _storagePolicy.ObjectCacheMode;
    MemoryWriteMode? IRepositoryReadProfile.MemoryWrites =>
        (_envelopeRepository as IMemoryRepositoryControl<TContract>)?.Mode;
    Guid? IRepositoryReadProfile.MemorySnapshotId =>
        (_envelopeRepository as IMemoryRepositoryControl<TContract>)?.SnapshotId;
    // An additional local provider must opt in through its envelope adapter.
    // A remote connection must always run its own authorization checks.
    bool IRepositoryReadProfile.SupportsDetachedReads => RepositoryType is ContractRepositoryType.FileSystem
        or ContractRepositoryType.SegmentCore or ContractRepositoryType.AtlasCore or ContractRepositoryType.Memory
        || (RepositoryType != ContractRepositoryType.Remote && _envelopeRepository is
            IRepositoryReadProfile { Placement: RepositoryPlacement.Local, SupportsDetachedReads: true });
    bool IReadResultOwnership.TransfersReadOwnership =>
        _indexManager is IReadResultOwnership { TransfersReadOwnership: true };
    long? ILocalMutationSource.MutationGeneration => ((IRepositoryReadProfile)this).SupportsDetachedReads
        ? (_indexManager as ILocalMutationSource)?.MutationGeneration : null;

    IAsyncEnumerable<TContract>? IIndexedCandidateSource<TContract>.TryQueryCandidates(
        Expression<Func<TContract, bool>> predicate, IReadOnlyCollection<string> orderedPhysicalKeys, CancellationToken token)
        => ((IRepositoryReadProfile)this).SupportsDetachedReads
            ? (_indexManager as IIndexedCandidateSource<TContract>)?.TryQueryCandidates(predicate, orderedPhysicalKeys, token)
            : null;

    public string? RunningVersion { get; }

    public RetainedVersionCapability RetainedVersions => (_envelopeRepository as IRetainedVersionStore<TContract>)?.RetainedVersions
        ?? new(false, "This provider does not support retained editing.");
    public RetainedVersionStatistics RetentionStatistics => (_envelopeRepository as IRetainedVersionStore<TContract>)?.RetentionStatistics
        ?? new(0, 0, 0, 0, 0, 0, 0);
    public async ValueTask<IRevisionEditSession<TContract>> BeginEditAsync(string physicalKey, CancellationToken cancellationToken = default)
    {
        if (_envelopeRepository is not IRetainedVersionStore<TContract> editing || !editing.RetainedVersions.Supported)
            throw new NotSupportedException(RetainedVersions.Limitation);
        ((ISearchContext<TContract>)this).ValidateRead();
        await _indexManager.InitializeAsync(cancellationToken).ConfigureAwait(false);
        return await editing.BeginEditAsync(physicalKey, SaveAsync, cancellationToken).ConfigureAwait(false);
    }

    public StorageDurabilityMode CommitDurability { get; }
    public IStorageCommitBarrier? CommitBarrier => _envelopeRepository as IStorageCommitBarrier;
    long IRevisionFloor.ReadRevisionFloor() => _envelopeRepository.ReaderAndWriter.Writer is IRevisionFloor floor
        ? floor.ReadRevisionFloor() : throw new NotSupportedException("This repository has no persistent revision floor.");

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
        => _indexManager.InitializeAsync(cancellationToken);

    public ValueTask<TContract> SaveAsync(
        TContract entityToSave,
        CancellationToken cancellationToken = default)
    {
        return _changes.SavedAsync(_notifications is null
            ? _indexManager.SaveAsync(entityToSave, cancellationToken)
            : _notifications.SaveAsync(entityToSave, _observedSave!, cancellationToken));
    }

    public ValueTask<TContract> SaveWithExtensionMetadataAsync(
        TContract detachedEntity,
        string? existingEnvelopeCacheKey,
        byte[]? extensionMetadata,
        CancellationToken cancellationToken = default)
        => existingEnvelopeCacheKey is not null
            ? throw new NotSupportedException("Detached updates require an explicit expected revision. Use the EnvelopeWriteCondition overload.")
            : SaveWithExtensionMetadataAsync(detachedEntity, null, extensionMetadata, new EnvelopeWriteCondition(0), cancellationToken);

    public ValueTask<TContract> SaveWithExtensionMetadataAsync(TContract detachedEntity, string? existingEnvelopeCacheKey,
        byte[]? extensionMetadata, EnvelopeWriteCondition condition, CancellationToken cancellationToken = default)
        => SaveWithExtensionMetadataCoreAsync(detachedEntity, existingEnvelopeCacheKey, extensionMetadata, condition, true, cancellationToken);

    public ValueTask<TContract> ImportWithoutNotificationsAsync(TContract detachedEntity, string physicalKey,
        long revision, byte[]? extensionMetadata, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(physicalKey);
        if (revision <= 0) throw new ArgumentOutOfRangeException(nameof(revision));
        return SaveWithExtensionMetadataCoreAsync(detachedEntity, physicalKey, extensionMetadata,
            new EnvelopeWriteCondition(0, EnvelopeRevisionAction.Import, revision, ExpectedMissing: true)
                { QuietImport = true }, false, cancellationToken);
    }

    private async ValueTask<TContract> SaveWithExtensionMetadataCoreAsync(TContract detachedEntity, string? existingEnvelopeCacheKey,
        byte[]? extensionMetadata, EnvelopeWriteCondition condition, bool publishNotifications, CancellationToken cancellationToken)
    {
        await StageConditionalAsync(detachedEntity, existingEnvelopeCacheKey, extensionMetadata, condition, cancellationToken).ConfigureAwait(false);
        return _changes.Attach(_notifications is null
            ? await _indexManager.SaveAsync(detachedEntity, cancellationToken).ConfigureAwait(false)
            : await _notifications.SaveAsync(detachedEntity, _observedSave!, cancellationToken, publishNotifications).ConfigureAwait(false));
    }

    ValueTask IConditionalBatchStager<TContract>.StageAsync(TContract value, string key, byte[]? metadata, EnvelopeWriteCondition condition)
        => StageConditionalAsync(value, key, metadata, condition, CancellationToken.None);

    private async ValueTask StageConditionalAsync(TContract detachedEntity, string? existingEnvelopeCacheKey,
        byte[]? extensionMetadata, EnvelopeWriteCondition condition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(detachedEntity);
        cancellationToken.ThrowIfCancellationRequested();
        if (detachedEntity.Envelope is not null) throw new InvalidOperationException("Metadata-aware saves require a detached entity.");
        IObjectEnvelope<TContract>? existing = null;
        if (existingEnvelopeCacheKey is not null && !condition.ExpectedMissing)
        {
            await _envelopeRepository.InitializeAsync(cancellationToken).ConfigureAwait(false);
            if (_envelopeRepository.TryGet(existingEnvelopeCacheKey, out var group))
                existing = group.FirstOrDefault(item => item.EnvelopeCacheKey == existingEnvelopeCacheKey);
            existing ??= await _envelopeRepository.GetPhysicalAsync(existingEnvelopeCacheKey, cancellationToken).ConfigureAwait(false);
            if (existing is null) throw new InvalidOperationException("No active object exists for the supplied physical key.");
        }
        var staged = _envelopeMetadataStager.Stage(detachedEntity, existingEnvelopeCacheKey, extensionMetadata);
        if (existing is not null) staged.Location = existing.Location;
        EnvelopeWriteCoordinator<TContract>.SetCondition(staged, condition);
    }

    public async ValueTask<IReadOnlyList<TContract>> SaveManyAsync(
        IEnumerable<TContract> entitiesToSave,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entitiesToSave);

        var materialized = entitiesToSave as IReadOnlyList<TContract> ?? entitiesToSave.ToArray();
        if (materialized.Count == 0)
        {
            return Array.Empty<TContract>();
        }

        return _changes.SavedMany(_notifications is null
            ? await _indexManager.SaveManyAsync(materialized, cancellationToken).ConfigureAwait(false)
            : await _notifications.SaveManyAsync(materialized, _observedBatch!, cancellationToken).ConfigureAwait(false));
    }

    public ValueTask<bool> DeleteAsync(
        TContract entityToDelete,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entityToDelete);
        return _notifications is null
            ? _indexManager.DeleteAsync(entityToDelete, cancellationToken)
            : _notifications.DeleteAsync(entityToDelete, _observedDelete!, cancellationToken);
    }

    public async ValueTask<TContract?> QueryAsync(
        Expression<Func<TContract, bool>> filterFunction,
        CancellationToken cancellationToken = default)
        => await QueryFirstAsync(filterFunction, cancellationToken).ConfigureAwait(false) ;

    public async ValueTask<TImplementation?> QueryAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterFunction,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract
        => await QueryFirstAsync(filterFunction, cancellationToken).ConfigureAwait(false) ;

    public bool SupportsReportScan => _indexManager is IReportSource<TContract> { SupportsReportScan: true };

    public IAsyncEnumerable<TContract> ScanForReportAsync(CancellationToken cancellationToken = default) =>
        ReportSource.Scan<TContract>(_indexManager, cancellationToken);

    public IAsyncEnumerable<TContract> QueryManyAsync(
        Expression<Func<TContract, bool>> filterFunction,
        CancellationToken cancellationToken = default)
    {
        if (MarkerQueries<TContract>.IsSearch(filterFunction)) return MarkerQueries<TContract>.Stream(this, filterFunction, cancellationToken);
        SearchIndexMetadata.ValidateFilter<TContract, TContract>(filterFunction);
        return _changes.Stream(_indexManager.QueryAsync(filterFunction, cancellationToken));
    }

    public IAsyncEnumerable<TImplementation> QueryManyAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterFunction,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract
    {
        if (MarkerQueries<TContract>.IsSearch(filterFunction)) return MarkerQueries<TContract>.Stream(this, filterFunction, cancellationToken);
        SearchIndexMetadata.ValidateFilter<TContract, TImplementation>(filterFunction);
        return _changes.Stream(_indexManager.QueryAsync(filterFunction, cancellationToken));
    }

    public IAsyncEnumerable<TContract> SearchManyAsync(
        Expression<Func<TContract, bool>> filterExpression,
        CancellationToken cancellationToken = default)
    {
        if (MarkerQueries<TContract>.IsSearch(filterExpression)) return MarkerQueries<TContract>.Stream(this, filterExpression, cancellationToken);
        SearchIndexMetadata.ValidateFilter<TContract, TContract>(filterExpression);
        return _changes.Stream(_indexManager.SearchAsync(filterExpression, cancellationToken));
    }

    public IAsyncEnumerable<TImplementation> SearchManyAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterExpression,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract
    {
        if (MarkerQueries<TContract>.IsSearch(filterExpression)) return MarkerQueries<TContract>.Stream(this, filterExpression, cancellationToken);
        SearchIndexMetadata.ValidateFilter<TContract, TImplementation>(filterExpression);
        return _changes.Stream(_indexManager.SearchAsync(filterExpression, cancellationToken));
    }

    public IAsyncEnumerable<TContract> QueryManyByStorageKeyAsync(
        string storageKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(storageKey))
        {
            throw new ArgumentException("Storage key cannot be null or whitespace.", nameof(storageKey));
        }

        return _changes.Stream(_indexManager.QueryByStorageKeyAsync(storageKey, cancellationToken));
    }

    public async ValueTask<TContract?> QueryFirstAsync(
        Expression<Func<TContract, bool>> filterFunction,
        CancellationToken cancellationToken = default)
    {
        if (MarkerQueries<TContract>.IsSearch(filterFunction))
            return await MarkerQueries<TContract>.FirstAsync(this, filterFunction, cancellationToken).ConfigureAwait(false);
        await foreach (var match in QueryManyAsync(filterFunction, cancellationToken).ConfigureAwait(false))
        {
            return match;
        }

        return null;
    }

    public async ValueTask<TImplementation?> QueryFirstAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterFunction,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract
    {
        if (MarkerQueries<TContract>.IsSearch(filterFunction))
            return await MarkerQueries<TContract>.FirstAsync(this, filterFunction, cancellationToken).ConfigureAwait(false);
        await foreach (var match in QueryManyAsync(filterFunction, cancellationToken).ConfigureAwait(false))
        {
            return match;
        }

        return null;
    }

    public async ValueTask<TContract?> SearchFirstAsync(
        Expression<Func<TContract, bool>> filterExpression,
        CancellationToken cancellationToken = default)
    {
        if (MarkerQueries<TContract>.IsSearch(filterExpression))
            return await MarkerQueries<TContract>.FirstAsync(this, filterExpression, cancellationToken).ConfigureAwait(false);
        await foreach (var match in SearchManyAsync(filterExpression, cancellationToken).ConfigureAwait(false))
        {
            return match;
        }

        return null;
    }

    public async ValueTask<TImplementation?> SearchFirstAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterExpression,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract
    {
        if (MarkerQueries<TContract>.IsSearch(filterExpression))
            return await MarkerQueries<TContract>.FirstAsync(this, filterExpression, cancellationToken).ConfigureAwait(false);
        await foreach (var match in SearchManyAsync(filterExpression, cancellationToken).ConfigureAwait(false))
        {
            return match;
        }

        return null;
    }

    public async ValueTask<TContract?> QueryFirstByStorageKeyAsync(
        string storageKey,
        CancellationToken cancellationToken = default)
    {
        if (_indexManager is IFirstKeyReaderProvider<TContract> { FirstKeyReader: { } reader })
        {
            if (string.IsNullOrWhiteSpace(storageKey))
                throw new ArgumentException("Storage key cannot be null or whitespace.", nameof(storageKey));
            ((ISearchContext<TContract>)this).ValidateRead();
            return _changes.Optional(await reader.ReadFirstAsync(storageKey, cancellationToken).ConfigureAwait(false));
        }
        await foreach (var match in QueryManyByStorageKeyAsync(storageKey, cancellationToken).ConfigureAwait(false))
        {
            return match;
        }

        return null;
    }

    public async ValueTask<TContract> QuerySingleAsync(
        Expression<Func<TContract, bool>> filterFunction,
        CancellationToken cancellationToken = default,
        Func<Exception>? noneExceptionFactory = null,
        Func<Exception>? multipleExceptionFactory = null)
    {
        var matches = MarkerQueries<TContract>.IsSearch(filterFunction)
            ? MarkerQueries<TContract>.Stream(this, filterFunction, cancellationToken, 2)
            : QueryManyAsync(filterFunction, cancellationToken);
        await using var enumerator = matches
            .GetAsyncEnumerator(cancellationToken);

        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
        {
            throw CreateException(
                noneExceptionFactory,
                RepositoryQueryCardinalityException.NoMatches);
        }

        var single = enumerator.Current;
        if (await enumerator.MoveNextAsync().ConfigureAwait(false))
        {
            throw CreateException(
                multipleExceptionFactory,
                RepositoryQueryCardinalityException.MultipleMatches);
        }

        return single;
    }

    public async ValueTask<TImplementation> QuerySingleAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterFunction,
        CancellationToken cancellationToken = default,
        Func<Exception>? noneExceptionFactory = null,
        Func<Exception>? multipleExceptionFactory = null)
        where TImplementation : class, TContract
    {
        var matches = MarkerQueries<TContract>.IsSearch(filterFunction)
            ? MarkerQueries<TContract>.Stream(this, filterFunction, cancellationToken, 2)
            : QueryManyAsync(filterFunction, cancellationToken);
        await using var enumerator = matches
            .GetAsyncEnumerator(cancellationToken);

        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
        {
            throw CreateException(
                noneExceptionFactory,
                RepositoryQueryCardinalityException.NoMatches);
        }

        var single = enumerator.Current;
        if (await enumerator.MoveNextAsync().ConfigureAwait(false))
        {
            throw CreateException(
                multipleExceptionFactory,
                RepositoryQueryCardinalityException.MultipleMatches);
        }

        return single;
    }

    public async ValueTask<TContract?> QuerySingleOrDefaultAsync(
        Expression<Func<TContract, bool>> filterFunction,
        CancellationToken cancellationToken = default,
        Func<Exception>? multipleExceptionFactory = null)
    {
        var matches = MarkerQueries<TContract>.IsSearch(filterFunction)
            ? MarkerQueries<TContract>.Stream(this, filterFunction, cancellationToken, 2)
            : QueryManyAsync(filterFunction, cancellationToken);
        await using var enumerator = matches
            .GetAsyncEnumerator(cancellationToken);

        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
        {
            return null;
        }

        var single = enumerator.Current;
        if (await enumerator.MoveNextAsync().ConfigureAwait(false))
        {
            throw CreateException(
                multipleExceptionFactory,
                RepositoryQueryCardinalityException.MultipleMatches);
        }

        return single;
    }

    public async ValueTask<TImplementation?> QuerySingleOrDefaultAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterFunction,
        CancellationToken cancellationToken = default,
        Func<Exception>? multipleExceptionFactory = null)
        where TImplementation : class, TContract
    {
        var matches = MarkerQueries<TContract>.IsSearch(filterFunction)
            ? MarkerQueries<TContract>.Stream(this, filterFunction, cancellationToken, 2)
            : QueryManyAsync(filterFunction, cancellationToken);
        await using var enumerator = matches
            .GetAsyncEnumerator(cancellationToken);

        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
        {
            return null;
        }

        var single = enumerator.Current;
        if (await enumerator.MoveNextAsync().ConfigureAwait(false))
        {
            throw CreateException(
                multipleExceptionFactory,
                RepositoryQueryCardinalityException.MultipleMatches);
        }

        return single;
    }

    public ValueTask<bool> ExistsAsync(
        TContract entityToCheck,
        CancellationToken cancellationToken = default)
    {
        if (entityToCheck is null)
        {
            throw new ArgumentNullException(nameof(entityToCheck));
        }

        return _indexManager.ExistsAsync(entityToCheck, cancellationToken);
    }

    public IRepositorySubscription SubscribeCreated(Func<TContract, ValueTask> handler,
        Expression<Func<TContract, bool>>? filter = null, CancellationToken lifetime = default,
        Func<ValueTask<bool>>? keepAlive = null, bool receiveOwnWrites = false)
    {
        ArgumentNullException.ThrowIfNull(handler);
        keepAlive = GuardSubscription(filter, keepAlive);
        return RequiredNotifications.Subscribe(RepositoryEventKind.Created, (entity, _) => handler(entity), filter, lifetime, keepAlive, receiveOwnWrites);
    }

    public IRepositorySubscription SubscribeChanged(Func<RepositoryChange<TContract>, ValueTask> handler,
        Expression<Func<TContract, bool>> filter, CancellationToken lifetime = default,
        Func<ValueTask<bool>>? keepAlive = null, bool receiveOwnWrites = false)
    {
        ArgumentNullException.ThrowIfNull(handler); ArgumentNullException.ThrowIfNull(filter);
        keepAlive = GuardSubscription(filter, keepAlive);
        return RequiredNotifications.Subscribe(RepositoryEventKind.Changed,
            (entity, names) => handler(new(entity, names)), filter, lifetime, keepAlive, receiveOwnWrites);
    }

    public IRepositorySubscription SubscribeDeleted(Func<TContract, ValueTask> handler,
        Expression<Func<TContract, bool>>? filter = null, CancellationToken lifetime = default,
        Func<ValueTask<bool>>? keepAlive = null, bool receiveOwnWrites = false)
    {
        ArgumentNullException.ThrowIfNull(handler);
        keepAlive = GuardSubscription(filter, keepAlive);
        return RequiredNotifications.Subscribe(RepositoryEventKind.Deleted, (entity, _) => handler(entity), filter, lifetime, keepAlive, receiveOwnWrites);
    }

    private Func<ValueTask<bool>>? GuardSubscription(Expression<Func<TContract, bool>>? filter,
        Func<ValueTask<bool>>? keepAlive)
    {
        ISearchContext<TContract> context = this;
        if (filter is not null) context.ValidateFilter(filter);
        if (context.SearchServices.Access is not IPropertyAccessPolicy) return keepAlive;
        context.ValidateRead();
        return Guard(context, filter, keepAlive);

        static Func<ValueTask<bool>> Guard(ISearchContext<TContract> context,
            Expression<Func<TContract, bool>>? filter, Func<ValueTask<bool>>? keepAlive) => () =>
        {
            try
            {
                if (filter is not null) context.ValidateFilter(filter);
                context.ValidateRead();
            }
            catch (UnauthorizedAccessException) { return ValueTask.FromResult(false); }
            return keepAlive?.Invoke() ?? ValueTask.FromResult(true);
        };
    }

    private RepositoryNotificationHub<TContract> RequiredNotifications => _notifications
        ?? throw new InvalidOperationException("Enable StoragePolicy.RepositoryNotifications before registering repository subscribers.");

    public void Dispose() => _notifications?.Dispose();

    private static Exception CreateException(
        Func<Exception>? exceptionFactory,
        Func<Exception> defaultFactory)
    {
        var exception = (exceptionFactory ?? defaultFactory)();
        return exception
            ?? throw new InvalidOperationException("A repository query exception factory returned null.");
    }
}
