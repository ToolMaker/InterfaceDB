using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Services;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Encryption;
using Idb.Libraries.Implementation.Indexes;
using Idb.Libraries.Implementation.Serialization;
using Idb.Transport.Repositories;

namespace Idb.Transport;

/// <summary>The server owns all persistence decisions. The mapping is fixed before the listener starts.</summary>
internal sealed class TcpRecordEndpoint<T>(string alias, CompatibilityManifest storageManifest, CompatibilityManifest manifest,
    IDbContractConfigDto<T> contract, IRevisionObjectSerializer<T> serializer, ITcpRecordProjection<T> projection,
    ITcpRecordWritePolicy<T> writes, IRepositoryKeyResolver? scopedKeys, ITcpRecordSync<T>? sync) : ITcpRecordEndpoint
    where T : class, IStoredContract<T>
{
    public bool Synchronized => sync is not null;
    public CompatibilityManifest StorageManifest => storageManifest;

    public void Validate(TcpStoreRegistration registration, IDataAccessPolicy policy, TcpStoreHostOptions options)
    {
        if (registration.Alias != alias || registration.Manifest != manifest || manifest.ContractVersion != contract.ActiveVersion)
            throw new ArgumentException("Record access is bound to the configured alias, schema and deployed version.");
        if (options.AuthenticationMode == TcpStoreAuthenticationMode.MutualTls)
            throw new ArgumentException("Record access requires an authenticated account.");
        if (registration.AccessPolicy is null && options.DefaultAccessPolicy is null)
            throw new ArgumentException("Choose an explicit data access policy for record access.");
        if (registration.RevisionImportPolicy is not null)
            throw new ArgumentException("Use a separate trusted maintenance operation to import stored revisions.");
        if (contract.StoragePolicy?.RollbackAnchor is not null)
            throw new NotSupportedException("A client rollback anchor cannot protect an encoded remote store.");
        if (contract.StoragePolicy?.MaximumStoredObjectBytes is <= 0)
            throw new ArgumentException("Invalid stored record byte limit.");
        if (contract.StoragePolicy is { EncryptedFieldWrites: not EncryptedFieldWriteMode.ContextBound })
            throw new ArgumentException("Record access requires context-bound encrypted fields.");
        if (typeof(T).GetInterfaces().Prepend(typeof(T)).SelectMany(i => i.GetProperties())
            .Any(p => p.IsDefined(typeof(StorageAccessClaimAttribute), false)) && policy is not IContractDataAccessPolicy<T>)
            throw new ArgumentException("The contract's ownership fields require its data access policy.");
        if (scopedKeys is not null)
        {
            _ = StorageAccessPolicy.For<T>();
            if (serializer is IContextualObjectSerializer<T>)
                throw new ArgumentException("Scoped keys require a plain revision-aware storage serializer.");
        }
        else if (EncryptedStorageFieldProcessor<T>.RequiresEncryption &&
            serializer is not IContextualObjectSerializer<T> { Encryptor: IContextualEncryptor })
            throw new ArgumentException("This contract requires a contextual encrypted storage serializer on the host.");
        const EncodedStoreCapabilities required = EncodedStoreCapabilities.Read | EncodedStoreCapabilities.AtomicBatch
            | EncodedStoreCapabilities.DurableCommits;
        if ((registration.Store.Capabilities & required) != required)
            throw new ArgumentException("Record access requires point reads and durable atomic batches.");
    }

    public ITcpRecordSession Open(IRepositoryRevisionSession store, DataAccessScope scope, TransportLimits limits)
        => new TcpRecordSession<T>(store, limits, projection, writes, sync, async token =>
        {
            // Resolve keys only for a server-approved partition, and never cache them across sessions.
            IRevisionObjectSerializer<T> storage = serializer;
            var maximum = Math.Min(contract.StoragePolicy?.MaximumStoredObjectBytes ?? int.MaxValue, limits.MaximumPayloadBytes);
            if (scopedKeys is not null)
            {
                var keyScope = RepositoryKeyScope.ForApprovedPartition<T>(alias, manifest, scope);
                var keys = await scopedKeys.ResolveAsync(keyScope, token).ConfigureAwait(false);
                storage = new EncryptingObjectSerializer<T>(serializer, keyScope.CreateEncryptor(keys), maximum);
            }
            return new TcpRecordStorage<T>(alias, contract, storage, maximum);
        });
}

internal interface ITcpRecordStorage<T> where T : class, IStoredContract<T>
{
    T Read(string id, byte[] bytes, long floor);
    byte[] Store(TcpRecordReference reference, IObjectEnvelope<T>? current, T entity, byte[]? receipt);
    void ValidateId(string id);
}

internal sealed class TcpRecordStorage<T> : ITcpRecordStorage<T>, IEnvelopeStorageIdentityFactory<T>
    where T : class, IStoredContract<T>
{
    private readonly IDbContractConfigDto<T> _contract;
    private readonly string _provider;
    private readonly EncodedEnvelopeSerializer<T> _codec;
    private readonly EnvelopeLifecycle<T> _lifecycle;
    private readonly bool _contextual;

    internal TcpRecordStorage(string alias, IDbContractConfigDto<T> contract, IRevisionObjectSerializer<T> serializer, int maximum)
    {
        _contract = contract;
        _provider = "tcp-repository-v1:" + alias;
        _codec = new(serializer, maximum);
        var contextual = serializer as IContextualObjectSerializer<T>;
        _contextual = contextual is not null;
        _lifecycle = new(() => throw new InvalidOperationException("A record ID is required."),
            this, contextual?.Encryptor ?? new EncryptionNone(), Context);
    }

    private byte[] Context(string key) => StorageEncryptionContext.Create(_contract, _provider, key);
    public StorageObjectCardinality ObjectCardinality => _contract.ObjectCardinality;

    public void ValidateId(string id)
    {
        if (id == RepositoryRevisionStore.ClockKey || !ScopedEncodedStore.IsUnpartitioned(id)
            || ObjectCardinality == StorageObjectCardinality.Single && id != _contract.ContractName)
            throw new RemoteStoreException(RemoteErrorCode.InvalidRequest, "Invalid record identifier.");
    }

    public void InitEnvelope(IObjectEnvelope<T> envelope)
    {
        ValidateId(envelope.EnvelopeCacheKey);
        envelope.Location = envelope.EnvelopeCacheKey;
    }

    public T Read(string id, byte[] bytes, long floor)
    {
        ValidateId(id);
        var envelope = _codec.Deserialize(id, bytes, _contextual ? Context(id) : []);
        if (envelope.VersionTag != _contract.ActiveVersion || envelope.RevisionTimestampUtcMicroseconds <= 0
            || envelope.RevisionTimestampUtcMicroseconds > floor)
            throw new InvalidDataException("Stored record version or revision is invalid.");
        envelope.Location = id;
        envelope.State = StorageObjectState.Active;
        return _lifecycle.Unwrap(envelope);
    }

    public byte[] Store(TcpRecordReference reference, IObjectEnvelope<T>? current, T entity, byte[]? receipt)
    {
        // Rebuild from trusted state only. In particular, no supplied path, cache preference,
        // implementation name, extension bytes or encrypted field map can enter this envelope.
        var envelope = new FileObjectEnvelope<T>(_contract)
        {
            EnvelopeCacheKey = reference.RecordId, RevisionTimestampUtcMicroseconds = reference.Revision,
            VersionTag = _contract.ActiveVersion!, State = StorageObjectState.Active,
            ImplementationTypeName = entity.GetType().AssemblyQualifiedName,
            CacheObjectInstance = current?.CacheObjectInstance ?? false,
            ExtensionMetadata = receipt ?? current?.ExtensionMetadata?.ToArray(),
            ObjectInstance = EncryptedStorageFieldProcessor<T>.CloneForStorage(entity)
        };
        InitEnvelope(envelope);
        StoredContractEnvelopeAccessor<T>.SetEnvelope(envelope.ObjectInstance, null);
        ((IStagedEnvelopeLifecycle<T>)_lifecycle).Seal(envelope);
        return _codec.Serialize(reference.RecordId, envelope, _contextual ? Context(reference.RecordId) : []);
    }
}
