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
using InterfaceDB.Engine.Reads;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.Atlas.Sessions;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Repositories.Reporting;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Adapters.Embedded;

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
    int IConditionalBatchStorage.MaximumConditionalBatchSize => _options.StoreOptions.MaximumTransactionMutations;
    int IConditionalBatchStorage.MaximumConditionalBatchBytes => _options.StoreOptions.MaximumTransactionLogRecordBytes;
    int IIndexedReadWindow.MaximumKeys => _readWindow.MaximumKeys;

    private readonly IDbContractConfigDto<TContract> _contractConfig;
    private readonly StoragePolicy _storagePolicy;
    private readonly AtlasCoreRepositoryOptions _options;
    private readonly IObjectSerializer<TContract> _serializer;
    private readonly bool _serializerConsumesContext;
    private readonly IEnvelopeLifecycle<TContract> _envelopeLifecycle;
    private readonly IEncryptor _encryptor;
    private readonly IReadOnlyList<IMigration> _migrations;
    private readonly string _storeRoot;
    private readonly IReaderAndWriter<TContract> _readerAndWriter;
    private readonly LogMaintenance _maintenance;
    private readonly LogSessionLifetime<IAtlasCoreSession, AtlasCoreCheckpointResult> _lifetime;
    internal IStorageSessionFactory<AtlasCoreOptions, IAtlasCoreSession> SessionFactory { get; init; } =
        AtlasCoreSessionFactory.Instance;
    private readonly EnvelopeWriteCoordinator<TContract> _revisions;
    private readonly RecordProtection<TContract>? _protection;
    private readonly RetainedEditingSupport<TContract>? _editing;
    private readonly EmbeddedRepository<TContract, AtlasCoreRecord> _embedded;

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
            Math.Min(_storagePolicy.NormalizedReadConcurrency, _options.StoreOptions.MaximumParallelReads),
            _storagePolicy.ReadExecutionPolicy);
        ArgumentNullException.ThrowIfNull(identityFactory);
        ArgumentNullException.ThrowIfNull(envelopes);
        ArgumentNullException.ThrowIfNull(envelopeFactory);
        _encryptor = encryptor ?? throw new ArgumentNullException(nameof(encryptor));
        var catalogProtection = SearchIndexProtection.For(contractConfig, "atlas-core", _encryptor, _serializer);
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
        _readerAndWriter = new LogReaderAndWriter<TContract>(this, _revisions, "AtlasCore");
        _protection = RecordProtection<TContract>.For(contractConfig, "atlas-core", storagePolicy);
        _catalog = new(_storeRoot, _encryptor, _protection is not null, catalogProtection);
        _embedded = new("AtlasCore", () => Store, EnsureInitializedAsync,
            static record => (record.Key, record.Payload), contractConfig, storagePolicy, serializer,
            envelopeLifecycle, identityFactory, envelopes, envelopeFactory, _readWindow, _revisions,
            _protection, _editing, RetainedVersions.Limitation ?? string.Empty, CreateSerializerContext);
        _maintenance = new(options, storagePolicy.Telemetry ?? options.StoreOptions.Telemetry,
            InterfaceDB.Engine.Diagnostics.DatabaseComponent.Atlas);
        _lifetime = new("AtlasCore", _embedded, _maintenance, OpenStoreAsync, CreateScheduler, CompactInBackgroundAsync);
    }

    public IReaderAndWriter<TContract> ReaderAndWriter => _readerAndWriter;
    public RetainedVersionCapability RetainedVersions => new(_editing is not null, _editing is null ? "Enable StoragePolicy.RetainedVersions." : null);
    public RetainedVersionStatistics RetentionStatistics => _lifetime.RetentionStatistics;

    public IReadOnlyList<AtlasPartitionInfo> Partitions => _lifetime.Current?.Partitions ?? [];
    public AtlasPartitionMaintenanceStatistics PartitionMaintenanceStatistics => _lifetime.Current?.PartitionMaintenanceStatistics ?? default;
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

    private readonly LogCatalog _catalog;
    public string SearchIndexCatalogDirectory => _catalog.Path;
    IIndexCatalogProtection? IPersistentSearchIndexCatalogRepository.CatalogProtection => _catalog.Protection;
    public bool PersistentSearchIndexCatalogEnabled => _catalog.Enabled;

    public StoragePolicy StoragePolicy => _storagePolicy;

    public AtlasCoreRepositoryOptions Options => _options;

    public AtlasCoreProviderStatus Status
    {
        get
        {
            var total = _embedded.TotalMutations;
            var store = _lifetime.Current;
            return new AtlasCoreProviderStatus(
                store is not null,
                _maintenance.SinceCheckpoint(total),
                _maintenance.SinceCompaction(total),
                _maintenance.LastCheckpoint,
                _maintenance.LastCompaction,
                _maintenance.Error,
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

    /// <summary>Confirm completed writes on the live session without opening a replacement store.</summary>
    public ValueTask FlushCommitsAsync(CancellationToken cancellationToken = default)
        => _lifetime.FlushCommitsAsync(cancellationToken);

    public ValueTask<AtlasCoreCheckpointResult> CheckpointAsync(CancellationToken cancellationToken = default)
        => _lifetime.CheckpointAsync(cancellationToken);

    public async ValueTask<AtlasCoreCompactionResult> CompactAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        var scheduler = _lifetime.Scheduler;
        return scheduler is null ? await CompactLegacyCoreAsync(cancellationToken).ConfigureAwait(false)
            : await scheduler.ObserveAsync(CompactLegacyCoreAsync, SummarizeLegacy, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<AtlasCoreCompactionResult> CompactLegacyCoreAsync(CancellationToken cancellationToken)
    {
        var mutationWatermark = _embedded.TotalMutations;
        var result = await Store.CompactAsync(_options.CompactionOptions, cancellationToken).ConfigureAwait(false);
        _maintenance.Compacted(mutationWatermark);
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
        if (LogMigrationRunner<TContract>.IsPathWithin(sourceRoot, _storeRoot) || LogMigrationRunner<TContract>.IsPathWithin(_storeRoot, sourceRoot))
        {
            throw new ArgumentException(
                "The source migration store and active AtlasCore store must be separate trees.",
                nameof(sourceStoreDirectory));
        }

        var activeVersion = _contractConfig.ActiveVersion ?? "1.0.0";
        var stopwatch = Stopwatch.StartNew();
        var engine = new AtlasCoreMigrationEngine<TContract>(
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
            static (key, message) => new AtlasCoreMigrationFailure(key, message), cancellationToken).ConfigureAwait(false);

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

    public ValueTask DisposeAsync() => _lifetime.DisposeAsync();

    private IAtlasCoreSession Store => _lifetime.Store;

    private async ValueTask<IAtlasCoreSession> OpenStoreAsync()
    {
        InterfaceDB.Engine.Storage.Files.FilePublisher.EnsureDirectory(_options.StoreOptions.DurableFileSystem, _storeRoot);
        _catalog.Prepare(static name => (name.StartsWith("catalog-", StringComparison.Ordinal) && name.Contains(".idbsidx", StringComparison.Ordinal))
            || name.StartsWith(".creating-", StringComparison.Ordinal));
        var store = await SessionFactory.OpenAsync(_storeRoot, _options.StoreOptions with { Telemetry = _storagePolicy.Telemetry ?? _options.StoreOptions.Telemetry }).ConfigureAwait(false);
        try
        {
            if (_storagePolicy.RetainedVersions is { } retention) store.EnableRetainedVersions(retention);
            return store;
        }
        catch
        {
            await store.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask CompactInBackgroundAsync(bool scheduled, CancellationToken token)
    {
        if (scheduled) await RunCompactionAsync(cancellationToken: token).ConfigureAwait(false);
        else await CompactAsync(token).ConfigureAwait(false);
    }

    async ValueTask<EncryptionRotationResult> IEncryptionKeyMigration<TContract>.MigrateKeysAsync(
        IKeyProvider? previousKeys, EncryptionKeyMigrationChecks? checks, CancellationToken cancellationToken)
    {
        var migration = new StorageKeyMigration<TContract>(_contractConfig, "atlas-core", _serializer,
            previousKeys, _storagePolicy.NormalizedMaximumStoredObjectBytes, compression: _storagePolicy.StringCompression);
        if (!File.Exists(Path.Combine(_storeRoot, "storage-format.idbatlas")))
            throw new InvalidDataException("The active AtlasCore generation is missing.");
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        return await LogKeyMigration.RunAsync(migration, Store, _protection,
            _embedded.ReplaceEncryptedPayloadIfUnchangedAsync, checks, cancellationToken).ConfigureAwait(false);
    }

    private byte[] CreateEncryptionContext(string physicalKey)
        => StorageEncryptionContext.Create(_contractConfig, "atlas-core", physicalKey);

    // Only contextual serializers consume associated data. Migration decrypts directly
    // and retains CreateEncryptionContext independently of the serializer capability.
    private byte[] CreateSerializerContext(string physicalKey)
        => _serializerConsumesContext ? CreateEncryptionContext(physicalKey) : Array.Empty<byte>();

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

    private static IReadOnlyList<TContract> MaterializeAtomicBatch(
        IEnumerable<TContract> source,
        int maximumCount)
    {
        // A caller-owned list may change during the await or report a false Count.
        // Snapshot O(batch) references once and enforce the cap as we enumerate.
        // The array length is reliable, so reserve exactly that much space.
        var capacity = source is TContract[] array
            ? Math.Min(array.Length, maximumCount)
            : Math.Min(maximumCount, 256);
        var materialized = new List<TContract>(capacity);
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
}
