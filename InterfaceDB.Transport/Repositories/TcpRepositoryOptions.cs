// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Networking.Tcp.Repositories;

// These switches belong to the client's repository, independent of the
// authority that supplies an authenticated connection. Carry them together
// without retaining a token provider, a connection or an account approval.
internal readonly record struct TcpRepositoryTuning
{
    public TcpRepositoryTuning() { }
    internal bool UseChangeTrackingForKeyedOperations { get; init; } = true;
    internal bool BatchMutationReads { get; init; }
    internal bool UseBatchCommitCursors { get; init; }
    internal bool UseBatchWritePipeline { get; init; }
    internal bool UseScalarEnvelopeReads { get; init; }
    internal bool UseConcurrentUpdates { get; init; }
    internal bool UseChangeTrackingForSearches { get; init; }
    internal bool UseServerSearch { get; init; } = true;
    internal bool UseParallelSnapshotDecoding { get; init; }
    internal bool UseSnapshotReadAhead { get; init; }
}

public sealed record TcpRepositoryOptions<TContract> where TContract : class, IStoredContract<TContract>
{
    internal TcpRepositoryTuning Tuning { get; init; } = new();
    /// <summary>Optional per-draft tracker factory for direct construction. Defaults to the repository registration.</summary>
    public IObjectChangeTrackerFactory<TContract>? ChangeTrackers { get; init; }
    public const string EnvelopeFormat = "IDB6-TCP-Repository-v1";
    /// <summary>The server access policy determines data scope. RequestedScope selects an authorized group/account when required.</summary>
    public required TcpStoreClientOptions Connection { get; init; }
    public required IDbContractConfigDto<TContract> Contract { get; init; }
    public required StoredRuntimeTypeAllowlist<TContract> RuntimeTypes { get; init; }
    public IEncryptor Encryptor { get; init; } = new EncryptionNone();
    /// <summary>Optional application services for direct construction. A DI registration can provide them instead.</summary>
    public ITextEmbeddingProvider? Embeddings { get; init; }
    public ITextEmbeddingResolver? EmbeddingResolver { get; init; }
    public IVectorIndexFactory? VectorIndexes { get; init; }
    /// <summary>Additional client-side query restrictions for independently constructed repositories.</summary>
    public IQueryAccessPolicy? QueryAccessPolicy { get; init; }
    /// <summary>Optional override of the registered recovery policy for retained client searches.</summary>
    public IIndexRecoveryPolicy? IndexRecoveryPolicy { get; init; }
    /// <summary>Overrides the registered provider for client-side index planning. The host selects its own statistics.</summary>
    public IIndexStatistics? IndexStatistics { get; init; }
    public IMultiIndexRanker? Ranker { get; init; }
    /// <summary>Opt in to one AES-GCM key ring per declared, server-approved dataset. Supply a
    /// plain revision-aware serializer (or the default) and leave Encryptor unconfigured.</summary>
    public IRepositoryKeyResolver? ScopedKeys { get; init; }
    /// <summary>Borrowed, fully configured serializer. Null selects the built-in MessagePack serializer.
    /// Must preserve revisions; encrypted serializers must expose authenticated context and use Encryptor.
    /// The repository does not dispose this service. Shared instances must support concurrent callers.</summary>
    public IObjectSerializer<TContract>? Serializer { get; init; }
    /// <summary>Explicit format identity for the selected serializer, checked against the server manifest.</summary>
    public string SerializerEnvelopeFormat { get; init; } = EnvelopeFormat;
    internal ITcpRecordProjection<TContract>? RecordProjection { get; init; }
    internal ITcpRecordSync<TContract>? RecordSync { get; init; }
    // Supplied by the managed cache adapter only. These keys never open remote records.
    internal IRepositoryKeyResolver? CacheKeys { get; init; }
    internal static bool RequiresEncryptedCache => EncryptedStorageFieldProcessor<TContract>.RequiresEncryption;
    public IEnvelopeStorageIdentityFactory<TContract>? StorageIdentityFactory { get; init; }
    /// <summary>Reuse verified key metadata between operations using the store's change feed.
    /// Disable when a custom store cannot report every change or invalidate an expired cursor.</summary>
    public bool UseChangeTrackingForKeyedOperations
    {
        get => Tuning.UseChangeTrackingForKeyedOperations;
        init => Tuning = Tuning with { UseChangeTrackingForKeyedOperations = value };
    }
    /// <summary>When refreshing a complete keyed directory for existence checks, single saves or deletes,
    /// request the existing record alongside the clock and at most one changed record.
    /// Small existing edits can share bounded reads under the same lease when the directory
    /// is current and the decoder supports stable plain values. Larger records use individual
    /// reads. The batch still has one atomic write and must fit the negotiated write limits.
    /// Requires a stable envelope getter. The hint grants no authority and every revision
    /// is verified under the same lease. Ineligible operations keep separate reads.</summary>
    public bool BatchMutationReads
    {
        get => Tuning.BatchMutationReads;
        init => Tuning = Tuning with { BatchMutationReads = value };
    }
    /// <summary>Permit the host to acknowledge both change cursors of a durable, exact
    /// multi-record batch. Maintain only key metadata for a fully validated plain batch.
    /// Requires stable, side-effect-free serialization and an authoritative journal.
    /// The next operation still reads changes. No subscription or replica cursor moves.</summary>
    public bool UseBatchCommitCursors
    {
        get => Tuning.UseBatchCommitCursors;
        init => Tuning = Tuning with { UseBatchCommitCursors = value };
    }
    /// <summary>Send change, clock and revision requests together for eligible new plain batches.
    /// Requires BatchMutationReads and UseBatchCommitCursors. Independent, side-effect-free
    /// decoders may verify submitted bytes while the commit is pending, including when
    /// the server subsequently withholds the receipt. No edit or cursor is published early.</summary>
    public bool UseBatchWritePipeline
    {
        get => Tuning.UseBatchWritePipeline;
        init => Tuning = Tuning with { UseBatchWritePipeline = value };
    }
    /// <summary>Allow a participating plain serializer to validate complete scalar envelopes
    /// without constructing unused objects during keyed refresh, preconditions and batch
    /// confirmation. Only enable for models with side-effect-free construction and accessors.
    /// Unrecognized layouts, encryption, migration and projections keep full decoding.</summary>
    public bool UseScalarEnvelopeReads
    {
        get => Tuning.UseScalarEnvelopeReads;
        init => Tuning = Tuning with { UseScalarEnvelopeReads = value };
    }
    /// <summary>Allow the host to combine independent single-record replacements on a bound login.
    /// Requires change tracking, batched mutation reads and a compatible plain serializer.
    /// Ineligible updates retain exclusive leases.</summary>
    public bool UseConcurrentUpdates
    {
        get => Tuning.UseConcurrentUpdates;
        init => Tuning = Tuning with { UseConcurrentUpdates = value };
    }
    /// <summary>Keep contract search indexes in this repository's memory between authenticated
    /// calls. This includes indexed scalar values. Enable only for a complete change feed and a
    /// stable view of the data within the authorized scope. Requires a stable, plain
    /// envelope decoder, metadata-only reads and Read, Enumerate and GetMany capabilities.
    /// Ineligible searches continue to use bounded snapshots.</summary>
    public bool UseChangeTrackingForSearches
    {
        get => Tuning.UseChangeTrackingForSearches;
        init => Tuning = Tuning with { UseChangeTrackingForSearches = value };
    }
    /// <summary>Send eligible indexed expressions to a search-enabled host. Disable to
    /// keep search terms on this device. Client-encrypted searches always stay local.</summary>
    public bool UseServerSearch
    {
        get => Tuning.UseServerSearch;
        init => Tuning = Tuning with { UseServerSearch = value };
    }
    /// <summary>Allow concurrent decoding of small plain records in bounded read-only snapshots.
    /// Only enable for models whose constructors and envelope setters may run in parallel.
    /// The decoder and lifecycle must also opt in. MaxReadConcurrency caps worker count.</summary>
    public bool UseParallelSnapshotDecoding
    {
        get => Tuning.UseParallelSnapshotDecoding;
        init => Tuning = Tuning with { UseParallelSnapshotDecoding = value };
    }
    /// <summary>For independent plain snapshot decoders, receive at most one more page
    /// while decoding the current one. Requires UseParallelSnapshotDecoding. A decoder may
    /// run before a later page fails validation. The application sees no partial results.</summary>
    public bool UseSnapshotReadAhead
    {
        get => Tuning.UseSnapshotReadAhead;
        init => Tuning = Tuning with { UseSnapshotReadAhead = value };
    }
    /// <summary>Optional account-scoped metadata persistence for the last server-approved data boundary.
    /// Enables offline cache startup after a process restart for JWT identities. Native Provider mode
    /// first requires online account authentication. This is not an authorization grant.
    /// Reconnect always requires the server to approve this same boundary.</summary>
    public InterfaceDB.Repositories.Synchronization.IRepositoryCursorStore? ScopeApprovalStore { get; init; }
    // Set only by the managed setup adapter after a verified, signed grant. Client-supplied
    // expected IDs alone never authorize offline access.
    internal Func<CancellationToken, ValueTask>? ValidateApprovedAccountAsync { get; init; }
    public StoragePolicy StoragePolicy { get; init; } = StoragePolicy.Default;
    public int MaximumSnapshotRecords { get; init; } = 10_000;
    public long MaximumSnapshotBytes { get; init; } = 64 * 1024 * 1024;
    public TimeSpan AdmissionTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan BusyRetryDelay { get; init; } = TimeSpan.FromMilliseconds(50);
    /// <summary>Borrowed admission-only retry policy; the total wait is bounded by AdmissionTimeout.</summary>
    public ITcpAdmissionRetryPolicy AdmissionRetryPolicy { get; init; } = TcpAdmissionRetryPolicy.Instance;

    internal bool CanReusePlainKeyMetadata(IObjectSerializer<TContract> serializer) =>
        UseChangeTrackingForKeyedOperations && RecordProjection is null
            && RecordSync is null && ScopedKeys is null && Encryptor is { IsPassthrough: true }
            && !RequiresEncryptedCache
            && serializer is IStableIndexValueDecoder { SupportsRetainedIndexValues: true }
            && serializer is not (IContextualObjectSerializer<TContract> or IRotationAwareObjectSerializer<TContract>);

    internal StorageDurabilityMode CommitDurability =>
        TransportValidation.CommitCapability(Connection.RequiredCapabilities) == EncodedStoreCapabilities.DurableCommits
            ? StorageDurabilityMode.Durable : StorageDurabilityMode.Performance;

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Connection);
        TransportValidation.Capabilities(Connection.RequiredCapabilities);
        ArgumentNullException.ThrowIfNull(Connection.Manifest);
        ArgumentNullException.ThrowIfNull(Connection.Limits);
        Connection.Limits.Validate();
        if (Connection.Limits.MaximumBatchItems < 2 || Connection.Limits.MaximumKeyBytes < 64)
            throw new ArgumentException("Typed repositories need at least two batch slots and 64 key bytes.");
        ArgumentNullException.ThrowIfNull(Contract);
        ArgumentNullException.ThrowIfNull(RuntimeTypes);
        ArgumentNullException.ThrowIfNull(Encryptor);
        ArgumentNullException.ThrowIfNull(StoragePolicy);
        StoragePolicy.Writes.Validate(StoragePolicy.DurabilityMode == StorageDurabilityMode.Durable
            || StoragePolicy.RollbackAnchor is not null);
        if (CommitDurability != StorageDurabilityMode.Durable
            && (StoragePolicy.DurabilityMode == StorageDurabilityMode.Durable || StoragePolicy.RollbackAnchor is not null
                || StoragePolicy.Writes.Acknowledgement == WriteAcknowledgement.AfterFlush || RecordSync is not null))
            throw new ArgumentException("Durable storage, rollback protection and record synchronization require durable TCP commits.");
        if (CacheKeys is not null && (RecordProjection is null || RecordSync is null))
            throw new ArgumentException("Independent cache keys require synchronized record access.");
        if (ScopedKeys is not null || CacheKeys is not null)
        {
            _ = StorageAccessPolicy.For<TContract>();
            if (Encryptor is not { IsPassthrough: true } || Serializer is IContextualObjectSerializer<TContract>)
                throw new ArgumentException("Scoped keys require a plain serializer and no separate encryptor.", nameof(ScopedKeys));
        }
        if (UseSnapshotReadAhead && !UseParallelSnapshotDecoding)
            throw new ArgumentException("Snapshot read-ahead requires independent parallel decoding.");
        ArgumentNullException.ThrowIfNull(AdmissionRetryPolicy);
        if (!typeof(TContract).IsInterface) throw new ArgumentException("The stored contract must be an interface.");
        if (Connection.AuthenticationMode is not (TcpStoreAuthenticationMode.JwtBearer or TcpStoreAuthenticationMode.Provider))
            throw new ArgumentException("Typed repositories require an authenticated account over TLS.");
        if (Connection.AuthenticationMode == TcpStoreAuthenticationMode.Provider) ArgumentNullException.ThrowIfNull(Connection.CredentialsProvider);
        else ArgumentNullException.ThrowIfNull(Connection.TokenProvider);
        if (Connection.UseDiscoveryLogin && !Connection.UseConnectionLogin)
            throw new ArgumentException("Discovery login requires a connection login.");
        if (Connection.UseInlineReads && !Connection.UseConnectionLogin)
            throw new ArgumentException("Inline reads require a connection login.");
        if (Connection.UseConnectionLogin && (Connection.AuthenticationMode != TcpStoreAuthenticationMode.Provider
            || !Connection.ReuseRepositoryConnections))
            throw new ArgumentException("A connection login requires Provider mode and repository connection reuse.");
        TransportValidation.ControlString(SerializerEnvelopeFormat, false);
        if (RecordProjection is { } projection)
        {
            if (Connection.Manifest.EnvelopeFormat != TcpRecordProtocol.Format(SerializerEnvelopeFormat, RecordSync?.SchemaId ?? projection.SchemaId, RecordSync is not null))
                throw new ArgumentException("The manifest must match the selected record projection.");
            if (Encryptor is not { IsPassthrough: true } || Serializer is IContextualObjectSerializer<TContract> || ScopedKeys is not null)
                throw new ArgumentException("Configure record storage encryption on the trusted host. Client-encrypted stores require the opaque protocol.");
        }
        else if (Connection.Manifest.EnvelopeFormat != SerializerEnvelopeFormat || TcpRecordProtocol.IsRecordFormat(SerializerEnvelopeFormat))
            throw new ArgumentException("The manifest must match the selected serializer envelope format.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(StoragePolicy.MaximumStoredObjectBytes);
        if (Connection.Manifest.ContractVersion != Contract.ActiveVersion)
            throw new ArgumentException("The manifest and contract baseline versions must match.");
        if (StoragePolicy.RollbackAnchor is not null || Contract.StoragePolicy?.RollbackAnchor is not null)
            throw new NotSupportedException("A local rollback anchor cannot enforce remote commits. Configure protection at the authoritative store.");
        if (StoragePolicy.RetainedVersions is not null || StoragePolicy.RepositoryNotifications is not null)
            throw new NotSupportedException("Remote retained editing and entity notification snapshots are unsupported. Use SubscribeChanges for disposable refresh hints.");
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumSnapshotRecords, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumSnapshotBytes, 16L);
        TransportValidation.Duration(AdmissionTimeout, nameof(AdmissionTimeout));
        TransportValidation.Duration(BusyRetryDelay, nameof(BusyRetryDelay));
    }

    internal IObjectSerializer<TContract> ResolveSerializer()
    {
        var serializer = Serializer;
        if (serializer is null)
        {
            if (RecordProjection is null && SerializerEnvelopeFormat != EnvelopeFormat)
                throw new ArgumentException("A non-default envelope format requires an explicitly configured serializer.");
            serializer = SerializerRegistration.Create<TContract>(
                Math.Min(StoragePolicy.MaximumStoredObjectBytes, Connection.Limits.MaximumPayloadBytes),
                RuntimeTypes, Encryptor);
        }
        if (serializer is not IRevisionObjectSerializer<TContract>)
            throw new ArgumentException("The configured serializer must implement IRevisionObjectSerializer.", nameof(Serializer));
        if (serializer is IContextualObjectSerializer<TContract> contextual)
        {
            if (!ReferenceEquals(contextual.Encryptor, Encryptor))
                throw new ArgumentException("The serializer and repository must use the same encryptor instance.", nameof(Serializer));
        }
        else if (Encryptor is not { IsPassthrough: true })
            throw new ArgumentException("An encrypted repository requires a configured IContextualObjectSerializer.", nameof(Serializer));
        return serializer;
    }
}

/// <summary>The caller must reconcile these keys before deciding whether another mutation is safe.</summary>
public sealed class RemoteRepositoryCommitOutcomeUnknownException : IOException
{
    public IReadOnlyDictionary<string, long?> AttemptedRevisions { get; }
    public RemoteRepositoryCommitOutcomeUnknownException(IReadOnlyDictionary<string, long?> attemptedRevisions, Exception inner)
        : base("The repository batch may have committed. Read fresh state and reconcile the attempted keys; do not blindly retry.", inner)
        => AttemptedRevisions = new System.Collections.ObjectModel.ReadOnlyDictionary<string, long?>(
            new Dictionary<string, long?>(attemptedRevisions, StringComparer.Ordinal));
}
