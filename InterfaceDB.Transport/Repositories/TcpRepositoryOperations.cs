using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Networking.Tcp.Repositories;

// A single stateless DI factory creates resources with one owner. A repository closes
// them after draining its subscriptions and leases, including for direct construction.
internal interface ITcpRepositoryFactory<T> where T : class, IStoredContract<T>
{
    ITcpRepositorySessions CreateSessions();
    ITcpRepositoryOperations<T> CreateOperations(TcpRepositoryOptions<T> options, SearchIndexServices indexes,
        IObjectSerializer<T> serializer, Func<string, CancellationToken, ValueTask<T?>> readFresh);
}

internal sealed class TcpRepositoryFactory<T> : ITcpRepositoryFactory<T> where T : class, IStoredContract<T>
{
    internal static TcpRepositoryFactory<T> Default { get; } = new();
    internal static ITcpQueryTranslator<T> DefaultTranslator { get; } = new TcpQueryTranslator<T>();
    public ITcpRepositorySessions CreateSessions() => new TcpRepositorySessions();
    public ITcpRepositoryOperations<T> CreateOperations(TcpRepositoryOptions<T> options, SearchIndexServices indexes,
        IObjectSerializer<T> serializer, Func<string, CancellationToken, ValueTask<T?>> readFresh)
        => new TcpRepositoryOperations<T>(options, indexes, serializer, readFresh);
}

internal interface ITcpRepositoryOperations<T> : IDisposable where T : class, IStoredContract<T>
{
    ValueTask<TResult> ExecuteAsync<TResult>(TcpRepository<T>.PreparedSource source, TransportLimits limits,
        bool supportsKeyedReads, TcpRepository<T>.Access access, IContextualObjectSerializer<T>? encryption,
        Func<IEnvelopeMetadataRepository<T>, ValueTask<TResult>> operation, CancellationToken cancellationToken);
}

/// <summary>Owns reusable per-repository services. Each lease gets its own snapshot,
/// revision reservation, index view and facade. No request scope or provider lookup per record.</summary>
internal sealed class TcpRepositoryOperations<TContract> : ITcpRepositoryOperations<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private readonly TcpRepositoryOptions<TContract> _options;
    private readonly StoragePolicy _operationStoragePolicy;
    private readonly IEnvelopeStorageIdentityFactory<TContract> _identity;
    private readonly string _encryptionProvider;
    private readonly RepositoryKeyDirectory _directory = new();
    private readonly IObjectSerializer<TContract> _serializer;
    private readonly Func<string, CancellationToken, ValueTask<TContract?>> _readFresh;
    private readonly SearchIndexServices _indexFactory;
    private RepositorySearchIndex<TContract>? _searchIndex;
    private IEnvelopeLifecycle<TContract>? _opaqueLifecycle;
    private IEncryptor? _lifecycleEncryptor;
    private IObjectSerializer<TContract>? _lifecycleSerializer;
    private EncodedEnvelopeSerializer<TContract>? _codec;
    private IObjectSerializer<TContract>? _codecSerializer;
    private int _codecLimit;

    internal TcpRepositoryOperations(TcpRepositoryOptions<TContract> options, SearchIndexServices indexes,
        IObjectSerializer<TContract> serializer, Func<string, CancellationToken, ValueTask<TContract?>> readFresh)
    {
        _options = options;
        _indexFactory = indexes;
        _serializer = serializer;
        _readFresh = readFresh;
        _operationStoragePolicy = _options.StoragePolicy with
        {
            Telemetry = _options.StoragePolicy.Telemetry ?? _options.Connection.Telemetry,
            RaiseNotifications = false, WatchStorageChanges = false, HydrateOnInitialize = true,
            DurabilityMode = StorageDurabilityMode.Durable
        };
        _identity = _options.StorageIdentityFactory ?? new RemoteIdentity(_options.Contract);
        _encryptionProvider = "tcp-repository-v1:" + _options.Connection.StoreAlias;
    }

    private IEnvelopeLifecycle<TContract> CreateLifecycle(IEncryptor encryptor, IObjectSerializer<TContract> serializer)
    {
        if (_options.RecordProjection is not null)
            return new RecordViewLifecycle<TContract>(_options.Contract, _identity, _options.RuntimeTypes, _options.RecordSync);

        if (_opaqueLifecycle is null || !ReferenceEquals(_lifecycleEncryptor, encryptor)
            || !ReferenceEquals(_lifecycleSerializer, serializer))
        {
            _opaqueLifecycle = new EnvelopeLifecycle<TContract>(() => new FileObjectEnvelope<TContract>(_options.Contract)
            {
                EnvelopeCacheKey = string.Empty, VersionTag = _options.Contract.ActiveVersion!
            }, _identity, encryptor, key => StorageEncryptionContext.Create(_options.Contract, _encryptionProvider, key),
                SerializerRegistration.Fields(serializer));
            _lifecycleSerializer = serializer;
            _lifecycleEncryptor = encryptor;
        }
        return _opaqueLifecycle;
    }

    private EncodedEnvelopeSerializer<TContract>? Codec(IObjectSerializer<TContract> serializer, int payloadLimit)
    {
        // A projected view never encodes a storage envelope on the client.
        if (_options.RecordProjection is not null) return null;
        var maximum = Math.Min(_options.StoragePolicy.MaximumStoredObjectBytes, payloadLimit);
        if (_codec is null || maximum != _codecLimit || !ReferenceEquals(_codecSerializer, serializer))
        {
            _codec = new(serializer, maximum)
            {
                MetadataReader = _options.UseScalarEnvelopeReads && _options.CanReusePlainKeyMetadata(serializer)
                    && serializer is IScalarEnvelopeReaderFactory<TContract> factory ? factory.BindScalarReader([]) : null
            };
            _codecSerializer = serializer;
            _codecLimit = maximum;
        }
        return _codec;
    }

    public async ValueTask<TResult> ExecuteAsync<TResult>(TcpRepository<TContract>.PreparedSource source, TransportLimits limits,
        bool supportsKeyedReads, TcpRepository<TContract>.Access access, IContextualObjectSerializer<TContract>? encryption,
        Func<IEnvelopeMetadataRepository<TContract>, ValueTask<TResult>> operation, CancellationToken cancellationToken)
    {
        var operationOptions = limits == _options.Connection.Limits
            ? _options
            : _options with { Connection = _options.Connection with { Limits = limits } };
        if (!ReferenceEquals(operationOptions, _options)) operationOptions.Validate();
        var policy = _operationStoragePolicy;
        // This factory is private to the authenticated repository. The gate serializes
        // calls, including changes to negotiated limits. Never retain a record edit.
        var serializer = encryption ?? _serializer;
        var lifecycle = CreateLifecycle(encryption?.Encryptor ?? _options.Encryptor, serializer);
        var codec = Codec(serializer, limits.MaximumPayloadBytes);
        var keyed = access == TcpRepository<TContract>.Access.Keyed;
        var unindexed = access is TcpRepository<TContract>.Access.UnindexedSnapshot or TcpRepository<TContract>.Access.RecordId;
        var needsIndexes = !keyed && !unindexed;
        var indexed = source.Matches is null && !unindexed && TcpRepository<TContract>.ContractHasIndexes;
        var directory = _options.UseChangeTrackingForKeyedOperations
            && (access is TcpRepository<TContract>.Access.Initialize or TcpRepository<TContract>.Access.Keyed || source.SnapshotCursor is not null)
            && (source.Writes?.Directory ?? _directory).Supported(source.Store)
            ? source.Writes?.Directory ?? _directory : null;
        if (access == TcpRepository<TContract>.Access.Initialize) _directory.Clear();
        var search = indexed && (access == TcpRepository<TContract>.Access.Initialize || source.Search is not null)
            && RepositorySearchIndex<TContract>.Supported(operationOptions, source.Store, serializer)
            ? _searchIndex ??= new(_indexFactory) : null;
        if (access == TcpRepository<TContract>.Access.Initialize) search?.Clear();
        var envelopes = new RemoteEnvelopeRepository<TContract>(operationOptions, source.Store, serializer, codec, _encryptionProvider,
            lifecycle, _identity, _readFresh, search?.Directory ?? directory, source.SnapshotCursor, keyed && indexed, source.Matches,
            sequentialRead: access == TcpRepository<TContract>.Access.UnindexedSnapshot || access == TcpRepository<TContract>.Access.Snapshot && source.Matches is not null);
        if (search is not null)
        {
            needsIndexes = !await envelopes.PrepareSearchAsync(search, source.Search, cancellationToken).ConfigureAwait(false);
            // The keyed directory and the search index subsequently advance independently.
            if (access == TcpRepository<TContract>.Access.Initialize) directory?.CopyFrom(search.Directory);
        }
        IIndexManager<TContract> indexes = indexed && needsIndexes
            ? new SearchIndexManager<TContract>(envelopes, policy, null, _indexFactory) : new PassthroughIndexManager<TContract>(envelopes);
        try
        {
            using var repository = new InterfaceRepositoryDb<TContract>(indexes, _options.Contract, policy,
                lifecycle, envelopes, StorageDurabilityMode.Durable);
            // Finish mutable directory work on the caller's token before starting an
            // index bootstrap, which can outlive a cancelled wait for initialization.
            if (source.Writes is { } writes)
                writes.Changes = await envelopes.OpenWriteWindowAsync(supportsKeyedReads, cancellationToken).ConfigureAwait(false);
            else if (directory is not null)
                await envelopes.InitializeDirectoryAsync(keyed && supportsKeyedReads, cancellationToken, source.ExistingKey).ConfigureAwait(false);
            await repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return await operation(repository).ConfigureAwait(false);
        }
        finally
        {
            if (indexes is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            else if (indexes is IDisposable disposable) disposable.Dispose();
        }
    }

    public void Dispose()
    {
        _directory.Clear();
        _searchIndex?.Dispose();
        _searchIndex = null;
        _opaqueLifecycle = null;
        _lifecycleEncryptor = null;
        _codec = null;
        _codecSerializer = null;
    }

    private sealed class RemoteIdentity(IDbContractConfigDto<TContract> config) : IEnvelopeStorageIdentityFactory<TContract>
    {
        public StorageObjectCardinality ObjectCardinality => config.ObjectCardinality;
        public void InitEnvelope(IObjectEnvelope<TContract> envelope)
        {
            if (string.IsNullOrWhiteSpace(envelope.EnvelopeCacheKey))
                envelope.EnvelopeCacheKey = ObjectCardinality == StorageObjectCardinality.Single
                    ? config.ContractName : Guid.CreateVersion7().ToString("N");
            envelope.Location = envelope.EnvelopeCacheKey;
        }
    }
}
