using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Engine.Queries;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Repositories.Reporting;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Serialization;

namespace InterfaceDB.Engine.Indexes;

/// <summary>
/// In-memory search index implementation that forwards persistence to the envelope repository.
/// </summary>
/// <typeparam name="TContract">Contract interface represented by the manager.</typeparam>
public sealed class SearchIndexManager<TContract> : IIndexManager<TContract>, IReadResultOwnership, IFirstKeyReaderProvider<TContract>, IReportSource<TContract>, IRelationshipIndexProvider<TContract>, IIndexedCandidateSource<TContract>, ILocalMutationSource, IDisposable, IAsyncDisposable
    where TContract : class, IStoredContract<TContract>
{
    private readonly IEnvelopeRepository<TContract> _envelopeRepository;
    bool IReadResultOwnership.TransfersReadOwnership => _envelopeRepository is ICachedEnvelopeSource<TContract> { IsolatesCachedReads: true };
    public bool SupportsReportScan => _envelopeRepository is IReportSource<TContract> { SupportsReportScan: true };
    public IAsyncEnumerable<TContract> ScanForReportAsync(CancellationToken cancellationToken = default) =>
        ReportSource.Scan<TContract>(_envelopeRepository, cancellationToken);
    private readonly RelationshipPublication<TContract>? _publication;
    RelationshipPublication<TContract>? IRelationshipIndexProvider<TContract>.Publication => _publication;
    IEnvelopeRepository<TContract> IRelationshipIndexProvider<TContract>.Owner => _envelopeRepository;
    SearchIndexStore<TContract>? IRelationshipIndexProvider<TContract>.AvailableIndexes
        => CanUseIndexes && Volatile.Read(ref _disposed) == 0 ? _searchIndexes : null;
    private readonly SearchQueryPlannerOptions _plannerOptions;
    private readonly SearchIndexServices _indexFactory;
    private readonly StoragePolicy _storagePolicy;
    private int _indexesUsable = 1;
    private long _mutationGeneration;
    long? ILocalMutationSource.MutationGeneration
    {
        get
        {
            lock (_indexMutationGate)
                return Volatile.Read(ref _initialized) != 0 && Volatile.Read(ref _disposed) == 0
                    && _envelopeRepository is not IRepositoryAccessGuard && CanUseIndexes
                    ? _mutationGeneration : null;
        }
    }
    private string? _indexFallbackReason;
    private int _mutableValuesExposed;
    private readonly Queue<(string Key, long Order)> _deletedMutationOrders = new();
    private long _discardedMutationOrder;
    private readonly SearchIndexStore<TContract> _searchIndexes;
    private readonly ConcurrentDictionary<Type, IRuntimeSearchIndexStore> _runtimeSearchIndexes = new();
    private readonly ConcurrentDictionary<string, Type> _runtimeTypesByPhysicalKey = new(StringComparer.Ordinal);
    private readonly object _initializationGate = new();
    private readonly object _indexMutationGate = new();
    private readonly Dictionary<string, long> _lastMutationOrder = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingIndexMutation> _pendingIndexMutations = new(StringComparer.Ordinal);
    private IPersistentSearchIndexCatalogRepository? _persistentCatalogRepository;
    private string? _persistentCatalogPath;
    private int _persistentCatalogDirty;
    private SearchIndexWriteBehind? _catalogWriter;
    private IContractSubscription? _storedSubscription;
    private IContractSubscription? _deletedSubscription;
    private Task? _initializationTask;
    private Task? _disposalTask;
    private int _subscriptionsStarted;
    private int _bufferIndexMutations = 1;
    private int _initialized;
    private int _disposed;
    private bool _runtimeStoresClosed;

    public SearchIndexManager(
        IEnvelopeRepository<TContract> envelopeRepository,
        StoragePolicy storagePolicy)
        : this(envelopeRepository, storagePolicy, null) { }

    internal SearchIndexManager(
        IEnvelopeRepository<TContract> envelopeRepository,
        StoragePolicy storagePolicy,
        RelationshipPublication<TContract>? publication,
        SearchIndexServices? indexFactory = null)
    {
        _indexFactory = indexFactory ?? SearchIndexServices.Default;
        _envelopeRepository = envelopeRepository ?? throw new ArgumentNullException(nameof(envelopeRepository));
        var resolvedStoragePolicy = storagePolicy ?? throw new ArgumentNullException(nameof(storagePolicy));
        _storagePolicy = resolvedStoragePolicy;
        if (_storagePolicy.SearchIndexWriteBehindInterval is { } interval) SearchIndexWriteBehind.Validate(interval);
        _mutableValuesExposed = resolvedStoragePolicy.ObjectCacheMode == StorageObjectCacheMode.MetadataOnly ? 0 : 1;
        var isolatedStrongReads = resolvedStoragePolicy.ObjectCacheMode == StorageObjectCacheMode.StrongObject
            && envelopeRepository is ICachedEnvelopeSource<TContract> { IsolatesCachedReads: true };
        _plannerOptions = SearchQueryPlannerOptions.For(resolvedStoragePolicy.ObjectCacheMode, isolatedStrongReads);
        _searchIndexes = new SearchIndexStore<TContract>(_plannerOptions, _indexFactory);
        if (publication is not null && publication.Owns(envelopeRepository))
        {
            _publication = publication;
            publication.Attach((key, entity, order, values) =>
            {
                if (entity is null) QueueOrApplyDelete(key, order);
                else QueueOrApplyUpsert(key, entity, order, values);
            });
        }
    }

    public async ValueTask<bool> ExistsAsync(TContract objToCheck, CancellationToken cancellationToken = default)
    {
        if (objToCheck is null)
        {
            throw new ArgumentNullException(nameof(objToCheck));
        }

        var envelope = objToCheck.Envelope;
        if (envelope is null) return false;
        return _envelopeRepository is IPhysicalEnvelopeLookup lookup
            ? await lookup.ExistsPhysicalAsync(envelope.EnvelopeCacheKey, cancellationToken).ConfigureAwait(false)
            : await _envelopeRepository.GetPhysicalAsync(envelope.EnvelopeCacheKey, cancellationToken).ConfigureAwait(false) is not null;
    }

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _initialized) != 0)
        {
            return ValueTask.CompletedTask;
        }

        Task initialization;
        lock (_initializationGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            initialization = _initializationTask ??= InitializeCoreAsync();
        }

        return new ValueTask(initialization.WaitAsync(cancellationToken));
    }

    private async Task InitializeCoreAsync()
    {
        // Subscribe before the snapshot/catalog rebuild begins. Mutations are journaled until
        // the rebuild is installed, then replayed under the same gate used by live updates.
        StartIndexSubscriptions();

        if (_storagePolicy.UsePersistentSearchIndexCatalog
            && _envelopeRepository is IPersistentSearchIndexCatalogRepository
            { PersistentSearchIndexCatalogEnabled: true } persistentCatalog)
        {
            await persistentCatalog.InitializeForSearchIndexCatalogAsync(CancellationToken.None).ConfigureAwait(false);
            _persistentCatalogRepository = persistentCatalog;
            _persistentCatalogPath = PersistentSearchIndexCatalog.GetPath(
                persistentCatalog.SearchIndexCatalogDirectory,
                _searchIndexes.SchemaFingerprint.Span);
            var storageIdentity = await persistentCatalog
                .GetSearchIndexStorageIdentityAsync(CancellationToken.None)
                .ConfigureAwait(false);
            var interval = _publication is null ? null : _storagePolicy.SearchIndexWriteBehindInterval;
            if (!TryLoadPersistentCatalog(storageIdentity, CancellationToken.None))
            {
                var initializationEnvelopes = _envelopeRepository
                    is IEnvelopeRepositoryInitializationStream<TContract> persistentInitializationStream
                        ? persistentInitializationStream.InitializeAndEnumerateAsync(CancellationToken.None)
                        : _envelopeRepository.EnumerateAsync(CancellationToken.None);
                await RebuildIndexesAsync(initializationEnvelopes, CancellationToken.None).ConfigureAwait(false);
                MarkCatalogDirty();
                if (interval is null)
                    await TryPersistCatalogAsync(CancellationToken.None, storageIdentity).ConfigureAwait(false);
            }

            CompleteIndexBootstrap();
            if (interval.HasValue)
            {
                var writer = new SearchIndexWriteBehind(interval.Value, CheckpointAsync, LogCheckpointFailure);
                Volatile.Write(ref _catalogWriter, writer);
                if (Volatile.Read(ref _persistentCatalogDirty) != 0) writer.Signal();
            }
            Volatile.Write(ref _initialized, 1);
            return;
        }

        if (_envelopeRepository is IEnvelopeRepositoryInitializationStream<TContract> initializationStream)
        {
            await RebuildIndexesAsync(
                initializationStream.InitializeAndEnumerateAsync(CancellationToken.None),
                CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            await _envelopeRepository.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            await RebuildIndexesAsync(
                _envelopeRepository.EnumerateAsync(CancellationToken.None),
                CancellationToken.None).ConfigureAwait(false);
        }

        CompleteIndexBootstrap();
        Volatile.Write(ref _initialized, 1);
    }

    public async ValueTask<bool> DeleteAsync(
        TContract entity,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);

        var physicalKey = entity.Envelope?.EnvelopeCacheKey;
        var deleted = await _envelopeRepository.DeleteAsync(entity, cancellationToken).ConfigureAwait(false);
        if (deleted && _publication is null && !string.IsNullOrWhiteSpace(physicalKey))
        {
            QueueOrApplyDelete(physicalKey, EnvelopeCommitOrder.Get(entity.Envelope));
        }

        return deleted;
    }

    public IAsyncEnumerable<TContract> QueryAsync(
        Expression<Func<TContract, bool>> predicate,
        CancellationToken cancellationToken = default)
        => predicate?.Body is ConstantExpression { Value: true }
            ? QueryInternalAsync(static _ => true, cancellationToken)
            : SearchAsync(predicate!, cancellationToken);

    public IAsyncEnumerable<TImplementation> QueryAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> predicate,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract
        => predicate?.Body is ConstantExpression { Value: true }
            ? QueryInternalAsync<TImplementation>(static _ => true, cancellationToken)
            : SearchAsync(predicate!, cancellationToken);

    public IAsyncEnumerable<TContract> SearchAsync(
        Expression<Func<TContract, bool>> predicate,
        CancellationToken cancellationToken = default)
    {
        SearchIndexMetadata.ValidateFilter<TContract, TContract>(predicate);
        return QueryExpressionInternalAsync<TContract>(predicate, cancellationToken);
    }

    public IAsyncEnumerable<TImplementation> SearchAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> predicate,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract
    {
        SearchIndexMetadata.ValidateFilter<TContract, TImplementation>(predicate);
        return QueryExpressionInternalAsync(predicate, cancellationToken);
    }

    public SearchQueryPlanExplanation ExplainSearch(Expression<Func<TContract, bool>> predicate)
    {
        SearchIndexMetadata.ValidateFilter<TContract, TContract>(predicate);
        if (IndexFallbackReason is { } reason)
            return new SearchQueryPlanExplanation($"FullScan: {reason}", false, null,
                double.PositiveInfinity, 1) { FallbackReason = reason };

        var explanation = _searchIndexes.ExplainPlan(predicate);
        if (!explanation.UsesIndexes && _envelopeRepository is ICachedEnvelopeSource<TContract> { IsolatesCachedReads: true })
            return _searchIndexes.ExplainIndexedText(predicate) ?? explanation;
        return explanation.UsesIndexes && _envelopeRepository is ICachedEnvelopeSource<TContract> { IsolatesCachedReads: false }
            ? explanation with
            {
                PlanText = explanation.PlanText + "\nRecheck live cached objects without loading storage.",
                RechecksCachedObjects = true
            }
            : explanation;
    }

    IFirstKeyReader<TContract>? IFirstKeyReaderProvider<TContract>.FirstKeyReader =>
        _envelopeRepository as IFirstKeyReader<TContract>;

    public IAsyncEnumerable<TContract> QueryByStorageKeyAsync(
        string storageKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(storageKey))
        {
            throw new ArgumentException("Storage key cannot be null or whitespace.", nameof(storageKey));
        }

        return QueryByStorageKeyInternalAsync(storageKey, cancellationToken);
    }

    public ValueTask<TContract> SaveAsync(TContract entity, CancellationToken cancellationToken = default)
    {
        return SaveInternalAsync(entity, cancellationToken);
    }

    public ValueTask<IReadOnlyList<TContract>> SaveManyAsync(
        IEnumerable<TContract> entities,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entities);
        return SaveManyInternalAsync(entities, cancellationToken);
    }

    private async IAsyncEnumerable<TContract> QueryInternalAsync(
        Func<TContract, bool> predicate,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var envelope in _envelopeRepository.EnumerateAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var entity) || entity is null)
            {
                throw new InvalidOperationException("Envelope does not contain an object instance.");
            }
            if (!predicate(entity))
            {
                continue;
            }

            ObserveCacheMode(entity);
            StoredContractEnvelopeAccessor<TContract>.SetEnvelope(entity, envelope);
            yield return entity;
        }
    }

    private async IAsyncEnumerable<TImplementation> QueryInternalAsync<TImplementation>(
        Func<TImplementation, bool> predicate,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where TImplementation : class, TContract
    {
        await foreach (var envelope in _envelopeRepository
            .EnumerateByImplementationTypeAsync<TImplementation>(cancellationToken)
            .ConfigureAwait(false))
        {
            if (!StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var entity) || entity is null)
            {
                throw new InvalidOperationException("Envelope does not contain an object instance.");
            }
            if (!ContractInstance<TContract>.TryRead<TImplementation>(entity, out var implementation)) continue;
            if (!predicate(implementation))
            {
                continue;
            }

            ObserveCacheMode(implementation);
            StoredContractEnvelopeAccessor<TContract>.SetEnvelope(implementation, envelope);
            yield return implementation;
        }
    }

    IAsyncEnumerable<TContract>? IIndexedCandidateSource<TContract>.TryQueryCandidates(
        Expression<Func<TContract, bool>> predicate, IReadOnlyCollection<string> orderedPhysicalKeys, CancellationToken token)
    {
        // Only a completed, isolated local index can certify a candidate set. A
        // scan, user delegate or inaccessible index must stay with the caller.
        if (_initializationTask?.IsCompletedSuccessfully != true || !CanUseIndexes
            || _envelopeRepository is not ICachedEnvelopeSource<TContract> { IsolatesCachedReads: true }
            || _searchIndexes.IndexedObjectCount != orderedPhysicalKeys.Count || !IsStableComparison(predicate)) return null;
        token.ThrowIfCancellationRequested();
        if (_envelopeRepository is IRepositoryAccessGuard guard)
        {
            if (!guard.CanReuseIndexedCandidates || _publication is null) return null;
            guard.BeforeIndexedRead();
        }
        var keys = _searchIndexes.TryEvaluate(predicate);
        if (keys is null || !CanUseIndexes) return null;
        // A point hit never walks the inventory. For several hits, join the
        // indexed keys to the verified snapshot order before touching storage.
        return ReadCandidatesAsync(keys.Count <= 1 ? keys : OrderedMatches(), token);

        IEnumerable<string> OrderedMatches()
        {
            foreach (var key in orderedPhysicalKeys)
            {
                token.ThrowIfCancellationRequested();
                if (!keys.Remove(key)) continue;
                yield return key;
                if (keys.Count == 0) yield break;
            }
            throw new InvalidDataException("Indexed candidates do not belong to the local projection.");
        }
    }

    private bool IsStableComparison(Expression<Func<TContract, bool>> predicate)
    {
        if (predicate.Body is not BinaryExpression
            {
                NodeType: ExpressionType.Equal or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual
                    or ExpressionType.LessThan or ExpressionType.LessThanOrEqual,
                Left: MemberExpression { Member: System.Reflection.PropertyInfo property } member,
                Right: ConstantExpression
            } binary || member.Expression != predicate.Parameters[0] || property.GetMethod is null
            || !typeof(TContract).IsInterface
            || binary.Method is not null && (binary.Method.DeclaringType != typeof(string) || binary.Method.Name != "op_Equality")
            || !SearchIndexDiscovery.Discover(typeof(TContract)).Any(d => d.Accessors.Count == 1 && d.Accessors[0].Equals(property))) return false;
        // Computed properties may depend on an envelope or have observable effects.
        foreach (var runtime in _runtimeSearchIndexes.Keys)
        {
            if (!SearchIndexDiscovery.IsAutoAccessor(runtime, property.GetMethod)) return false;
        }
        return true;
    }

    private async IAsyncEnumerable<TContract> ReadCandidatesAsync(IEnumerable<string> keys,
        [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var batch in EnvelopeBatchEnumeration.ReadWindowsAsync(_envelopeRepository, keys, token).ConfigureAwait(false))
        {
            for (var i = 0; i < batch.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var envelope = batch[i];
                if (envelope is null || !StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var entity) || entity is null)
                    throw new InvalidDataException("An indexed candidate is missing from the local projection.");
                ObserveCacheMode(entity);
                StoredContractEnvelopeAccessor<TContract>.SetEnvelope(entity, envelope);
                yield return entity;
            }
        }
    }

    private async IAsyncEnumerable<TImplementation> QueryExpressionInternalAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> expression,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where TImplementation : class, TContract
    {
        // A save before explicit initialization stages index updates. An empty,
        // unbuilt index must not answer a search while those updates are pending.
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (_envelopeRepository is IRepositoryAccessGuard guard)
            guard.BeforeIndexedRead();
        var predicate = GetCompiledPredicate(expression);
        HashSet<string>? keys = null;
        if (CanUseIndexes)
        {
            if (typeof(TImplementation) == typeof(TContract))
            {
                var contractExpression = (Expression<Func<TContract, bool>>)(object)expression;
                keys = _searchIndexes.TryEvaluate(contractExpression);
                if (keys is null && _envelopeRepository is ICachedEnvelopeSource<TContract> { IsolatesCachedReads: true })
                {
                    var degree = _storagePolicy.HardwareProfile == StorageHardwareProfile.LowMemory
                        ? 1 : _storagePolicy.NormalizedReadConcurrency;
                    keys = _searchIndexes.TryFilterIndexedText(contractExpression, cancellationToken, degree,
                        _storagePolicy.ReadExecutionPolicy);
                }
            }
            // The runtime index contains exact implementations only. A derived interface
            // or an unsealed base may be satisfied by several different concrete indexes.
            else if (typeof(TImplementation).IsSealed)
                keys = GetRuntimeSearchIndexStore(typeof(TImplementation)).TryEvaluate(expression);
        }
        if (keys is null)
        {
            var scan = typeof(TImplementation) == typeof(TContract)
                ? (IAsyncEnumerable<TImplementation>)(object)QueryInternalAsync((Func<TContract, bool>)(object)predicate, cancellationToken)
                : QueryInternalAsync(predicate, cancellationToken);
            await foreach (var entity in scan.ConfigureAwait(false)) yield return entity;
            yield break;
        }

        // Indexes describe saved values. Shared cached objects can have unsaved edits
        // that both enter and leave the indexed result. Inspect only live cache objects,
        // and pin matches so a weak reference cannot disappear before they are returned.
        if (_envelopeRepository is ICachedEnvelopeSource<TContract> { IsolatesCachedReads: false } cachedSource)
        {
            var cachedMatches = new Dictionary<string, TImplementation>(StringComparer.Ordinal);
            foreach (var entry in cachedSource.EnumerateCachedObjects())
            {
                cancellationToken.ThrowIfCancellationRequested();
                keys.Remove(entry.Key);
                if (ContractInstance<TContract>.TryRead<TImplementation>(entry.Value, out var instance) && predicate(instance))
                    cachedMatches[entry.Key] = instance;
            }

            foreach (var instance in cachedMatches.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return instance;
            }
        }

        await foreach (var batch in EnvelopeBatchEnumeration
            .ReadWindowsAsync(_envelopeRepository, keys, cancellationToken).ConfigureAwait(false))
        {
            for (var i = 0; i < batch.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var envelope = batch[i];
                if (envelope is null || !StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var entity)
                    || !ContractInstance<TContract>.TryRead<TImplementation>(entity, out var implementation)
                    || !predicate(implementation))
                    continue;

                ObserveCacheMode(implementation);
                StoredContractEnvelopeAccessor<TContract>.SetEnvelope(implementation, envelope);
                yield return implementation;
            }
        }
    }

    private async IAsyncEnumerable<TContract> QueryByStorageKeyInternalAsync(
        string storageKey,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var envelope in _envelopeRepository.GetAsync(storageKey, cancellationToken).ConfigureAwait(false))
        {
            if (!StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var entity) || entity is null)
            {
                throw new InvalidOperationException("Envelope does not contain an object instance.");
            }
            ObserveCacheMode(entity);
            StoredContractEnvelopeAccessor<TContract>.SetEnvelope(entity, envelope);
            yield return entity;
        }
    }

    private async ValueTask<TContract> SaveInternalAsync(
        TContract entity,
        CancellationToken cancellationToken)
    {
        ValidateIndexValues(entity);
        var saved = await _envelopeRepository.WriteAsync(entity, cancellationToken).ConfigureAwait(false);
        // A participating provider updates this manager at the commit boundary.
        // Avoid a second pass through the index after callbacks or nested saves.
        if (_publication is null) UpdateIndex(saved);
        return saved;
    }

    private async ValueTask<IReadOnlyList<TContract>> SaveManyInternalAsync(
        IEnumerable<TContract> entities,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<TContract> saved;
        var materialized = entities as IReadOnlyList<TContract> ?? entities.ToArray();
        foreach (var entity in materialized) ValidateIndexValues(entity);
        try { saved = await _envelopeRepository.WriteManyAsync(materialized, cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is InterfaceDB.Repositories.IStorageBulkOperationResult partial)
        {
            try
            {
                foreach (var index in partial.SucceededIndexes)
                {
                    if (partial.CommittedItems.TryGetValue(index, out var committed))
                    {
                        UpdateIndex((TContract)committed);
                        continue;
                    }
                    var entity = materialized[index];
                    if (entity.Envelope is { } envelope
                        && _envelopeRepository is ICommittedEnvelopeSnapshotSource<TContract> snapshots)
                    {
                        var snapshot = await snapshots.CaptureCommittedAsync(envelope, int.MaxValue, CancellationToken.None).ConfigureAwait(false)
                            ?? throw new InvalidDataException("A successful batch write could not be read for index refresh.");
                        UpdateIndex(snapshot.Materialize());
                    }
                    else UpdateIndex(entity);
                }
            }
            catch (Exception refreshFailure)
            {
                InvalidateIndexes(refreshFailure);
                exception.Data["InterfaceDB.IndexRefreshFailure"] = refreshFailure;
            }
            throw;
        }
        if (_publication is null)
            foreach (var entity in saved) UpdateIndex(entity);
        return saved;
    }

    private async ValueTask RebuildIndexesAsync(
        IAsyncEnumerable<IObjectEnvelope<TContract>> envelopes,
        CancellationToken cancellationToken)
    {
        _searchIndexes.Clear();
        foreach (var runtimeIndex in _runtimeSearchIndexes.Values)
        {
            runtimeIndex.Dispose();
        }

        _runtimeSearchIndexes.Clear();
        _runtimeTypesByPhysicalKey.Clear();
        using var contractBulkLoad = _searchIndexes.BeginBulkLoad();
        var runtimeBulkLoads = new Dictionary<Type, IDisposable>();
        void BeginRuntimeLoad(Type type)
        {
            if (!runtimeBulkLoads.ContainsKey(type))
                runtimeBulkLoads.Add(type, GetRuntimeSearchIndexStore(type).BeginBulkLoad());
        }

        try
        {
            if (_storagePolicy.UseScalarEnvelopeReads && _searchIndexes.HasIndexes &&
                _envelopeRepository is IEnvelopeRepositoryInitializationStream<TContract> source &&
                source.TryInitializeIndex(cancellationToken) is { } initial)
            {
                await foreach (var row in initial.ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    BeginRuntimeLoad(row.Implementation);
                    if (row.Instance is { } entity) UpdateIndexes(row.Key, entity);
                    else
                    {
                        if (SetRuntimeType(row.Key, row.Implementation).HasIndexes)
                            throw new InvalidDataException("Implementation indexes require a complete object.");
                        _searchIndexes.UpsertDecodedValues(row.Key, row.Values!);
                    }
                }
                return;
            }

            await foreach (var envelope in envelopes.ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var entity) && entity is not null)
                {
                    var runtimeType = ContractInstance<TContract>.Implementation(entity).GetType();
                    BeginRuntimeLoad(runtimeType);
                    UpdateIndexes(envelope.EnvelopeCacheKey, entity);
                }
            }
        }
        finally
        {
            DisposeBulkLoads(runtimeBulkLoads.Values);
        }
    }

    private void StartIndexSubscriptions()
    {
        // Memory publishes every commit through the bound writer. A second, no-op event
        // subscription would deserialize an entire snapshot for each write.
        if (_publication is not null && _envelopeRepository is IMemoryRepositoryControl<TContract>) return;
        if (Interlocked.Exchange(ref _subscriptionsStarted, 1) != 0)
        {
            return;
        }

        _storedSubscription = _envelopeRepository.SubscribeToStored(envelope =>
        {
            // Committed mutations already arrived from the bound writer. Never treat
            // an event that can be raised separately as evidence of a second write.
            if (_publication is not null) return ValueTask.CompletedTask;
            if (StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var entity) && entity is not null)
            {
                QueueOrApplyUpsert(envelope.EnvelopeCacheKey, entity);
            }
            else DisableIndexes("A stored notification did not contain an object for index maintenance.");

            return ValueTask.CompletedTask;
        });
        _deletedSubscription = _envelopeRepository.SubscribeToDeleted(envelope =>
        {
            if (_publication is null) QueueOrApplyDelete(envelope.EnvelopeCacheKey, EnvelopeCommitOrder.Get(envelope));
            return ValueTask.CompletedTask;
        });
    }

    private void UpdateIndex(TContract entity)
    {
        var envelope = entity.Envelope;
        if (EnvelopeWriteOutcome.IsNoChange(envelope)) return;
        if (envelope is not null)
        {
            QueueOrApplyUpsert(envelope.EnvelopeCacheKey, entity);
        }
    }

    private void QueueOrApplyUpsert(string physicalKey, TContract entity, long? committedOrder = null,
        object?[]? contractValues = null)
    {
        lock (_indexMutationGate)
        {
            var order = committedOrder ?? EnvelopeCommitOrder.Get(entity.Envelope);
            if (order > 0 && order <= _discardedMutationOrder) { DisableIndexes("A mutation predates the retained index ordering history."); return; }
            if (order > 0 && _lastMutationOrder.TryGetValue(physicalKey, out var prior) && prior >= order) return;
            if (order > 0) _lastMutationOrder[physicalKey] = order;
            if (Volatile.Read(ref _disposed) != 0)
            {
                // No shutdown snapshot may describe a commit we didn't apply.
                Volatile.Write(ref _indexesUsable, 0);
                return;
            }

            _mutationGeneration++;
            if (_bufferIndexMutations != 0)
            {
                // A successful save may return before initial index hydration. Retain only
                // the committed scalar values, never a caller's mutable editing object.
                try
                {
                    ObserveCacheMode(entity);
                    var implementation = ContractInstance<TContract>.Implementation(entity);
                    var type = implementation.GetType();
                    var runtimeValues = SearchIndexDiscovery.Discover(type)
                        .Select(field => field.Getter(implementation)).ToArray();
                    _pendingIndexMutations[physicalKey] = new PendingIndexMutation(type,
                        contractValues ?? _searchIndexes.ExtractValues(entity), runtimeValues);
                }
                catch (Exception error) { InvalidateIndexes(error); }
                return;
            }

            UpdateIndexes(physicalKey, entity, contractValues);
        }
    }

    private void QueueOrApplyDelete(string physicalKey, long order = 0)
    {
        lock (_indexMutationGate)
        {
            if (order > 0 && order <= _discardedMutationOrder) { DisableIndexes("A mutation predates the retained index ordering history."); return; }
            if (order > 0 && _lastMutationOrder.TryGetValue(physicalKey, out var prior) && prior >= order) return;
            if (order > 0) _lastMutationOrder[physicalKey] = order;
            if (Volatile.Read(ref _disposed) != 0)
            {
                // No shutdown snapshot may describe a commit we didn't apply.
                Volatile.Write(ref _indexesUsable, 0);
                return;
            }

            _mutationGeneration++;
            if (order > 0)
            {
                _deletedMutationOrders.Enqueue((physicalKey, order));
                while (_deletedMutationOrders.Count > 1024)
                {
                    var retired = _deletedMutationOrders.Dequeue();
                    _discardedMutationOrder = Math.Max(_discardedMutationOrder, retired.Order);
                    if (_lastMutationOrder.TryGetValue(retired.Key, out var current) && current == retired.Order)
                        _lastMutationOrder.Remove(retired.Key);
                }
            }

            if (_bufferIndexMutations != 0)
            {
                _pendingIndexMutations[physicalKey] = default;
                return;
            }

            ApplyDelete(physicalKey);
        }
    }

    private void CompleteIndexBootstrap()
    {
        lock (_indexMutationGate)
        {
            foreach (var mutation in _pendingIndexMutations)
            {
                if (mutation.Value.RuntimeType is not { } type)
                {
                    ApplyDelete(mutation.Key);
                    continue;
                }
                try
                {
                    _searchIndexes.UpsertValues(mutation.Key, mutation.Value.Values!);
                    var runtime = SetRuntimeType(mutation.Key, type);
                    if (runtime.HasIndexes) runtime.UpsertValues(mutation.Key, mutation.Value.RuntimeValues!);
                    MarkCatalogDirty();
                }
                catch (Exception error) { InvalidateIndexes(error); }
            }

            _pendingIndexMutations.Clear();
            _bufferIndexMutations = 0;
        }
    }

    private void MarkCatalogDirty()
    {
        if (_persistentCatalogRepository is null) return;
        Volatile.Write(ref _persistentCatalogDirty, 1);
        Volatile.Read(ref _catalogWriter)?.Signal();
    }

    private void ApplyDelete(string physicalKey)
    {
        try
        {
            _searchIndexes.Remove(physicalKey);
            if (_runtimeTypesByPhysicalKey.TryRemove(physicalKey, out var runtimeType)
                && _runtimeSearchIndexes.TryGetValue(runtimeType, out var runtimeStore))
            {
                runtimeStore.Remove(physicalKey);
            }
            MarkCatalogDirty();
        }
        catch (Exception error) { InvalidateIndexes(error); }
    }

    private string? IndexFallbackReason
    {
        get
        {
            if (_storedSubscription?.IsDisposed == true || _deletedSubscription?.IsDisposed == true)
                DisableIndexes("An index maintenance subscription ended; reopen to rebuild indexes.");
            return Volatile.Read(ref _indexesUsable) == 0
        ? Volatile.Read(ref _indexFallbackReason) ?? "Index maintenance failed; reopen to rebuild indexes."
        : Volatile.Read(ref _mutableValuesExposed) != 0 && _envelopeRepository is not ICachedEnvelopeSource<TContract>
            ? "The provider exposes mutable cached objects but does not support cache-only enumeration."
            : null;
        }
    }

    private bool CanUseIndexes => IndexFallbackReason is null;

    private void DisableIndexes(string reason)
    {
        Interlocked.CompareExchange(ref _indexFallbackReason, reason, null);
        Volatile.Write(ref _indexesUsable, 0);
    }

    private void ObserveCacheMode(TContract entity)
    {
        // Only providers without a live-cache contract use the mutable-exposure fallback.
        if (_envelopeRepository is not ICachedEnvelopeSource<TContract>
            && Volatile.Read(ref _mutableValuesExposed) == 0
            && StorageObjectCachePolicy.ResolveObjectCacheMode(entity, _storagePolicy) != StorageObjectCacheMode.MetadataOnly)
            Volatile.Write(ref _mutableValuesExposed, 1);
    }

    private void ValidateIndexValues(TContract entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ObserveCacheMode(entity);
        ValidateIndexGetters(entity);
    }

    private sealed record GetterValidation(bool Required);
    private static readonly ConditionalWeakTable<Type, GetterValidation> GetterChecks = new();

    private static GetterValidation BindGetterChecks(Type implementation)
    {
        // Only direct scalar auto-properties on a sealed implementation can skip
        // the throwaway getter pass. Always validate both index declarations.
        var paths = SearchIndexDiscovery.Discover(typeof(TContract)).Select(index => index.Path).ToArray();
        if (typeof(IWrappedContractInstance<TContract>).IsAssignableFrom(implementation) ||
            ScalarPropertyMap<TContract>.Bind(implementation, paths) is null)
            return new(true);
        _ = SearchIndexDiscovery.Discover(implementation);
        return new(false);
    }

    // Key-only operations also need the same pre-commit validation, even when
    // no searchable index will outlive or be used by the operation.
    internal static void ValidateIndexGetters(TContract entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (!GetterChecks.GetValue(entity.GetType(), static type => BindGetterChecks(type)).Required) return;
        foreach (var definition in SearchIndexDiscovery.Discover(typeof(TContract))) _ = definition.Getter(entity);
        var implementation = ContractInstance<TContract>.Implementation(entity);
        foreach (var definition in SearchIndexDiscovery.Discover(implementation.GetType())) _ = definition.Getter(implementation);
    }

    private void UpdateIndexes(string physicalKey, TContract entity, object?[]? contractValues = null)
    {
        ObserveCacheMode(entity);
        try { UpdateIndexesCore(physicalKey, entity, contractValues); }
        catch (Exception error) { InvalidateIndexes(error); }
    }

    private void InvalidateIndexes(Exception error)
    {
        DisableIndexes("Index maintenance failed; reopen to rebuild indexes.");
        DatabaseTelemetryScope.Start(_storagePolicy.Telemetry, DatabaseComponent.Repository, DatabaseOperation.Publish, log: true).Fail(error);
    }

    private void UpdateIndexesCore(string physicalKey, TContract entity, object?[]? contractValues = null)
    {
        if (contractValues is not null) _searchIndexes.UpsertDecodedValues(physicalKey, contractValues);
        else _searchIndexes.Upsert(physicalKey, entity);
        var implementation = ContractInstance<TContract>.Implementation(entity);
        var runtimeStore = SetRuntimeType(physicalKey, implementation.GetType());
        if (runtimeStore.HasIndexes) runtimeStore.Upsert(physicalKey, implementation);
        MarkCatalogDirty();
    }

    private IRuntimeSearchIndexStore SetRuntimeType(string physicalKey, Type runtimeType)
    {
        if (_runtimeTypesByPhysicalKey.TryGetValue(physicalKey, out var previousRuntimeType)
            && previousRuntimeType != runtimeType
            && _runtimeSearchIndexes.TryGetValue(previousRuntimeType, out var previousStore))
        {
            previousStore.Remove(physicalKey);
        }

        _runtimeTypesByPhysicalKey[physicalKey] = runtimeType;
        return GetRuntimeSearchIndexStore(runtimeType);
    }

    private IRuntimeSearchIndexStore GetRuntimeSearchIndexStore(Type runtimeType)
    {
        if (_runtimeSearchIndexes.TryGetValue(runtimeType, out var existing)) return existing;

        // A concurrent GetOrAdd factory can create multiple disposable repositories
        // for one implementation. Serialize first creation only, including with disposal.
        lock (_indexMutationGate)
        {
            if (_runtimeSearchIndexes.TryGetValue(runtimeType, out existing)) return existing;
            ObjectDisposedException.ThrowIf(_runtimeStoresClosed, this);
            var created = new RuntimeSearchIndexStore(runtimeType, _plannerOptions, _indexFactory);
            _runtimeSearchIndexes[runtimeType] = created;
            return created;
        }
    }

    private static Func<TInput, bool> GetCompiledPredicate<TInput>(Expression<Func<TInput, bool>> predicate)
        => SearchPredicateCompiler<TInput>.Compile(predicate);

    private bool TryLoadPersistentCatalog(
        SearchIndexStorageIdentity storageIdentity,
        CancellationToken cancellationToken)
    {
        var path = _persistentCatalogPath;
        if (path is null)
        {
            return false;
        }

        var records = PersistentSearchIndexCatalog.TryLoad(
            path,
            storageIdentity,
            _searchIndexes.SchemaFingerprint,
            _searchIndexes.ValueTypes,
            ResolveRuntimeCatalogSchema);
        if (records is null)
        {
            return false;
        }

        _searchIndexes.Clear();
        _runtimeTypesByPhysicalKey.Clear();
        using var contractBulkLoad = _searchIndexes.BeginBulkLoad();
        var runtimeBulkLoads = new Dictionary<Type, IDisposable>();
        try
        {
            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var runtimeType = record.RuntimeType;
                if (!typeof(TContract).IsAssignableFrom(runtimeType))
                {
                    _searchIndexes.Clear();
                    _runtimeTypesByPhysicalKey.Clear();
                    return false;
                }

                _searchIndexes.UpsertValues(record.PhysicalKey, record.ContractValues);
                var runtimeStore = GetRuntimeSearchIndexStore(runtimeType);
                if (!runtimeBulkLoads.ContainsKey(runtimeType))
                {
                    runtimeBulkLoads.Add(runtimeType, runtimeStore.BeginBulkLoad());
                }

                runtimeStore.UpsertValues(record.PhysicalKey, record.RuntimeValues);
                _runtimeTypesByPhysicalKey[record.PhysicalKey] = runtimeType;
            }
        }
        finally
        {
            DisposeBulkLoads(runtimeBulkLoads.Values);
        }

        Volatile.Write(ref _persistentCatalogDirty, 0);
        return true;
    }

    private static void DisposeBulkLoads(IEnumerable<IDisposable> bulkLoads)
    {
        Exception? completionException = null;
        foreach (var bulkLoad in bulkLoads)
        {
            try
            {
                bulkLoad.Dispose();
            }
            catch (Exception exception)
            {
                completionException ??= exception;
            }
        }

        if (completionException is not null)
        {
            ExceptionDispatchInfo.Capture(completionException).Throw();
        }
    }

    private RuntimeSearchIndexCatalogSchema? ResolveRuntimeCatalogSchema(string runtimeTypeName)
    {
        var runtimeType = Type.GetType(runtimeTypeName, throwOnError: false);
        if (runtimeType is null || !typeof(TContract).IsAssignableFrom(runtimeType))
        {
            return null;
        }

        var store = GetRuntimeSearchIndexStore(runtimeType);
        return new RuntimeSearchIndexCatalogSchema(runtimeType, store.SchemaFingerprint, store.ValueTypes);
    }

    private ValueTask CheckpointAsync() => TryPersistCatalogAsync(CancellationToken.None);

    private void LogCheckpointFailure(Exception error) =>
        DatabaseTelemetryScope.Start(_storagePolicy.Telemetry, DatabaseComponent.Repository, DatabaseOperation.Publish, log: true).Fail(error);

    private async ValueTask TryPersistCatalogAsync(
        CancellationToken cancellationToken,
        SearchIndexStorageIdentity? expectedStorageIdentity = null)
    {
        if (Volatile.Read(ref _indexesUsable) == 0) return;
        var repository = _persistentCatalogRepository;
        var path = _persistentCatalogPath;
        if (repository is null || path is null)
        {
            return;
        }

        // A later commit owns the next dirty bit, even if it arrives during the atomic rename.
        if (Interlocked.Exchange(ref _persistentCatalogDirty, 0) == 0) return;
        var saved = false;
        try
        {
            var generation = _publication?.Capture();
            if (_publication is not null && generation is null)
            {
                Volatile.Read(ref _catalogWriter)?.Signal();
                return;
            }
            var initialStorageIdentity = expectedStorageIdentity ?? await repository
                .GetSearchIndexStorageIdentityAsync(cancellationToken)
                .ConfigureAwait(false);
            var contractValues = _searchIndexes.GetValuesSnapshot();
            var records = new List<SearchIndexCatalogRecord>(_runtimeTypesByPhysicalKey.Count);
            foreach (var pair in _runtimeTypesByPhysicalKey.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var runtimeStore = GetRuntimeSearchIndexStore(pair.Value);
                var baseValues = contractValues.TryGetValue(pair.Key, out var values)
                    ? values
                    : Array.Empty<object?>();
                var runtimeValues = runtimeStore.GetValues(pair.Key) ?? Array.Empty<object?>();
                records.Add(new SearchIndexCatalogRecord(
                    pair.Key,
                    pair.Value.AssemblyQualifiedName ?? pair.Value.FullName ?? pair.Value.Name,
                    baseValues,
                    runtimeStore.SchemaFingerprint.ToArray(),
                    runtimeStore.ValueTypes,
                    runtimeValues));
            }

            var finalStorageIdentity = await repository
                .GetSearchIndexStorageIdentityAsync(cancellationToken)
                .ConfigureAwait(false);
            if (_publication?.Capture() != generation || Volatile.Read(ref _indexesUsable) == 0
                || initialStorageIdentity.EntryCount != records.Count
                || finalStorageIdentity.EntryCount != records.Count
                || initialStorageIdentity.EntryCount != finalStorageIdentity.EntryCount
                || !initialStorageIdentity.Fingerprint.Span.SequenceEqual(
                    finalStorageIdentity.Fingerprint.Span))
            {
                return;
            }

            await PersistentSearchIndexCatalog.WriteAsync(
                path,
                finalStorageIdentity,
                _searchIndexes.SchemaFingerprint,
                _searchIndexes.ValueTypes,
                records,
                cancellationToken).ConfigureAwait(false);
            saved = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or ArgumentException
                                          or InvalidOperationException
                                          or NotSupportedException
                                          or OverflowException
                                          or System.Security.Cryptography.CryptographicException
                                          or System.Text.Json.JsonException)
        {
            // The catalog is a rebuildable acceleration structure. Storage remains authoritative.
            LogCheckpointFailure(exception);
        }
        finally
        {
            if (!saved) Volatile.Write(ref _persistentCatalogDirty, 1);
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public ValueTask DisposeAsync()
    {
        Task disposal;
        lock (_initializationGate)
        {
            if (_disposalTask is null)
            {
                Volatile.Write(ref _disposed, 1);
                _disposalTask = DisposeCoreAsync(_initializationTask);
            }

            disposal = _disposalTask;
        }

        return new ValueTask(disposal);
    }

    private async Task DisposeCoreAsync(Task? initialization)
    {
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

        var writer = Interlocked.Exchange(ref _catalogWriter, null);
        if (writer is not null) await writer.DisposeAsync().ConfigureAwait(false);
        if (Volatile.Read(ref _initialized) != 0
            && Volatile.Read(ref _persistentCatalogDirty) != 0)
        {
            await TryPersistCatalogAsync(CancellationToken.None).ConfigureAwait(false);
        }

        _storedSubscription?.Dispose();
        _deletedSubscription?.Dispose();

        lock (_indexMutationGate)
        {
            _pendingIndexMutations.Clear();
            _lastMutationOrder.Clear();
            _deletedMutationOrders.Clear();
            _runtimeStoresClosed = true;
            _searchIndexes.Dispose();
            foreach (var runtimeIndex in _runtimeSearchIndexes.Values)
            {
                runtimeIndex.Dispose();
            }

            _runtimeSearchIndexes.Clear();
            _runtimeTypesByPhysicalKey.Clear();
        }
    }

    private readonly record struct PendingIndexMutation(Type? RuntimeType, object?[]? Values, object?[]? RuntimeValues);

    private interface IRuntimeSearchIndexStore : IDisposable
    {
        bool HasIndexes { get; }

        ReadOnlyMemory<byte> SchemaFingerprint { get; }

        IReadOnlyList<Type> ValueTypes { get; }

        IDisposable BeginBulkLoad();

        void Upsert(string physicalKey, object entity);

        void Remove(string physicalKey);

        void UpsertValues(string physicalKey, IReadOnlyList<object?> values);

        object?[]? GetValues(string physicalKey);

        HashSet<string>? TryEvaluate(LambdaExpression expression);
    }

    private sealed class RuntimeSearchIndexStore : IRuntimeSearchIndexStore
    {
        private readonly object _store;
        private readonly Action<string, object> _upsert;
        private readonly Action<string> _remove;
        private readonly Func<IDisposable> _beginBulkLoad;
        private readonly Action<string, IReadOnlyList<object?>> _upsertValues;
        private readonly Func<string, object?[]?> _getValues;
        private readonly Func<LambdaExpression, HashSet<string>?> _tryEvaluate;

        public bool HasIndexes { get; }

        public ReadOnlyMemory<byte> SchemaFingerprint { get; }

        public IReadOnlyList<Type> ValueTypes { get; }

        public RuntimeSearchIndexStore(Type runtimeType, SearchQueryPlannerOptions plannerOptions, SearchIndexServices indexFactory)
        {
            var storeType = typeof(SearchIndexStore<>).MakeGenericType(runtimeType);
            _store = Activator.CreateInstance(storeType, plannerOptions, indexFactory)
                ?? throw new InvalidOperationException($"Unable to create search index store for '{runtimeType.FullName}'.");

            const System.Reflection.BindingFlags methodFlags = System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.NonPublic;
            var upsert = storeType.GetMethod(nameof(SearchIndexStore<TContract>.Upsert), methodFlags)
                ?? throw new InvalidOperationException($"Search index store for '{runtimeType.FullName}' does not expose Upsert.");
            var remove = storeType.GetMethod(nameof(SearchIndexStore<TContract>.Remove), methodFlags)
                ?? throw new InvalidOperationException($"Search index store for '{runtimeType.FullName}' does not expose Remove.");
            var tryEvaluate = storeType.GetMethod(nameof(SearchIndexStore<TContract>.TryEvaluate), methodFlags)
                ?? throw new InvalidOperationException($"Search index store for '{runtimeType.FullName}' does not expose TryEvaluate.");
            var hasIndexes = storeType.GetProperty(nameof(SearchIndexStore<TContract>.HasIndexes))
                ?? throw new InvalidOperationException($"Search index store for '{runtimeType.FullName}' does not expose HasIndexes.");

            var schemaFingerprint = storeType.GetProperty(
                nameof(SearchIndexStore<TContract>.SchemaFingerprint),
                methodFlags)
                ?? throw new InvalidOperationException($"Search index store for '{runtimeType.FullName}' has no schema fingerprint.");
            var valueTypes = storeType.GetProperty(
                nameof(SearchIndexStore<TContract>.ValueTypes),
                methodFlags)
                ?? throw new InvalidOperationException($"Search index store for '{runtimeType.FullName}' has no value types.");
            var upsertValues = storeType.GetMethod(
                nameof(SearchIndexStore<TContract>.UpsertValues),
                methodFlags)
                ?? throw new InvalidOperationException($"Search index store for '{runtimeType.FullName}' has no persisted-value import.");
            var beginBulkLoad = storeType.GetMethod(
                nameof(SearchIndexStore<TContract>.BeginBulkLoad),
                methodFlags)
                ?? throw new InvalidOperationException($"Search index store for '{runtimeType.FullName}' has no bulk-load scope.");
            var getValues = storeType.GetMethod(
                nameof(SearchIndexStore<TContract>.GetValues),
                methodFlags)
                ?? throw new InvalidOperationException($"Search index store for '{runtimeType.FullName}' has no persisted-value export.");

            HasIndexes = (bool)(hasIndexes.GetValue(_store) ?? false);
            SchemaFingerprint = (ReadOnlyMemory<byte>)(schemaFingerprint.GetValue(_store)
                ?? ReadOnlyMemory<byte>.Empty);
            ValueTypes = (IReadOnlyList<Type>)(valueTypes.GetValue(_store)
                ?? Array.Empty<Type>());
            _upsert = CompileUpsert(storeType, runtimeType, upsert, _store);
            _remove = CompileRemove(storeType, remove, _store);
            _tryEvaluate = CompileTryEvaluate(storeType, tryEvaluate, _store);
            _beginBulkLoad = CompileBeginBulkLoad(storeType, beginBulkLoad, _store);
            _upsertValues = CompileUpsertValues(storeType, upsertValues, _store);
            _getValues = CompileGetValues(storeType, getValues, _store);
        }

        public void Upsert(string physicalKey, object entity)
            => _upsert(physicalKey, entity);

        public void Remove(string physicalKey)
            => _remove(physicalKey);

        public IDisposable BeginBulkLoad()
            => _beginBulkLoad();

        public void UpsertValues(string physicalKey, IReadOnlyList<object?> values)
            => _upsertValues(physicalKey, values);

        public object?[]? GetValues(string physicalKey) => _getValues(physicalKey);

        public HashSet<string>? TryEvaluate(LambdaExpression expression)
            => _tryEvaluate(expression);

        public void Dispose()
        {
            if (_store is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }

        private static Action<string, object> CompileUpsert(
            Type storeType,
            Type runtimeType,
            System.Reflection.MethodInfo method,
            object store)
        {
            var key = Expression.Parameter(typeof(string), "key");
            var entity = Expression.Parameter(typeof(object), "entity");
            var call = Expression.Call(
                Expression.Constant(store, storeType),
                method,
                key,
                Expression.Convert(entity, runtimeType));
            return Expression.Lambda<Action<string, object>>(call, key, entity).Compile();
        }

        private static Action<string> CompileRemove(
            Type storeType,
            System.Reflection.MethodInfo method,
            object store)
        {
            var key = Expression.Parameter(typeof(string), "key");
            var call = Expression.Call(Expression.Constant(store, storeType), method, key);
            return Expression.Lambda<Action<string>>(call, key).Compile();
        }

        private static Func<LambdaExpression, HashSet<string>?> CompileTryEvaluate(
            Type storeType,
            System.Reflection.MethodInfo method,
            object store)
        {
            var expression = Expression.Parameter(typeof(LambdaExpression), "expression");
            var parameterType = method.GetParameters()[0].ParameterType;
            var call = Expression.Call(
                Expression.Constant(store, storeType),
                method,
                Expression.Convert(expression, parameterType));
            return Expression.Lambda<Func<LambdaExpression, HashSet<string>?>>(call, expression).Compile();
        }

        private static Action<string, IReadOnlyList<object?>> CompileUpsertValues(
            Type storeType,
            System.Reflection.MethodInfo method,
            object store)
        {
            var key = Expression.Parameter(typeof(string), "key");
            var values = Expression.Parameter(typeof(IReadOnlyList<object?>), "values");
            var call = Expression.Call(Expression.Constant(store, storeType), method, key, values);
            return Expression.Lambda<Action<string, IReadOnlyList<object?>>>(call, key, values).Compile();
        }

        private static Func<IDisposable> CompileBeginBulkLoad(
            Type storeType,
            System.Reflection.MethodInfo method,
            object store)
        {
            var call = Expression.Call(Expression.Constant(store, storeType), method);
            return Expression.Lambda<Func<IDisposable>>(call).Compile();
        }

        private static Func<string, object?[]?> CompileGetValues(
            Type storeType,
            System.Reflection.MethodInfo method,
            object store)
        {
            var key = Expression.Parameter(typeof(string), "key");
            var call = Expression.Call(Expression.Constant(store, storeType), method, key);
            return Expression.Lambda<Func<string, object?[]?>>(call, key).Compile();
        }
    }
}
