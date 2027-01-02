// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Adapters.Embedded;

internal sealed partial class EmbeddedRepository<TContract, TRecord> : ILogRepositoryState where TContract : class, IStoredContract<TContract>
{
    // Only the typed adapter knows TContract, authorizes access, or interprets the payload.
    // Session selection is deferred until startup has acquired its exclusive store lease.
    private readonly string _provider;
    private readonly Func<IEmbeddedStorageSession<TRecord>> _session;
    private readonly Func<bool, CancellationToken, ValueTask> _initialize;
    private readonly Func<TRecord, (string Key, byte[] Payload)> _unpack;
    internal Func<TRecord, (string Key, byte[] Payload)> Unpack => _unpack;
    private readonly Func<string, byte[]> _context;
    private IEmbeddedStorageSession<TRecord> Store => _session();
    private readonly string _retentionLimitation;
    private readonly ContractPubSubHub<TContract> _pubSub;
    private readonly IDbContractConfigDto<TContract> _contractConfig;
    private readonly StoragePolicy _storagePolicy;
    private readonly IObjectSerializer<TContract> _serializer;
    private readonly IScalarEnvelopeWriter<TContract>? _scalarWriter;
    private readonly IScalarEnvelopeIndexReader? _indexReader;
    private readonly int _contractIndexCount;
    private readonly IEnvelopeLifecycle<TContract> _envelopeLifecycle;
    private readonly IEnvelopeStorageIdentityFactory<TContract> _identityFactory;
    private readonly IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>> _envelopes;
    private readonly Func<IObjectEnvelope<TContract>> _envelopeFactory;
    private readonly IndexedReadWindow _readWindow;
    private readonly EnvelopeBatchReader<TContract, TRecord> _batchReader;
    private readonly EnvelopeWriteCoordinator<TContract> _revisions;
    private readonly RecordProtection<TContract>? _protection;
    private readonly ProtectedRecordReader<TContract, TRecord>? _protectedReader;
    private readonly RetainedEditingSupport<TContract>? _editing;
    private long _totalMutations;

    internal EmbeddedRepository(
        string provider, Func<IEmbeddedStorageSession<TRecord>> session,
        Func<bool, CancellationToken, ValueTask> initialize, Func<TRecord, (string Key, byte[] Payload)> unpack,
        IDbContractConfigDto<TContract> contractConfig, StoragePolicy storagePolicy,
        IObjectSerializer<TContract> serializer, IEnvelopeLifecycle<TContract> lifecycle,
        IEnvelopeStorageIdentityFactory<TContract> identityFactory,
        IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>> envelopes,
        Func<IObjectEnvelope<TContract>> envelopeFactory, IndexedReadWindow readWindow,
        EnvelopeWriteCoordinator<TContract> revisions, RecordProtection<TContract>? protection,
        RetainedEditingSupport<TContract>? editing, string retentionLimitation, Func<string, byte[]> context)
    {
        _provider = provider;
        _session = session;
        _initialize = initialize;
        _unpack = unpack;
        _contractConfig = contractConfig;
        _storagePolicy = storagePolicy;
        _serializer = serializer;
        if ((storagePolicy.CaptureSerializedIndexValues || storagePolicy.UseScalarEnvelopeReads) &&
            editing is null && lifecycle is IPlainEnvelopeLifecycle { SupportsDirectValues: true } &&
            serializer is not (IContextualObjectSerializer<TContract> or IRotationAwareObjectSerializer<TContract>))
        {
            var indexes = SearchIndexDiscovery.Discover(typeof(TContract));
            _contractIndexCount = indexes.Count;
            if (_contractIndexCount > 0)
            {
                var paths = indexes.Select(index => index.Path).ToArray();
                if (storagePolicy.CaptureSerializedIndexValues && serializer is IScalarEnvelopeWriterFactory<TContract> factory)
                    _scalarWriter = factory.BindScalarWriter(paths);
                if (storagePolicy.UseScalarEnvelopeReads && protection is null &&
                    storagePolicy.ObjectCacheMode == StorageObjectCacheMode.MetadataOnly &&
                    serializer is IScalarEnvelopeReaderFactory<TContract> reader)
                    _indexReader = reader.BindScalarReader(paths) as IScalarEnvelopeIndexReader;
            }
        }
        _envelopeLifecycle = lifecycle;
        _identityFactory = identityFactory;
        _envelopes = envelopes;
        _envelopeFactory = envelopeFactory;
        _readWindow = readWindow;
        _revisions = revisions;
        _protection = protection;
        _editing = editing;
        _retentionLimitation = retentionLimitation;
        _context = context;
        _pubSub = new(storagePolicy.Telemetry);
        _batchReader = new(readWindow, envelopes, ReadManyCurrentAsync, unpack,
            MaterializeAndCacheAsync, RemoveCachedEnvelopeIfUnchanged);
        if (protection is not null)
            _protectedReader = new(protection, revisions, (key, token) => Store.GetAsync(key, token),
                (keys, token) => Store.ReadManyAsync(keys, token), unpack);
    }

    internal RelationshipPublication<TContract>? LinkedReads
    {
        get;
        set
        {
            field = value;
            if (value is not null && _protection is null) value.CheckPublishedRevision = _revisions.IsPublishedRevision;
        }
    }
    internal IScalarSnapshotCache<TContract>? CacheCopies { get; set; }
    public long TotalMutations => Volatile.Read(ref _totalMutations);
    void ILogRepositoryState.ThrowIfFaulted() => _protection?.ThrowIfFaulted();
    void ILogRepositoryState.Populate(KeyInventory inventory)
    {
        _readWindow.ObserveSize(inventory.MaximumFrameBytes);
        foreach (var key in inventory.Keys) CacheEnvelopeSkeleton(key);
    }
    Task ILogRepositoryState.HydrateAsync() => HydrateAsync();
    void IDisposable.Dispose() => Dispose();

    internal void Dispose() => _identityGate.Dispose();

    private ValueTask EnsureInitializedAsync(bool hydrateOnInitialize, CancellationToken cancellationToken)
        => _initialize(hydrateOnInitialize, cancellationToken);

    private ValueTask InitializeAsync(CancellationToken cancellationToken)
        => _initialize(_storagePolicy.HydrateOnInitialize, cancellationToken);

    private byte[] CreateSerializerContext(string physicalKey) => _context(physicalKey);

    public async ValueTask<IRevisionEditSession<TContract>> BeginEditAsync(string physicalKey,
        Func<TContract, CancellationToken, ValueTask<TContract>> saveAsync, CancellationToken cancellationToken = default)
    {
        EnvelopeResolverScope.ThrowIfActive();
        var editing = _editing ?? throw new NotSupportedException(_retentionLimitation);
        await EnsureInitializedAsync(false, cancellationToken).ConfigureAwait(false);
        var retained = Store as IRetainedPayloadSource ?? throw new NotSupportedException(_retentionLimitation);
        if (_protectedReader is not null)
            return await _protectedReader.BeginEditAsync(physicalKey, retained.AcquireRetainedAsync, editing,
                saveAsync, cancellationToken).ConfigureAwait(false);
        var lease = await retained.AcquireRetainedAsync(physicalKey, cancellationToken).ConfigureAwait(false);
        return await editing.BeginAsync(lease, physicalKey, saveAsync, cancellationToken).ConfigureAwait(false);
    }

    public IContractSubscription SubscribeToAdded(
        Func<IObjectEnvelope<TContract>, ValueTask> handler,
        Func<ValueTask<bool>>? keepAlive = null) => _pubSub.Subscribe(ContractEvent.Added, handler, keepAlive);

    public IContractSubscription SubscribeToRemoved(
        Func<IObjectEnvelope<TContract>, ValueTask> handler,
        Func<ValueTask<bool>>? keepAlive = null) => _pubSub.Subscribe(ContractEvent.Removed, handler, keepAlive);

    public IContractSubscription SubscribeToStored(
        Func<IObjectEnvelope<TContract>, ValueTask> handler,
        Func<ValueTask<bool>>? keepAlive = null) => _pubSub.Subscribe(ContractEvent.Stored, handler, keepAlive);

    public IContractSubscription SubscribeToDeleted(
        Func<IObjectEnvelope<TContract>, ValueTask> handler,
        Func<ValueTask<bool>>? keepAlive = null) => _pubSub.Subscribe(ContractEvent.Deleted, handler, keepAlive);

    public ValueTask ContractAdded(IObjectEnvelope<TContract> @event, CancellationToken cancellationToken = default) =>
        _pubSub.PublishAsync(ContractEvent.Added, @event, cancellationToken);

    public ValueTask ContractRemoved(IObjectEnvelope<TContract> @event, CancellationToken cancellationToken = default) =>
        _pubSub.PublishAsync(ContractEvent.Removed, @event, cancellationToken);

    public ValueTask ContractStored(IObjectEnvelope<TContract> @event, CancellationToken cancellationToken = default) =>
        _pubSub.PublishAsync(ContractEvent.Stored, @event, cancellationToken);

    public ValueTask ContractDeleted(IObjectEnvelope<TContract> @event, CancellationToken cancellationToken = default) =>
        _pubSub.PublishAsync(ContractEvent.Deleted, @event, cancellationToken);
}
