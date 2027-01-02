// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using InterfaceDB.Contracts;
using InterfaceDB.Contracts.Migrations;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Maintenance;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.SegmentCore.Sessions;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Repositories.Reporting;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Adapters.Embedded;

/// <summary>
/// Stores serialized InterfaceDB envelopes in SegmentCore while preserving the repository,
/// indexing, encryption, polymorphism, and notification abstractions used by InterfaceDB.
/// </summary>
public sealed class SegmentCoreEnvelopeRepository<TContract> :
    IEnvelopeRepository<TContract>,
    IEncryptionKeyMigration<TContract>,
    IPhysicalEnvelopeLookup,
    ICachedEnvelopeSource<TContract>,
    ICommittedEnvelopeSnapshotSource<TContract>,
    IReportSource<TContract>,
    IRetainedVersionStore<TContract>,
    IBatchedEnvelopeRepository<TContract>,
    IIndexedReadWindow,
    IConditionalBatchStorage,
    IEnvelopeRepositoryInitializationStream<TContract>,
    IPersistentSearchIndexCatalogRepository,
    ISegmentCoreRepositoryMaintenance<TContract>,
    ICompactionMaintenance<TContract>,
    IStorageCommitBarrier,
    IAsyncDisposable
    where TContract : class, IStoredContract<TContract>
{
    public IEnumerable<KeyValuePair<string, TContract>> EnumerateCachedObjects() => _embedded.EnumerateCachedObjects();

    bool ICachedEnvelopeSource<TContract>.IsolatesCachedReads => true;
    internal IScalarSnapshotCache<TContract>? CacheCopies { init => _embedded.CacheCopies = value; }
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
        _lifetime.ThrowIfDisposed();
        Store.ThrowIfUnavailable();
    }

    private readonly IndexedReadWindow _readWindow;
    int IConditionalBatchStorage.MaximumConditionalBatchSize => TransactionWriteAheadLog.MaximumMutations;
    int IConditionalBatchStorage.MaximumConditionalBatchBytes => InterfaceDB.Engine.Storage.SegmentCore.ObjectLog.ObjectLogFormat.MaximumFrameBytes;
    int IIndexedReadWindow.MaximumKeys => _readWindow.MaximumKeys;

    private readonly IDbContractConfigDto<TContract> _contractConfig;
    private readonly StoragePolicy _storagePolicy;
    private readonly SegmentCoreRepositoryOptions _options;
    private readonly IObjectSerializer<TContract> _serializer;
    private readonly bool _serializerConsumesContext;
    private readonly IEnvelopeLifecycle<TContract> _envelopeLifecycle;
    private readonly IEncryptor _encryptor;
    private readonly IReadOnlyList<IMigration> _migrations;
    private readonly string _storeRoot;
    private readonly IReaderAndWriter<TContract> _readerAndWriter;
    private readonly LogMaintenance _maintenance;
    private readonly LogSessionLifetime<ISegmentCoreSession, SegmentCoreCheckpointResult> _lifetime;
    internal IStorageSessionFactory<SegmentCoreOptions, ISegmentCoreSession> SessionFactory { get; init; } =
        SegmentCoreSessionFactory.Instance;
    private readonly EnvelopeWriteCoordinator<TContract> _revisions;
    private readonly RecordProtection<TContract>? _protection;
    private readonly RetainedEditingSupport<TContract>? _editing;
    private readonly EmbeddedRepository<TContract, SegmentCoreRecord> _embedded;

    public SegmentCoreEnvelopeRepository(
        IDbContractConfigDto<TContract> contractConfig,
        StoragePolicy storagePolicy,
        SegmentCoreRepositoryOptions options,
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
                ? Math.Min(64, _options.StoreOptions.ReadOptions.StreamingBatchRecords)
                : _options.StoreOptions.ReadOptions.StreamingBatchRecords,
            Math.Min(_storagePolicy.NormalizedReadConcurrency, _options.StoreOptions.ReadOptions.MaximumParallelReads),
            _storagePolicy.ReadExecutionPolicy);
        ArgumentNullException.ThrowIfNull(identityFactory);
        ArgumentNullException.ThrowIfNull(envelopes);
        ArgumentNullException.ThrowIfNull(envelopeFactory);
        _encryptor = encryptor ?? throw new ArgumentNullException(nameof(encryptor));
        var catalogProtection = SearchIndexProtection.For(contractConfig, "segment-core", _encryptor, _serializer);
        _migrations = migrations?.ToArray() ?? [];
        if (string.IsNullOrWhiteSpace(contractConfig.DataRoot))
        {
            throw new InvalidOperationException("Contract configuration must supply a DataRoot directory.");
        }

        _storeRoot = Path.Combine(
            Path.GetFullPath(contractConfig.DataRoot),
            options.DirectoryName,
            string.IsNullOrWhiteSpace(contractConfig.ActiveVersion) ? "1.0.0" : contractConfig.ActiveVersion);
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
        _readerAndWriter = new LogReaderAndWriter<TContract>(this, _revisions, "SegmentCore");
        _protection = RecordProtection<TContract>.For(contractConfig, "segment-core", storagePolicy);
        _catalog = new(_storeRoot, _encryptor, _protection is not null, catalogProtection);
        _embedded = new("SegmentCore", () => Store, EnsureInitializedAsync,
            static record => (record.Key, record.Payload), contractConfig, storagePolicy, serializer,
            envelopeLifecycle, identityFactory, envelopes, envelopeFactory, _readWindow, _revisions,
            _protection, _editing, RetainedVersions.Limitation ?? string.Empty, CreateSerializerContext);
        _maintenance = new(options, storagePolicy.Telemetry ?? options.StoreOptions.Telemetry,
            InterfaceDB.Engine.Diagnostics.DatabaseComponent.SegmentCore);
        _lifetime = new("SegmentCore", _embedded, _maintenance, OpenStoreAsync, CreateScheduler, CompactInBackgroundAsync);
    }

    public IReaderAndWriter<TContract> ReaderAndWriter => _readerAndWriter;

    public RetainedVersionCapability RetainedVersions => new(_editing is not null, _editing is null ? "Enable StoragePolicy.RetainedVersions before opening the repository." : null);
    public RetainedVersionStatistics RetentionStatistics => _lifetime.RetentionStatistics;

    public ValueTask<IRevisionEditSession<TContract>> BeginEditAsync(string physicalKey,
        Func<TContract, CancellationToken, ValueTask<TContract>> saveAsync, CancellationToken cancellationToken = default)
        => _embedded.BeginEditAsync(physicalKey, saveAsync, cancellationToken);

    private readonly LogCatalog _catalog;
    public string SearchIndexCatalogDirectory => _catalog.Path;
    IIndexCatalogProtection? IPersistentSearchIndexCatalogRepository.CatalogProtection => _catalog.Protection;
    public bool PersistentSearchIndexCatalogEnabled => _catalog.Enabled;

    public StoragePolicy StoragePolicy => _storagePolicy;

    public SegmentCoreRepositoryOptions Options => _options;

    public SegmentCoreProviderStatus Status
    {
        get
        {
            var total = _embedded.TotalMutations;
            var store = _lifetime.Current;
            return new SegmentCoreProviderStatus(
                store is not null,
                _maintenance.SinceCheckpoint(total),
                _maintenance.SinceCompaction(total),
                _maintenance.LastCheckpoint,
                _maintenance.LastCompaction,
                _maintenance.Error,
                store?.Statistics)
            {
                HardwareProfile = _options.HardwareProfile,
                CompactionObservationFailures = _lifetime.Scheduler?.ObservationFailureCount ?? 0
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

    public ValueTask<SearchIndexStorageIdentity> GetSearchIndexStorageIdentityAsync(
        CancellationToken cancellationToken = default)
        => _lifetime.IdentityAsync(cancellationToken);

    IAsyncEnumerable<InitialIndexRow<TContract>>? IEnvelopeRepositoryInitializationStream<TContract>.TryInitializeIndex(CancellationToken token)
        => _embedded.TryInitializeIndex(token);

    public IAsyncEnumerable<IObjectEnvelope<TContract>> InitializeAndEnumerateAsync(CancellationToken cancellationToken = default)
        => _embedded.InitializeAndEnumerateAsync(cancellationToken);

    private ValueTask EnsureInitializedAsync(bool hydrateOnInitialize, CancellationToken cancellationToken)
        => _lifetime.EnsureInitializedAsync(hydrateOnInitialize, cancellationToken);

    public ValueTask<TContract> WriteAsync(TContract contractInstance, CancellationToken cancellationToken = default)
        => _embedded.WriteAsync(contractInstance, cancellationToken);

    public ValueTask<IReadOnlyList<TContract>> WriteManyAsync(
        IEnumerable<TContract> contractInstances, CancellationToken cancellationToken = default)
        => _embedded.WriteManyAsync(contractInstances, cancellationToken);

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

    /// <summary>Confirm completed writes on the live session without opening a replacement store.</summary>
    public ValueTask FlushCommitsAsync(CancellationToken cancellationToken = default)
        => _lifetime.FlushCommitsAsync(cancellationToken);

    public ValueTask<SegmentCoreCheckpointResult> CheckpointAsync(CancellationToken cancellationToken = default)
        => _lifetime.CheckpointAsync(cancellationToken);

    public async ValueTask<SegmentCoreCompactionResult> CompactAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        var scheduler = _lifetime.Scheduler;
        return scheduler is null
            ? await CompactCoreAsync(cancellationToken).ConfigureAwait(false)
            : await scheduler.ObserveAsync(CompactCoreAsync, SummarizeCompaction, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<SegmentCoreCompactionResult> CompactCoreAsync(CancellationToken cancellationToken)
    {
        var mutationWatermark = _embedded.TotalMutations;
        var result = await Store.CompactAsync(_options.CompactionOptions, cancellationToken).ConfigureAwait(false);
        _maintenance.Compacted(mutationWatermark);
        return result;
    }

    private CompactionWorkResult SummarizeCompaction(SegmentCoreCompactionResult result) =>
        new(result.FramesCopied, result.BytesCopied, result.BytesReclaimed,
            RetentionStatistics.RetainedBytes, result.IsPartial);

    public IMaintenanceSubscription SubscribeMaintenance(
        Func<MaintenanceNotification, CancellationToken, ValueTask> handler, CancellationToken lifetime = default) =>
        GetCompactionScheduler().SubscribeMaintenance(handler, lifetime);

    public async ValueTask<CompactionEstimate> EstimateCompactionAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        return await Store.GetCompactionEstimateAsync(_options.CompactionOptions, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<CompactionRunResult> RunCompactionAsync(bool manual = false, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        return await GetCompactionScheduler().RunAsync(manual, cancellationToken).ConfigureAwait(false);
    }

    private CompactionScheduler GetCompactionScheduler() => _lifetime.GetScheduler();

    private CompactionScheduler CreateScheduler()
        => new(
        token => Store.GetCompactionEstimateAsync(_options.CompactionOptions, token),
        async token => SummarizeCompaction(await CompactCoreAsync(token).ConfigureAwait(false)),
        _options.CompactionSchedule);

    public async ValueTask<SegmentCoreIntegrityResult> VerifyIntegrityAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        return await Store.VerifyIntegrityAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<SegmentCoreBackupResult> BackupAsync(
        string destinationDirectory,
        SegmentCoreBackupOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        using var writeGuard = await _revisions.AcquireMaintenanceAsync(cancellationToken).ConfigureAwait(false);
        return await Store.BackupAsync(destinationDirectory, options, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<SegmentCoreMigrationResult> MigrateFromAsync(
        string sourceStoreDirectory,
        string sourceVersion,
        SegmentCoreMigrationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceStoreDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceVersion);
        options ??= new SegmentCoreMigrationOptions();
        options.Validate();
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        var sourceRoot = Path.GetFullPath(sourceStoreDirectory);
        if (LogMigrationRunner<TContract>.IsPathWithin(sourceRoot, _storeRoot) || LogMigrationRunner<TContract>.IsPathWithin(_storeRoot, sourceRoot))
        {
            throw new ArgumentException(
                "The source migration store and active SegmentCore store must be separate trees.",
                nameof(sourceStoreDirectory));
        }

        var activeVersion = _contractConfig.ActiveVersion ?? "1.0.0";
        var stopwatch = Stopwatch.StartNew();
        var engine = new SegmentCoreMigrationEngine<TContract>(
            ContractMigrationCodecs.Resolve(_serializer),
            activeVersion,
            _encryptor,
            _migrations,
            CreateEncryptionContext, _storagePolicy.StringCompression);
        var runner = new LogMigrationRunner<TContract>(engine, _envelopeLifecycle, this, Store,
            _protection, _embedded.ValidateStoredPayload);
        await using var source = await SessionFactory.OpenAsync(
            sourceRoot,
            options.SourceStoreOptions ?? _options.StoreOptions,
            cancellationToken).ConfigureAwait(false);
        var (examined, migrated, alreadyPresent, failures) = await runner.RunAsync(source, _embedded.Unpack,
            new(sourceVersion, activeVersion, options.BatchSize, options.ContinueOnError),
            static (key, message) => new SegmentCoreMigrationFailure(key, message), cancellationToken).ConfigureAwait(false);

        SegmentCoreCheckpointResult? checkpoint = null;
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
                    "SegmentCore migration completed but integrity verification failed: "
                    + string.Join("; ", integrity.Failures));
            }
        }

        stopwatch.Stop();
        return new SegmentCoreMigrationResult(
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

    public ValueTask DisposeAsync() => _lifetime.DisposeAsync();

    private ISegmentCoreSession Store => _lifetime.Store;

    private async ValueTask<ISegmentCoreSession> OpenStoreAsync()
    {
        InterfaceDB.Engine.Storage.Files.FilePublisher.EnsureDirectory(_options.StoreOptions.DurableFileSystem, _storeRoot);
        _catalog.Prepare(static name => name.StartsWith("catalog-", StringComparison.Ordinal)
            && (name.EndsWith(".idbsidx", StringComparison.Ordinal)
                || name.Contains(".idbsidx.creating-", StringComparison.Ordinal)));
        return await SessionFactory.OpenAsync(_storeRoot,
            _options.StoreOptions with { Telemetry = _storagePolicy.Telemetry ?? _options.StoreOptions.Telemetry,
                RetainedVersions = _storagePolicy.RetainedVersions ?? _options.StoreOptions.RetainedVersions }).ConfigureAwait(false);
    }

    private async ValueTask CompactInBackgroundAsync(bool scheduled, CancellationToken token)
    {
        if (scheduled) await RunCompactionAsync(cancellationToken: token).ConfigureAwait(false);
        else await CompactAsync(token).ConfigureAwait(false);
    }

    async ValueTask<EncryptionRotationResult> IEncryptionKeyMigration<TContract>.MigrateKeysAsync(
        IKeyProvider? previousKeys, EncryptionKeyMigrationChecks? checks, CancellationToken cancellationToken)
    {
        var migration = new StorageKeyMigration<TContract>(_contractConfig, "segment-core", _serializer,
            previousKeys, _storagePolicy.NormalizedMaximumStoredObjectBytes, compression: _storagePolicy.StringCompression);
        if (!File.Exists(Path.Combine(_storeRoot, "storage-format.manifest")))
            throw new InvalidDataException("The active SegmentCore generation is missing.");
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        return await LogKeyMigration.RunAsync(migration, Store, _protection,
            _embedded.ReplaceEncryptedPayloadIfUnchangedAsync, checks, cancellationToken).ConfigureAwait(false);
    }

    private byte[] CreateEncryptionContext(string physicalKey)
        => StorageEncryptionContext.Create(_contractConfig, "segment-core", physicalKey);

    // Only contextual serializers consume associated data. Migration decrypts directly
    // and retains CreateEncryptionContext independently of the serializer capability.
    private byte[] CreateSerializerContext(string physicalKey)
        => _serializerConsumesContext ? CreateEncryptionContext(physicalKey) : Array.Empty<byte>();

}
