// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Networking.Tcp.Records;

/// <summary>The server owns all persistence decisions. The mapping is fixed before the listener starts.</summary>
internal sealed class TcpRecordEndpoint<T>(string alias, CompatibilityManifest storageManifest, CompatibilityManifest manifest,
    IDbContractConfigDto<T> contract, IRevisionObjectSerializer<T> serializer, ITcpRecordProjection<T> projection,
    ITcpRecordWritePolicy<T> writes, ITcpRecordStorageFactory<T> storage, ITcpRecordSync<T>? sync) : ITcpRecordEndpoint
    where T : class, IStoredContract<T>
{
    public bool Synchronized => sync is not null;
    public CompatibilityManifest StorageManifest => storageManifest;

    public ITcpSearchRegistration CreateSearch(TcpSearchOptions options)
    {
        if (projection is not ITcpSearchFields visible || sync is not null)
            throw new ArgumentException("Server searches require a declared, stable scalar record view.");
        if (options.ReuseStableProjectedIndexes && (storage.UsesScopedKeys || EncryptedStorageFieldProcessor<T>.RequiresEncryption
            || serializer is IContextualObjectSerializer<T> or IRotationAwareObjectSerializer<T>
            || serializer is not IStableIndexValueDecoder { SupportsRetainedIndexValues: true }))
            throw new ArgumentException("Retaining view indexes requires stable plain storage without encryption or key rotation.", nameof(options));
        // Only inspect the same projected bytes the client receives. No hidden field,
        // encrypted envelope, synchronization receipt or key becomes a query input.
        return new TcpSearchRegistration<T>(alias, manifest, options, visible, (key, payload) =>
        {
            var reference = TcpRecordProtocol.Reference(key, payload);
            return new(projection.DecodeView(payload.AsMemory(TcpRecordProtocol.HeaderBytes)), reference.Revision);
        }, readRevision: null);
    }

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
        if (typeof(T).GetInterfaces().Prepend(typeof(T)).SelectMany(i => i.GetProperties())
            .Any(p => p.IsDefined(typeof(StorageAccessClaimAttribute), false)) && policy is not IContractDataAccessPolicy<T>)
            throw new ArgumentException("The contract's ownership fields require its data access policy.");
        if (storage.UsesScopedKeys)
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

    public ITcpRecordSession Open(IRepositoryRevisionSession store, DataAccessScope scope, TransportLimits limits, ITcpRecordProofs proofs)
        => new TcpRecordSession<T>(store, limits, proofs, projection, writes, sync, storage, scope);
}

// The endpoint owns this factory. Only the session owns the approved scope, proof and resolved keys.
internal interface ITcpRecordStorageFactory<T> where T : class, IStoredContract<T>
{
    bool UsesScopedKeys { get; }
    ValueTask<ITcpRecordStorage<T>> ResolveAsync(DataAccessScope scope, int payloadLimit, CancellationToken token);
}

internal sealed class TcpRecordStorageFactory<T>(string alias, CompatibilityManifest manifest,
    IDbContractConfigDto<T> contract, IRevisionObjectSerializer<T> serializer, IRepositoryKeyResolver? scopedKeys)
    : ITcpRecordStorageFactory<T> where T : class, IStoredContract<T>
{
    // One bounded slot per endpoint. Limits come from negotiation and must never widen a later lease.
    private TcpRecordStorage<T>? _shared;
    public bool UsesScopedKeys => scopedKeys is not null;

    public ValueTask<ITcpRecordStorage<T>> ResolveAsync(DataAccessScope scope, int payloadLimit, CancellationToken token)
    {
        var maximum = Math.Min(contract.StoragePolicy?.MaximumStoredObjectBytes ?? int.MaxValue, payloadLimit);
        if (scopedKeys is not null)
            return ResolveScopedAsync(scope, maximum, token);

        var current = Volatile.Read(ref _shared);
        if (current is null || current.Maximum != maximum)
        {
            current = new TcpRecordStorage<T>(alias, contract, serializer, maximum);
            Volatile.Write(ref _shared, current);
        }
        return ValueTask.FromResult<ITcpRecordStorage<T>>(current);
    }

    private async ValueTask<ITcpRecordStorage<T>> ResolveScopedAsync(DataAccessScope scope, int maximum, CancellationToken token)
    {
        var keyScope = RepositoryKeyScope.ForApprovedPartition<T>(alias, manifest, scope);
        var keys = await scopedKeys!.ResolveAsync(keyScope, token).ConfigureAwait(false);
        var storage = new EncryptingObjectSerializer<T>(serializer, keyScope.CreateEncryptor(keys), maximum);
        return new TcpRecordStorage<T>(alias, contract, storage, maximum);
    }
}

internal interface ITcpRecordStorage<T> where T : class, IStoredContract<T>
{
    T Read(string id, byte[] bytes, long floor);
    byte[] Store(string id, long revision, IObjectEnvelope<T>? current, T entity, byte[]? receipt,
        out IEnvelopeIdentity accepted);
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
    internal int Maximum { get; }

    internal TcpRecordStorage(string alias, IDbContractConfigDto<T> contract, IRevisionObjectSerializer<T> serializer, int maximum)
    {
        _contract = contract;
        Maximum = maximum;
        _provider = "tcp-repository-v1:" + alias;
        _codec = new(serializer, maximum);
        var contextual = serializer as IContextualObjectSerializer<T>;
        _contextual = contextual is not null;
        _lifecycle = new(() => throw new InvalidOperationException("A record ID is required."),
            this, contextual?.Encryptor ?? new EncryptionNone(), Context,
            SerializerRegistration.FieldsFor<T>(serializer), contract.StoragePolicy?.StringCompression);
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
        if (envelope.RecordId != id || envelope.Revision != envelope.RevisionTimestampUtcMicroseconds
            || envelope.VersionTag != _contract.ActiveVersion || envelope.Revision <= 0 || envelope.Revision > floor)
            throw new InvalidDataException("Stored record version or revision is invalid.");
        envelope.Location = id;
        envelope.State = StorageObjectState.Active;
        return _lifecycle.Unwrap(envelope);
    }

    public byte[] Store(string id, long revision, IObjectEnvelope<T>? current, T entity, byte[]? receipt,
        out IEnvelopeIdentity accepted)
    {
        // The only authoritative envelope comes from the host. A policy-approved candidate
        // stays separate from storage because field encryption scrubs the stored object.
        if (current is not null && current.RecordId != id)
            throw new InvalidDataException("An edit cannot move a stored record.");
        var envelope = new FileObjectEnvelope<T>(_contract)
        {
            EnvelopeCacheKey = id, RevisionTimestampUtcMicroseconds = revision,
            VersionTag = _contract.ActiveVersion!, State = StorageObjectState.Active,
            ImplementationTypeName = entity.GetType().AssemblyQualifiedName,
            CacheObjectInstance = current?.CacheObjectInstance ?? false,
            ExtensionMetadata = receipt ?? current?.ExtensionMetadata?.ToArray(),
            ObjectInstance = EncryptedStorageFieldProcessor<T>.CloneForStorage(entity)
        };
        InitEnvelope(envelope);
        StoredContractEnvelopeAccessor<T>.SetEnvelope(envelope.ObjectInstance, null);
        ((IStagedEnvelopeLifecycle<T>)_lifecycle).Seal(envelope);
        var bytes = _codec.Serialize(id, envelope, _contextual ? Context(id) : []);
        if (envelope.EnvelopeCacheKey != id || envelope.RevisionTimestampUtcMicroseconds != revision)
            throw new InvalidDataException("A serializer cannot change the committed record identity.");
        accepted = envelope;
        return bytes;
    }
}
