// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Maintenance;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Reporting;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Repositories.Adapters.Embedded;

/// <summary>
/// Non-owning view of the provider singleton. DI aliases must not return the disposable storage
/// instance directly because each alias would otherwise become an independent disposal owner.
/// </summary>
internal abstract class LogRepositoryView<TContract> :
    IEnvelopeRepository<TContract>,
    IEncryptionKeyMigration<TContract>,
    IPhysicalEnvelopeLookup,
    ICachedEnvelopeSource<TContract>,
    IBatchedEnvelopeRepository<TContract>,
    IIndexedReadWindow,
    ICommittedEnvelopeSnapshotSource<TContract>,
    IReportSource<TContract>,
    IRetainedVersionStore<TContract>,
    IEnvelopeRepositoryInitializationStream<TContract>,
    IPersistentSearchIndexCatalogRepository,
    IConditionalBatchStorage,
    IStorageCommitBarrier,
    ICompactionMaintenance<TContract>
    where TContract : class, IStoredContract<TContract>
{
    protected readonly IEnvelopeRepository<TContract> _repository;
    private readonly IBatchedEnvelopeRepository<TContract> _batchRepository;
    private readonly IEnvelopeRepositoryInitializationStream<TContract> _initializationStream;
    private readonly IPersistentSearchIndexCatalogRepository _persistentCatalog;
    private readonly IConditionalBatchStorage _limits;
    private readonly IStorageCommitBarrier _barrier;

    protected LogRepositoryView(IEnvelopeRepository<TContract> repository)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _batchRepository = Require<IBatchedEnvelopeRepository<TContract>>();
        _initializationStream = Require<IEnvelopeRepositoryInitializationStream<TContract>>();
        _persistentCatalog = Require<IPersistentSearchIndexCatalogRepository>();
        _limits = Require<IConditionalBatchStorage>();
        _barrier = Require<IStorageCommitBarrier>();
    }

    protected T Require<T>() where T : class => _repository as T
        ?? throw new InvalidOperationException($"The registered log repository must supply {typeof(T).Name}.");

    int IConditionalBatchStorage.MaximumConditionalBatchSize => _limits.MaximumConditionalBatchSize;
    int IConditionalBatchStorage.MaximumConditionalBatchBytes => _limits.MaximumConditionalBatchBytes;
    public ValueTask FlushCommitsAsync(CancellationToken cancellationToken = default)
        => _barrier.FlushCommitsAsync(cancellationToken);
    IIndexCatalogProtection? IPersistentSearchIndexCatalogRepository.CatalogProtection => _persistentCatalog.CatalogProtection;

    public bool SupportsReportScan => _repository is IReportSource<TContract> { SupportsReportScan: true };
    public IAsyncEnumerable<TContract> ScanForReportAsync(CancellationToken cancellationToken = default) =>
        ReportSource.Scan<TContract>(_repository, cancellationToken);
    public ValueTask<EncryptionRotationResult> MigrateKeysAsync(IKeyProvider? previousKeys,
        EncryptionKeyMigrationChecks? checks, CancellationToken cancellationToken)
        => (_repository as IEncryptionKeyMigration<TContract>
            ?? throw new NotSupportedException("The provider cannot migrate scoped keys."))
            .MigrateKeysAsync(previousKeys, checks, cancellationToken);
    public IReaderAndWriter<TContract> ReaderAndWriter => _repository.ReaderAndWriter;
    int IIndexedReadWindow.MaximumKeys => (_repository as IIndexedReadWindow)?.MaximumKeys ?? 64;
    public RetainedVersionCapability RetainedVersions => ((IRetainedVersionStore<TContract>)_repository).RetainedVersions;
    public RetainedVersionStatistics RetentionStatistics => ((IRetainedVersionStore<TContract>)_repository).RetentionStatistics;
    public ValueTask<IRevisionEditSession<TContract>> BeginEditAsync(string physicalKey,
        Func<TContract, CancellationToken, ValueTask<TContract>> saveAsync, CancellationToken cancellationToken = default)
        => ((IRetainedVersionStore<TContract>)_repository).BeginEditAsync(physicalKey, saveAsync, cancellationToken);

    public ValueTask<ICommittedEnvelopeSnapshot<TContract>?> CaptureCommittedAsync(
        IObjectEnvelope<TContract> identity, int maximumBytes, CancellationToken cancellationToken = default) =>
        ((ICommittedEnvelopeSnapshotSource<TContract>)_repository).CaptureCommittedAsync(identity, maximumBytes, cancellationToken);

    public string SearchIndexCatalogDirectory => _persistentCatalog.SearchIndexCatalogDirectory;

    public bool PersistentSearchIndexCatalogEnabled => _persistentCatalog.PersistentSearchIndexCatalogEnabled;

    public IMaintenanceSubscription SubscribeMaintenance(
        Func<MaintenanceNotification, CancellationToken, ValueTask> handler, CancellationToken lifetime = default) =>
        ((ICompactionMaintenance<TContract>)_repository).SubscribeMaintenance(handler, lifetime);

    public ValueTask<CompactionEstimate> EstimateCompactionAsync(CancellationToken cancellationToken = default) =>
        ((ICompactionMaintenance<TContract>)_repository).EstimateCompactionAsync(cancellationToken);

    public ValueTask<CompactionRunResult> RunCompactionAsync(bool manual = false, CancellationToken cancellationToken = default) =>
        ((ICompactionMaintenance<TContract>)_repository).RunCompactionAsync(manual, cancellationToken);

    public IEnumerable<KeyValuePair<string, TContract>> EnumerateCachedObjects()
        => ((ICachedEnvelopeSource<TContract>)_repository).EnumerateCachedObjects();

    bool ICachedEnvelopeSource<TContract>.IsolatesCachedReads => ((ICachedEnvelopeSource<TContract>)_repository).IsolatesCachedReads;

    public ValueTask<bool> ExistsPhysicalAsync(string physicalKey, CancellationToken cancellationToken = default)
        => ((IPhysicalEnvelopeLookup)_repository).ExistsPhysicalAsync(physicalKey, cancellationToken);

    public bool Exists(string storageKey) => _repository.Exists(storageKey);

    public bool TryGet(
        string storageKey,
        out IReadOnlyList<IObjectEnvelope<TContract>> envelopes) =>
        _repository.TryGet(storageKey, out envelopes);

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default) =>
        _repository.InitializeAsync(cancellationToken);

    public ValueTask InitializeForSearchIndexCatalogAsync(CancellationToken cancellationToken = default) =>
        _persistentCatalog.InitializeForSearchIndexCatalogAsync(cancellationToken);

    public ValueTask<SearchIndexStorageIdentity> GetSearchIndexStorageIdentityAsync(
        CancellationToken cancellationToken = default) =>
        _persistentCatalog.GetSearchIndexStorageIdentityAsync(cancellationToken);

    public IAsyncEnumerable<IObjectEnvelope<TContract>> InitializeAndEnumerateAsync(
        CancellationToken cancellationToken = default) =>
        _initializationStream.InitializeAndEnumerateAsync(cancellationToken);

    IAsyncEnumerable<InitialIndexRow<TContract>>? IEnvelopeRepositoryInitializationStream<TContract>.TryInitializeIndex(
        CancellationToken token) => _initializationStream.TryInitializeIndex(token);

    public IAsyncEnumerable<IObjectEnvelope<TContract>> GetAsync(
        string storageKey,
        CancellationToken cancellationToken = default) =>
        _repository.GetAsync(storageKey, cancellationToken);

    public ValueTask<IObjectEnvelope<TContract>?> GetPhysicalAsync(
        string physicalStorageKey,
        CancellationToken cancellationToken = default) =>
        _repository.GetPhysicalAsync(physicalStorageKey, cancellationToken);

    public IAsyncEnumerable<IObjectEnvelope<TContract>> EnumerateAsync(
        CancellationToken cancellationToken = default) =>
        _repository.EnumerateAsync(cancellationToken);

    public ValueTask<IReadOnlyList<IObjectEnvelope<TContract>>> GetPhysicalManyAsync(
        IReadOnlyList<string> physicalStorageKeys,
        CancellationToken cancellationToken = default) =>
        _batchRepository.GetPhysicalManyAsync(physicalStorageKeys, cancellationToken);

    public IAsyncEnumerable<IObjectEnvelope<TContract>> EnumerateByImplementationTypeAsync<TImplementation>(
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract =>
        _repository.EnumerateByImplementationTypeAsync<TImplementation>(cancellationToken);

    public ValueTask<TContract> WriteAsync(
        TContract contractInstance,
        CancellationToken cancellationToken = default) =>
        _repository.WriteAsync(contractInstance, cancellationToken);

    public ValueTask<IReadOnlyList<TContract>> WriteManyAsync(
        IEnumerable<TContract> contractInstances,
        CancellationToken cancellationToken = default) =>
        _repository.WriteManyAsync(contractInstances, cancellationToken);

    public ValueTask<bool> DeleteAsync(
        TContract contractInstance,
        CancellationToken cancellationToken = default) =>
        _repository.DeleteAsync(contractInstance, cancellationToken);

    public IContractSubscription SubscribeToAdded(
        Func<IObjectEnvelope<TContract>, ValueTask> handler,
        Func<ValueTask<bool>>? keepAlive = null) =>
        _repository.SubscribeToAdded(handler, keepAlive);

    public IContractSubscription SubscribeToRemoved(
        Func<IObjectEnvelope<TContract>, ValueTask> handler,
        Func<ValueTask<bool>>? keepAlive = null) =>
        _repository.SubscribeToRemoved(handler, keepAlive);

    public IContractSubscription SubscribeToStored(
        Func<IObjectEnvelope<TContract>, ValueTask> handler,
        Func<ValueTask<bool>>? keepAlive = null) =>
        _repository.SubscribeToStored(handler, keepAlive);

    public IContractSubscription SubscribeToDeleted(
        Func<IObjectEnvelope<TContract>, ValueTask> handler,
        Func<ValueTask<bool>>? keepAlive = null) =>
        _repository.SubscribeToDeleted(handler, keepAlive);

    public ValueTask ContractAdded(
        IObjectEnvelope<TContract> @event,
        CancellationToken cancellationToken = default) =>
        _repository.ContractAdded(@event, cancellationToken);

    public ValueTask ContractRemoved(
        IObjectEnvelope<TContract> @event,
        CancellationToken cancellationToken = default) =>
        _repository.ContractRemoved(@event, cancellationToken);

    public ValueTask ContractStored(
        IObjectEnvelope<TContract> @event,
        CancellationToken cancellationToken = default) =>
        _repository.ContractStored(@event, cancellationToken);

    public ValueTask ContractDeleted(
        IObjectEnvelope<TContract> @event,
        CancellationToken cancellationToken = default) =>
        _repository.ContractDeleted(@event, cancellationToken);

}
