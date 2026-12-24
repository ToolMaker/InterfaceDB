using Idb.Libraries.Implementation.Repositories.Embedded;
using Idb.Storage.Abstractions.Records;
using Idb.Storage.AtlasCore.Sessions;
using Idb.Diagnostics;
using System.Diagnostics;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services;
using Idb.Libraries.Abstractions.Services.Cache;
using Idb.Libraries.Abstractions.Services.Indexes;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Migrations;
using Idb.Libraries.Abstractions.Services.PubSub;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Implementation.Relationships;
using Idb.Libraries.Implementation.Serialization;
using Idb.Libraries.Implementation.Encryption;
using Idb.Storage.AtlasCore;

namespace Idb.Storage.AtlasCore;

/// <summary>
/// Stores serialized InterfaceDB envelopes in AtlasCore while preserving the repository,
/// indexing, encryption, polymorphism, and notification abstractions used by InterfaceDB.
/// </summary>
public sealed partial class AtlasCoreEnvelopeRepository<TContract> :
    IEnvelopeRepository<TContract>,
    IEncryptionKeyMigration<TContract>,
    IPhysicalEnvelopeLookup,
    ICachedEnvelopeSource<TContract>,
    IBatchedEnvelopeRepository<TContract>,
    IIndexedReadWindow,
    IConditionalBatchStorage,
    ICommittedEnvelopeSnapshotSource<TContract>,
    IReportSource<TContract>,
    IRetainedVersionStore<TContract>,
    IEnvelopeRepositoryInitializationStream<TContract>,
    IPersistentSearchIndexCatalogRepository,
    IAtlasCoreRepositoryMaintenance<TContract>,
    IAsyncDisposable
    where TContract : class, IStoredContract<TContract>
{
    public IEnumerable<KeyValuePair<string, TContract>> EnumerateCachedObjects() => _embedded.EnumerateCachedObjects();

    bool ICachedEnvelopeSource<TContract>.IsolatesCachedReads => true;
    internal RelationshipPublication<TContract>? LinkedReads
    {
        get;
        init
        {
            field = value;
            _embedded.LinkedReads = value;
            value?.Bind(this, EnsureRelationshipReadable);
        }
    }

    private void EnsureRelationshipReadable()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Store.ThrowIfUnavailable();
    }

    private readonly IndexedReadWindow _readWindow;
    int IConditionalBatchStorage.MaximumConditionalBatchSize => _options.StoreOptions.MaximumTransactionMutations;
    int IIndexedReadWindow.MaximumKeys => _readWindow.MaximumKeys;

    private readonly IDbContractConfigDto<TContract> _contractConfig;
    private readonly StoragePolicy _storagePolicy;
    private readonly AtlasCoreRepositoryOptions _options;
    private readonly IObjectSerializer<TContract> _serializer;
    private readonly bool _serializerConsumesContext;
    private readonly IEnvelopeLifecycle<TContract> _envelopeLifecycle;
    private readonly IEncryptor _encryptor;
    private readonly IReadOnlyList<IMigration> _migrations;
    private readonly object _initializationGate = new();
    private readonly CancellationTokenSource _maintenanceCancellation = new();
    private readonly string _storeRoot;
    private readonly IReaderAndWriter<TContract> _readerAndWriter;
    private Task? _initializationTask;
    private Task? _hydrationTask;
    private Task? _maintenanceTask;
    private Task? _disposalTask;
    internal IStorageSessionFactory<AtlasCoreOptions, IAtlasCoreSession> SessionFactory { get; init; } =
        AtlasCoreSessionFactory.Instance;
    private IAtlasCoreSession? _store;
    private readonly EnvelopeWriteCoordinator<TContract> _revisions;
    private readonly RecordProtection<TContract>? _protection;
    private readonly RetainedEditingSupport<TContract>? _editing;
    private Exception? _lastMaintenanceError;
    private long _checkpointMutationWatermark;
    private long _compactionMutationWatermark;
    private long _lastCheckpointUtcTicks;
    private long _lastCompactionUtcTicks;

    private readonly EmbeddedRepository<TContract, AtlasCoreRecord> _embedded;

    private int _initialized;
    private int _hydrated;
    private int _disposed;

    public AtlasCoreEnvelopeRepository(
        IDbContractConfigDto<TContract> contractConfig,
        StoragePolicy storagePolicy,
        AtlasCoreRepositoryOptions options,
        IObjectSerializer<TContract> serializer,
        IEnvelopeLifecycle<TContract> envelopeLifecycle,
        IEnvelopeStorageIdentityFactory<TContract> identityFactory,
        IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>> envelopes,
        Func<IObjectEnvelope<TContract>> envelopeFactory,
        IEncryptor encryptor,
        IEnumerable<IMigration> migrations,
        IWriteConflictStrategy<TContract>? writeConflictStrategy = null)
    {
        _contractConfig = contractConfig ?? throw new ArgumentNullException(nameof(contractConfig));
        _storagePolicy = storagePolicy ?? throw new ArgumentNullException(nameof(storagePolicy));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
        _serializerConsumesContext = _serializer is IContextualObjectSerializer<TContract>;
        _envelopeLifecycle = envelopeLifecycle ?? throw new ArgumentNullException(nameof(envelopeLifecycle));
        _readWindow = new(serializer is IRotationAwareObjectSerializer<TContract> ? null : serializer as IParallelEnvelopeDecoder,
            envelopeLifecycle as IParallelEnvelopeLifecycle,
            _storagePolicy.HardwareProfile == StorageHardwareProfile.LowMemory || _options.HardwareProfile == StorageHardwareProfile.LowMemory
                ? Math.Min(64, _options.StoreOptions.StreamingBatchRecords)
                : _options.StoreOptions.StreamingBatchRecords,
            Math.Min(_storagePolicy.NormalizedReadConcurrency, _options.StoreOptions.MaximumParallelReads));
        ArgumentNullException.ThrowIfNull(identityFactory);
        ArgumentNullException.ThrowIfNull(envelopes);
        ArgumentNullException.ThrowIfNull(envelopeFactory);
        _encryptor = encryptor ?? throw new ArgumentNullException(nameof(encryptor));
        _migrations = migrations?.ToArray() ?? [];
        if (string.IsNullOrWhiteSpace(contractConfig.DataRoot))
        {
            throw new InvalidOperationException("Contract configuration must supply a DataRoot directory.");
        }

        var dataRoot = Path.GetFullPath(contractConfig.DataRoot);
        var activeVersion = string.IsNullOrWhiteSpace(contractConfig.ActiveVersion)
            ? "1.0.0"
            : contractConfig.ActiveVersion;
        ValidatePathSegment(activeVersion, nameof(contractConfig.ActiveVersion));
        _storeRoot = Path.GetFullPath(Path.Combine(dataRoot, options.DirectoryName, activeVersion));
        var relativeStoreRoot = Path.GetRelativePath(dataRoot, _storeRoot);
        if (Path.IsPathRooted(relativeStoreRoot)
            || relativeStoreRoot == ".."
            || relativeStoreRoot.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("AtlasCore repository paths must remain under DataRoot.");
        }
        _readerAndWriter = new AtlasCoreReaderAndWriter(this);
        if (storagePolicy.RetainedVersions is { } retention)
        {
            retention.Validate();
            _editing = new(serializer, envelopeLifecycle, CreateSerializerContext);
        }
        _revisions = new(
            _storeRoot,
            serializer,
            envelopeLifecycle,
            writeConflictStrategy,
            _editing,
            CreateSerializerContext);
        _protection = RecordProtection<TContract>.For(contractConfig, "atlas-core", storagePolicy);
        _embedded = new("AtlasCore", () => Store, EnsureInitializedAsync,
            static record => (record.Key, record.Payload), contractConfig, storagePolicy, serializer,
            envelopeLifecycle, identityFactory, envelopes, envelopeFactory, _readWindow, _revisions,
            _protection, _editing, RetainedVersions.Limitation ?? string.Empty, CreateSerializerContext);
    }

    public IReaderAndWriter<TContract> ReaderAndWriter => _readerAndWriter;
    public RetainedVersionCapability RetainedVersions => new(_editing is not null, _editing is null ? "Enable StoragePolicy.RetainedVersions." : null);
    public RetainedVersionStatistics RetentionStatistics => _store?.RetentionStatistics ?? new(0, 0, 0, 0, 0, 0, 0);

    public IReadOnlyList<AtlasPartitionInfo> Partitions => Volatile.Read(ref _store)?.Partitions ?? [];
    public AtlasPartitionMaintenanceStatistics PartitionMaintenanceStatistics => Volatile.Read(ref _store)?.PartitionMaintenanceStatistics ?? default;
    public async ValueTask FlushPartitionMaintenanceAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        await Store.FlushPartitionMaintenanceAsync(cancellationToken).ConfigureAwait(false);
    }
    public async ValueTask<AtlasPartitionSplitResult> SplitBucketAsync(string physicalKey, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        return await Store.SplitBucketAsync(physicalKey, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<IRevisionEditSession<TContract>> BeginEditAsync(string physicalKey,
        Func<TContract, CancellationToken, ValueTask<TContract>> saveAsync, CancellationToken cancellationToken = default)
        => _embedded.BeginEditAsync(physicalKey, saveAsync, cancellationToken);

    public string SearchIndexCatalogDirectory => Path.Combine(_storeRoot, "search-indexes");

    public bool PersistentSearchIndexCatalogEnabled => _protection is null && _encryptor is EncryptionNone;

    public StoragePolicy StoragePolicy => _storagePolicy;

    public AtlasCoreRepositoryOptions Options => _options;

    public AtlasCoreProviderStatus Status
    {
        get
        {
            var total = _embedded.TotalMutations;
            var store = Volatile.Read(ref _store);
            return new AtlasCoreProviderStatus(
                store is not null,
                Math.Max(0, total - Volatile.Read(ref _checkpointMutationWatermark)),
                Math.Max(0, total - Volatile.Read(ref _compactionMutationWatermark)),
                ToTimestamp(Volatile.Read(ref _lastCheckpointUtcTicks)),
                ToTimestamp(Volatile.Read(ref _lastCompactionUtcTicks)),
                Volatile.Read(ref _lastMaintenanceError),
                store?.Statistics)
            {
                HardwareProfile = _options.HardwareProfile
            };
        }
    }

    public ValueTask<bool> ExistsPhysicalAsync(string physicalKey, CancellationToken cancellationToken = default)
        => _embedded.ExistsPhysicalAsync(physicalKey, cancellationToken);

    public bool Exists(string storageKey) => _embedded.Exists(storageKey);

    public bool TryGet(string storageKey, out IReadOnlyList<IObjectEnvelope<TContract>> envelopes)
        => _embedded.TryGet(storageKey, out envelopes);

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
        => EnsureInitializedAsync(_storagePolicy.HydrateOnInitialize, cancellationToken);

    public ValueTask InitializeForSearchIndexCatalogAsync(CancellationToken cancellationToken = default)
        => EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken);

    public async ValueTask<SearchIndexStorageIdentity> GetSearchIndexStorageIdentityAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        return await Store.GetSearchIndexStorageIdentityAsync(cancellationToken).ConfigureAwait(false);
    }

    public IAsyncEnumerable<IObjectEnvelope<TContract>> InitializeAndEnumerateAsync(CancellationToken cancellationToken = default)
        => _embedded.InitializeAndEnumerateAsync(cancellationToken);

    private ValueTask EnsureInitializedAsync(
        bool hydrateOnInitialize,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _protection?.ThrowIfFaulted();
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

    public ValueTask<TContract> WriteAsync(TContract contractInstance, CancellationToken cancellationToken = default)
        => _embedded.WriteAsync(contractInstance, cancellationToken);

    public async ValueTask<IReadOnlyList<TContract>> WriteManyAsync(
        IEnumerable<TContract> contractInstances,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contractInstances);
        var materialized = MaterializeAtomicBatch(
            contractInstances,
            _options.StoreOptions.MaximumTransactionMutations);
        if (materialized.Count == 0)
        {
            return Array.Empty<TContract>();
        }

        if (materialized.Count == 1)
            return new[] { await WriteAsync(materialized[0], cancellationToken).ConfigureAwait(false) };

        return await _embedded.WriteBatchAsync(materialized, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<bool> DeleteAsync(TContract contractInstance, CancellationToken cancellationToken = default)
        => _embedded.DeleteAsync(contractInstance, cancellationToken);

    public IAsyncEnumerable<IObjectEnvelope<TContract>> GetAsync(
        string storageKey, CancellationToken cancellationToken = default) => _embedded.GetAsync(storageKey, cancellationToken);

    public ValueTask<ICommittedEnvelopeSnapshot<TContract>?> CaptureCommittedAsync(
        IObjectEnvelope<TContract> identity, int maximumBytes, CancellationToken cancellationToken = default)
        => _embedded.CaptureCommittedAsync(identity, maximumBytes, cancellationToken);

    public ValueTask<IObjectEnvelope<TContract>?> GetPhysicalAsync(
        string physicalStorageKey, CancellationToken cancellationToken = default)
        => _embedded.GetPhysicalAsync(physicalStorageKey, cancellationToken);

    public ValueTask<IReadOnlyList<IObjectEnvelope<TContract>>> GetPhysicalManyAsync(
        IReadOnlyList<string> physicalStorageKeys, CancellationToken cancellationToken = default)
        => _embedded.GetPhysicalManyAsync(physicalStorageKeys, cancellationToken);

    bool IReportSource<TContract>.SupportsReportScan => true;

    IAsyncEnumerable<TContract> IReportSource<TContract>.ScanForReportAsync(CancellationToken cancellationToken)
        => _embedded.ScanForReportAsync(cancellationToken);

    public IAsyncEnumerable<IObjectEnvelope<TContract>> EnumerateAsync(CancellationToken cancellationToken = default)
        => _embedded.EnumerateAsync(cancellationToken);

    public IAsyncEnumerable<IObjectEnvelope<TContract>> EnumerateByImplementationTypeAsync<TImplementation>(
        CancellationToken cancellationToken = default) where TImplementation : class, TContract
        => _embedded.EnumerateByImplementationTypeAsync<TImplementation>(cancellationToken);

    public async ValueTask<AtlasCoreCheckpointResult> CheckpointAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        var mutationWatermark = _embedded.TotalMutations;
        var result = await Store.CheckpointAsync(cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _checkpointMutationWatermark, mutationWatermark);
        Volatile.Write(ref _lastCheckpointUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
        Volatile.Write(ref _lastMaintenanceError, null);
        return result;
    }

    public async ValueTask<AtlasCoreCompactionResult> CompactAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        var scheduler = Volatile.Read(ref _compactionScheduler);
        return scheduler is null ? await CompactLegacyCoreAsync(cancellationToken).ConfigureAwait(false)
            : await scheduler.ObserveAsync(CompactLegacyCoreAsync, SummarizeLegacy, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<AtlasCoreCompactionResult> CompactLegacyCoreAsync(CancellationToken cancellationToken)
    {
        var mutationWatermark = _embedded.TotalMutations;
        var result = await Store.CompactAsync(_options.CompactionOptions, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _compactionMutationWatermark, mutationWatermark);
        Volatile.Write(ref _checkpointMutationWatermark, mutationWatermark);
        Volatile.Write(ref _lastCompactionUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
        Volatile.Write(ref _lastCheckpointUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
        Volatile.Write(ref _lastMaintenanceError, null);
        return result;
    }

    public async ValueTask<AtlasCoreIntegrityResult> VerifyIntegrityAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        return await Store.VerifyIntegrityAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<AtlasCoreBackupResult> BackupAsync(
        string destinationDirectory,
        AtlasCoreBackupOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        using var writeGuard = await _revisions.AcquireMaintenanceAsync(cancellationToken).ConfigureAwait(false);
        return await Store.BackupAsync(destinationDirectory, options, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<AtlasCoreMigrationResult> MigrateFromAsync(
        string sourceStoreDirectory,
        string sourceVersion,
        AtlasCoreMigrationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceStoreDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceVersion);
        options ??= new AtlasCoreMigrationOptions();
        options.Validate();
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        var sourceRoot = Path.GetFullPath(sourceStoreDirectory);
        if (IsPathWithin(sourceRoot, _storeRoot) || IsPathWithin(_storeRoot, sourceRoot))
        {
            throw new ArgumentException(
                "The source migration store and active AtlasCore store must be separate trees.",
                nameof(sourceStoreDirectory));
        }

        var activeVersion = _contractConfig.ActiveVersion ?? "1.0.0";
        var stopwatch = Stopwatch.StartNew();
        var engine = new AtlasCoreMigrationEngine<TContract>(
            activeVersion,
            _encryptor,
            _migrations,
            CreateEncryptionContext);
        var failures = new List<AtlasCoreMigrationFailure>();
        var pending = new List<TContract>(options.BatchSize);
        var examined = 0;
        var migrated = 0;
        var alreadyPresent = 0;
        await using var source = await SessionFactory.OpenAsync(
            sourceRoot,
            options.SourceStoreOptions ?? _options.StoreOptions,
            cancellationToken).ConfigureAwait(false);
        await foreach (var record in source.StreamAllAsync(cancellationToken).ConfigureAwait(false))
        {
            examined++;
            if (await Store.ContainsKeyAsync(record.Key, cancellationToken).ConfigureAwait(false))
            {
                alreadyPresent++;
                continue;
            }

            try
            {
                _embedded.ValidateStoredPayload(record.Payload, "Migration source payload");
                if (_protection is not null)
                    await _protection.VerifyAsync(record.Key, record.Payload, cancellationToken, sourceVersion)
                        .ConfigureAwait(false);
                var migrationResult = engine.Migrate(record.Key, sourceVersion, record.Payload);
                var migratedContract = migrationResult.Contract;
                var envelope = await _envelopeLifecycle.WrapAsync(migratedContract).ConfigureAwait(false);
                envelope.EnvelopeCacheKey = record.Key;
                envelope.VersionTag = activeVersion;
                envelope.Location = record.Key;
                envelope.ImplementationTypeName = migratedContract.GetType().AssemblyQualifiedName
                    ?? migratedContract.GetType().FullName
                    ?? migratedContract.GetType().Name;
                envelope.ExtensionMetadata = migrationResult.ExtensionMetadata?.ToArray();
                var sourceRevision = ContextualObjectSerialization.ReadRevision(
                    _serializer,
                    record.Payload,
                    CreateSerializerContext(record.Key));
                EnvelopeWriteCoordinator<TContract>.SetCondition(envelope, new EnvelopeWriteCondition(0,
                    sourceRevision > 0 ? EnvelopeRevisionAction.Import : EnvelopeRevisionAction.Advance,
                    sourceRevision, ExpectedMissing: true));
                envelope.State = StorageObjectState.Active;
                if (_envelopeLifecycle is IEnvelopeFieldBinding<TContract> fieldBinding) fieldBinding.BindFields(envelope);
                pending.Add(_envelopeLifecycle.Unwrap(envelope));
                if (pending.Count == options.BatchSize)
                {
                    _ = await WriteManyAsync(pending, cancellationToken).ConfigureAwait(false);
                    migrated += pending.Count;
                    pending.Clear();
                }
            }
            catch (Exception exception) when (
                options.ContinueOnError && exception is not OperationCanceledException)
            {
                failures.Add(new AtlasCoreMigrationFailure(record.Key, exception.Message));
            }
        }

        if (pending.Count > 0)
        {
            _ = await WriteManyAsync(pending, cancellationToken).ConfigureAwait(false);
            migrated += pending.Count;
        }

        AtlasCoreCheckpointResult? checkpoint = null;
        if (migrated > 0)
        {
            checkpoint = await CheckpointAsync(cancellationToken).ConfigureAwait(false);
        }

        if (options.VerifyAfterMigration)
        {
            var integrity = await Store.VerifyIntegrityAsync(cancellationToken).ConfigureAwait(false);
            if (!integrity.IsValid)
            {
                throw new InvalidDataException(
                    "AtlasCore migration completed but integrity verification failed: "
                    + string.Join("; ", integrity.Failures));
            }
        }

        stopwatch.Stop();
        return new AtlasCoreMigrationResult(
            sourceRoot,
            sourceVersion,
            activeVersion,
            examined,
            migrated,
            alreadyPresent,
            failures,
            checkpoint,
            stopwatch.Elapsed);
    }

    public IContractSubscription SubscribeToAdded(
        Func<IObjectEnvelope<TContract>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null)
        => _embedded.SubscribeToAdded(handler, keepAlive);

    public IContractSubscription SubscribeToRemoved(
        Func<IObjectEnvelope<TContract>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null)
        => _embedded.SubscribeToRemoved(handler, keepAlive);

    public IContractSubscription SubscribeToStored(
        Func<IObjectEnvelope<TContract>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null)
        => _embedded.SubscribeToStored(handler, keepAlive);

    public IContractSubscription SubscribeToDeleted(
        Func<IObjectEnvelope<TContract>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null)
        => _embedded.SubscribeToDeleted(handler, keepAlive);

    public ValueTask ContractAdded(IObjectEnvelope<TContract> @event, CancellationToken cancellationToken = default)
        => _embedded.ContractAdded(@event, cancellationToken);

    public ValueTask ContractRemoved(IObjectEnvelope<TContract> @event, CancellationToken cancellationToken = default)
        => _embedded.ContractRemoved(@event, cancellationToken);

    public ValueTask ContractStored(IObjectEnvelope<TContract> @event, CancellationToken cancellationToken = default)
        => _embedded.ContractStored(@event, cancellationToken);

    public ValueTask ContractDeleted(IObjectEnvelope<TContract> @event, CancellationToken cancellationToken = default)
        => _embedded.ContractDeleted(@event, cancellationToken);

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

        var maintenance = Volatile.Read(ref _maintenanceTask);
        if (maintenance is not null)
        {
            try
            {
                await maintenance.ConfigureAwait(false);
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
            if (_options.CheckpointOnDispose
                && _embedded.TotalMutations > Volatile.Read(ref _checkpointMutationWatermark))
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
            _embedded.Dispose();
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }

        if (failures is not null)
        {
            throw new AggregateException("AtlasCore repository disposal encountered one or more failures.", failures);
        }
    }

    private IAtlasCoreSession Store => Volatile.Read(ref _store)
        ?? throw new InvalidOperationException("AtlasCore repository has not been initialized.");

    private async Task InitializeCoreAsync()
    {
        Directory.CreateDirectory(_storeRoot);
        if (!PersistentSearchIndexCatalogEnabled)
        {
            PurgePlaintextSearchIndexCatalogs();
        }
        var store = await SessionFactory.OpenAsync(_storeRoot, _options.StoreOptions with { Telemetry = _storagePolicy.Telemetry ?? _options.StoreOptions.Telemetry }).ConfigureAwait(false);
        try
        {
            if (_storagePolicy.RetainedVersions is { } retention) store.EnableRetainedVersions(retention);
            var inventory = await store.GetKeyInventoryAsync().ConfigureAwait(false);
            _readWindow.ObserveSize(inventory.MaximumFrameBytes);
            foreach (var key in inventory.Keys)
            {
                _embedded.CacheEnvelopeSkeleton(key);
            }

            Volatile.Write(ref _store, store);
            if (_options.EnableBackgroundMaintenance)
            {
                _maintenanceTask = RunMaintenanceAsync(_maintenanceCancellation.Token);
            }

            Volatile.Write(ref _initialized, 1);
        }
        catch
        {
            Interlocked.CompareExchange(ref _store, null, store);
            await store.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task HydrateAfterInitializationAsync(Task initialization)
    {
        await initialization.ConfigureAwait(false);
        await _embedded.HydrateAsync().ConfigureAwait(false);
        Volatile.Write(ref _hydrated, 1);
    }

    private async Task RunMaintenanceAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_options.CheckpointInterval);
        var lastCompaction = Stopwatch.GetTimestamp();
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                var total = _embedded.TotalMutations;
                if (total - Volatile.Read(ref _checkpointMutationWatermark)
                    >= _options.MinimumMutationsPerCheckpoint)
                {
                    await CheckpointAsync(cancellationToken).ConfigureAwait(false);
                }

                if (_options.CompactionSchedule is not null || _options.ConcurrentCompaction is not null)
                {
                    await RunCompactionAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                else if (Stopwatch.GetElapsedTime(lastCompaction) >= _options.CompactionInterval
                    && total - Volatile.Read(ref _compactionMutationWatermark)
                    >= _options.MinimumMutationsPerCompaction)
                {
                    await CompactAsync(cancellationToken).ConfigureAwait(false);
                    lastCompaction = Stopwatch.GetTimestamp();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                Volatile.Write(ref _lastMaintenanceError, exception);
                Idb.Diagnostics.DatabaseTelemetryScope.Start(_storagePolicy.Telemetry ?? _options.StoreOptions.Telemetry,
                    Idb.Diagnostics.DatabaseComponent.Atlas, Idb.Diagnostics.DatabaseOperation.Execute, log: true).Fail(exception);
            }
        }
    }

    async ValueTask<EncryptionRotationResult> IEncryptionKeyMigration<TContract>.MigrateKeysAsync(
        IKeyProvider? previousKeys, EncryptionKeyMigrationChecks? checks, CancellationToken cancellationToken)
    {
        var migration = new StorageKeyMigration<TContract>(_contractConfig, "atlas-core", _serializer,
            previousKeys, _storagePolicy.NormalizedMaximumStoredObjectBytes);
        if (!File.Exists(Path.Combine(_storeRoot, "storage-format.idbatlas")))
            throw new InvalidDataException("The active AtlasCore generation is missing.");
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        var keys = await Store.GetKeysSnapshotAsync(cancellationToken).ConfigureAwait(false);
        async ValueTask<byte[]> Read(string key, CancellationToken token)
        {
            var bytes = await Store.GetAsync(key, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("A record disappeared during key migration.");
            if (_protection is not null) await _protection.VerifyAsync(key, bytes, token).ConfigureAwait(false);
            return bytes;
        }
        return await migration.RunAsync(keys, Read, _embedded.ReplaceEncryptedPayloadIfUnchangedAsync, cancellationToken, checks)
            .ConfigureAwait(false);
    }

    private byte[] CreateEncryptionContext(string physicalKey)
        => StorageEncryptionContext.Create(_contractConfig, "atlas-core", physicalKey);

    // Only contextual serializers consume associated data. Migration decrypts directly
    // and retains CreateEncryptionContext independently of the serializer capability.
    private byte[] CreateSerializerContext(string physicalKey)
        => _serializerConsumesContext ? CreateEncryptionContext(physicalKey) : Array.Empty<byte>();

    private void PurgePlaintextSearchIndexCatalogs()
    {
        var directory = SearchIndexCatalogDirectory;
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(path);
            if ((name.StartsWith("catalog-", StringComparison.Ordinal)
                    && name.Contains(".idbsidx", StringComparison.Ordinal))
                || name.StartsWith(".creating-", StringComparison.Ordinal))
            {
                File.Delete(path);
            }
        }
    }

    internal static void ValidatePathSegment(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value is "." or ".."
            || Path.IsPathRooted(value)
            || value.Contains('/')
            || value.Contains('\\')
            || value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("AtlasCore repository path components must be single safe directory names.", parameterName);
        }
    }

    private static DateTimeOffset? ToTimestamp(long utcTicks) =>
        utcTicks == 0 ? null : new DateTimeOffset(utcTicks, TimeSpan.Zero);

    private static bool IsPathWithin(string candidatePath, string parentPath)
    {
        var candidate = Path.GetFullPath(candidatePath);
        var parent = Path.GetFullPath(parentPath);
        if (string.Equals(candidate, parent, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = parent.EndsWith(Path.DirectorySeparatorChar)
            ? parent
            : parent + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<TContract> MaterializeAtomicBatch(
        IEnumerable<TContract> source,
        int maximumCount)
    {
        var materialized = new List<TContract>(Math.Min(maximumCount, 256));
        foreach (var item in source)
        {
            if (materialized.Count >= maximumCount)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(source),
                    $"An AtlasCore atomic batch may contain at most {maximumCount:N0} records.");
            }
            materialized.Add(item);
        }
        return materialized;
    }

    private sealed class AtlasCoreReaderAndWriter : IReaderAndWriter<TContract>
    {
        public AtlasCoreReaderAndWriter(AtlasCoreEnvelopeRepository<TContract> owner)
        {
            Reader = new AtlasCoreObjectReader(owner);
            Writer = new AtlasCoreObjectWriter(owner);
        }

        public IObjectReader<TContract> Reader { get; }

        public IObjectWriter<TContract> Writer { get; }
    }

    private sealed class AtlasCoreObjectReader(AtlasCoreEnvelopeRepository<TContract> owner)
        : IObjectReader<TContract>
    {
        public async Task<TContract> ReadAsync(
            FileInfo file,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(file);
            var envelope = await owner.GetPhysicalAsync(
                Path.GetFileNameWithoutExtension(file.Name),
                cancellationToken).ConfigureAwait(false);
            return envelope?.ObjectInstance
                ?? throw new FileNotFoundException("AtlasCore object was not found.", file.FullName);
        }
    }

    private sealed class AtlasCoreObjectWriter(AtlasCoreEnvelopeRepository<TContract> owner)
        : IObjectWriter<TContract>, IRevisionFloor
    {
        long IRevisionFloor.ReadRevisionFloor() => owner._revisions.ReadRevisionFloor();

        public ValueTask<TContract> WriteAsync(
            TContract envalope,
            CancellationToken cancellationToken = default) => owner.WriteAsync(envalope, cancellationToken);

        public ValueTask<IReadOnlyList<TContract>> WriteManyAsync(
            IEnumerable<TContract> envalopes,
            CancellationToken cancellationToken = default) => owner.WriteManyAsync(envalopes, cancellationToken);
    }
}
