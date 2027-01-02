// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Engine.Storage.Memory;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Networking.Tcp.Search;

/// <summary>The host may use GetMany to refresh a retained index only if this
/// registration guarantees the current value of every returned key, equivalent
/// to the individual reads of the same committed state. An arbitrary
/// decorator does not inherit this guarantee from its inner storage.</summary>
internal interface ICurrentChangeBatchReader
{
    bool SupportsCurrentChangeBatches { get; }
}

/// <summary>Per-alias resource limits for server-side contract searches.</summary>
public sealed record TcpSearchOptions
{
    internal IRuntimeSearchIndexStoreFactory? RuntimeStores { get; init; }
    /// <summary>Additional host-side gate on every server search and continuation. A data access
    /// policy implementing IQueryAccessPolicy is also enforced, independently of this setting.</summary>
    public IQueryAccessPolicy? QueryAccessPolicy { get; init; }
    /// <summary>Host policy for verified stale references before the first search page is returned.</summary>
    public IIndexRecoveryPolicy? IndexRecoveryPolicy { get; init; }
    /// <summary>Optional host-side overlap estimates. Shared across this alias's authorized partitions.
    /// Use a thread-safe provider that does not retain per-scope observations.</summary>
    public IIndexStatistics? IndexStatistics { get; init; }
    public int MaximumRecords { get; init; } = 10_000;
    public long MaximumBytes { get; init; } = 64L * 1024 * 1024;
    /// <summary>Bounded number of partitions with retained indexes. Use zero for
    /// stores without a complete change feed. Each approved data partition occupies one slot.</summary>
    public int MaximumCachedPartitions { get; init; } = 4;
    /// <summary>Host opt-in for stable, plain record views with a complete change feed.
    /// An unchanged revision must project to the same values for every authorized reader
    /// of a partition, including the factory, property accessors and decoder. The host
    /// may retain all visible indexed scalar values once per data partition.
    /// Keeping the default or setting MaximumCachedPartitions to zero rebuilds each projected query.</summary>
    public bool ReuseStableProjectedIndexes { get; init; }
    /// <summary>
    /// Keep equal index keys in place when refreshing a plain, retained search index.
    /// An edit can then leave tied matches in a different order than removing and
    /// reinserting them. Leave off if clients rely on that order or on the first tied hit.
    /// Projected views retain their existing refresh rules.
    /// </summary>
    public bool RetainUnchangedIndexEntries { get; init; }
    /// <summary>Permit the registered plain serializer to validate a complete envelope and
    /// extract only the indexed scalars. Enable only for models with side-effect-free
    /// constructors and auto-properties. Unknown layouts use ordinary decoding.</summary>
    public bool UseScalarEnvelopeReads { get; init; }
    /// <summary>Optional local, encrypted checkpoint for retained indexes. The authorized
    /// database and its change feed always decide whether a checkpoint can be reused.</summary>
    public TcpSearchIndexPersistence? LocalIndex { get; init; }
    /// <summary>Opt in to up to eight workers for small, plain records on a cold index build.
    /// Only use with thread-safe model constructors and envelope setters. The decoder must
    /// explicitly support parallel reads. Projected views and large records stay sequential.</summary>
    public int MaximumBuildConcurrency { get; init; } = 1;
    internal IReadExecutionPolicy? ReadExecutionPolicy { get; init; }
    public IPropertyIndexFactory IndexFactory { get; init; } = SearchIndexServices.Default.Properties;
    /// <summary>Creates a separate, empty in-memory index repository per authorized search partition.</summary>
    public IIndexRepositoryFactory IndexRepositoryFactory { get; init; } = SearchIndexServices.Default.Repositories;
}

/// <summary>Search is a host decision. The contract, serializer, allowed fields and
/// partition always come from the deployment, never from a caller.</summary>
public static class TcpServerSearch
{
    /// <summary>Search plain envelopes on a trusted host. Use the same explicit
    /// implementation allowlist used by the typed clients.</summary>
    public static TcpStoreRegistration WithServerSearch<T>(this TcpStoreRegistration registration,
        IDbContractConfigDto<T> contract, IRevisionObjectSerializer<T> serializer, TcpSearchOptions? options = null)
        where T : class, IStoredContract<T>
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(serializer);
        if (registration.Search is not null || registration.RecordEndpoint is not null
            || registration.Manifest.ContractVersion != contract.ActiveVersion)
            throw new ArgumentException("Bind search once to the active, unprojected contract.");
        if (options?.ReuseStableProjectedIndexes == true)
            throw new ArgumentException("Projected index reuse requires a record view.", nameof(options));
        if (serializer is IContextualObjectSerializer<T> || EncryptedStorageFieldProcessor<T>.RequiresEncryption
            || serializer is not IStableIndexValueDecoder { SupportsRetainedIndexValues: true })
            throw new ArgumentException("Envelope search requires a stable plain decoder. Use a trusted record view for host encryption.");
        if (options?.LocalIndex is not null && serializer is IRotationAwareObjectSerializer<T>)
            throw new ArgumentException("Persisted search indexes require a plain, stable decoder without rotation.", nameof(options));
        if (options is { MaximumBuildConcurrency: > 1 and <= 8 })
        {
            var policy = contract.StoragePolicy;
            options = options with
            {
                MaximumBuildConcurrency = serializer is IParallelEnvelopeDecoder { SupportsParallelReads: true }
                    && serializer is not IRotationAwareObjectSerializer<T>
                        ? Math.Min(options.MaximumBuildConcurrency, policy?.NormalizedReadConcurrency ?? 8) : 1,
                ReadExecutionPolicy = policy?.ReadExecutionPolicy
            };
        }
        if (StorageAccessPolicy.Find<T>() is not null) registration = registration.WithContract<T>();
        var codec = new EncodedEnvelopeSerializer<T>(serializer, contract.StoragePolicy?.MaximumStoredObjectBytes ?? int.MaxValue);
        var fields = EncryptedStorageFieldProcessor<T>.DeclaresFields
            ? new EncryptedStorageFieldProcessor<T>(new EncryptionNone(), null, SerializerRegistration.FieldsFor<T>(serializer),
                contract.StoragePolicy?.StringCompression) : null;
        SearchRow<T> Decode(string key, byte[] bytes)
        {
            var envelope = codec.Deserialize(key, bytes, []);
            if (envelope.VersionTag != contract.ActiveVersion || envelope.ObjectInstance is not { } item)
                throw new InvalidDataException("Invalid indexed envelope.");
            envelope.Location = key;
            envelope.State = InterfaceDB.Contracts.StorageObjectState.Active;
            StoredContractEnvelopeAccessor<T>.SetEnvelope(item, envelope);
            return new(fields?.WrapForRead(item, envelope) ?? item, envelope.RevisionTimestampUtcMicroseconds);
        }
        return registration with
        {
            Search = new TcpSearchRegistration<T>(registration.Alias, registration.Manifest, options ?? new(),
                null, Decode, serializer.ReadRevision,
                fields is null && options?.UseScalarEnvelopeReads == true && serializer is not IRotationAwareObjectSerializer<T>
                    ? serializer as IScalarEnvelopeReaderFactory<T> : null,
                contract.StoragePolicy?.MaximumStoredObjectBytes ?? int.MaxValue)
        };
    }

    /// <summary>Search the already authorized scalar view of a record endpoint.
    /// Only the record endpoint reads private envelopes. Projected indexes are lease-local by default.</summary>
    public static TcpStoreRegistration WithServerSearch(this TcpStoreRegistration registration,
        TcpSearchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (registration.Search is not null || registration.RecordEndpoint is not { } records)
            throw new ArgumentException("Configure a record view before enabling projected searches.");
        return registration with { Search = records.CreateSearch(options ?? new()) };
    }
}

internal readonly record struct SearchRow<T>(T? Item, long Revision, object?[]? Values = null);

internal interface ITcpSearchRegistration
{
    ITcpQueryExecutor Create(TcpStoreRegistration registration, IDataAccessPolicy policy);
}

internal interface ITcpQueryExecutor : IDisposable, IAsyncDisposable
{
    ITcpSearchSession Open(IRepositoryRevisionSession store, ITcpRecordSession? records, DataAccessScope scope, TransportLimits limits);
}

internal interface ITcpSearchSession
{
    ValueTask<EncodedStoreResponse> ReadAsync(EncodedStoreRequest request, CancellationToken token, DataAccessContext? context = null);
    void Reset();
}

internal sealed class TcpSearchRegistration<T>(string alias, CompatibilityManifest manifest, TcpSearchOptions options,
    ITcpSearchFields? view, Func<string, byte[], SearchRow<T>> decode,
    Func<ReadOnlyMemory<byte>, long>? readRevision, IScalarEnvelopeReaderFactory<T>? scalars = null,
    int maximumBytes = int.MaxValue) : ITcpSearchRegistration
    where T : class, IStoredContract<T>
{
    public ITcpQueryExecutor Create(TcpStoreRegistration registration, IDataAccessPolicy policy)
    {
        if (registration.Alias != alias || registration.Manifest != manifest
            || (registration.RecordEndpoint is null) != (view is null))
            throw new ArgumentException("Search must be bound to the deployed alias and view.");
        if (registration.Store is IAccessContextEncodedStore)
            throw new ArgumentException("Caller-dependent stores cannot provide a shared search index.");
        if (typeof(T).GetInterfaces().Prepend(typeof(T)).SelectMany(t => t.GetProperties())
            .Any(p => p.IsDefined(typeof(StorageAccessClaimAttribute), false)) && policy is not IContractDataAccessPolicy<T>)
            throw new ArgumentException("The contract's ownership fields require its data access policy.");
        if (options.MaximumRecords < 1 || options.MaximumBytes < 16 || options.MaximumCachedPartitions < 0
            || options.MaximumBuildConcurrency is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(options));
        ArgumentNullException.ThrowIfNull(options.IndexFactory);
        ArgumentNullException.ThrowIfNull(options.IndexRepositoryFactory);
        var fields = TcpSearchField.Discover<T>(view);
        if (fields.Count == 0) throw new ArgumentException("No approved scalar search indexes were found.");
        var transientView = view is not null && (!options.ReuseStableProjectedIndexes || options.MaximumCachedPartitions == 0);
        if (options.LocalIndex is { } local)
        {
            local.Validate();
            if (transientView || options.MaximumCachedPartitions == 0)
                throw new ArgumentException("Local checkpoints require a retained, stable host search index.", nameof(options));
        }
        var definitions = fields.Values.Select(f => f.Definition).ToArray();
        var reader = scalars?.BindScalarReader(definitions.Select(d => d.Path).ToArray());
        SearchRow<T> Read(string key, byte[] bytes)
        {
            if (bytes.Length <= maximumBytes && !string.IsNullOrWhiteSpace(key) &&
                reader!.TryRead(bytes, key, manifest.ContractVersion, out var revision, out var values))
                return new(null, revision, values);
            return decode(key, bytes);
        }
        var access = policy as IQueryAccessPolicy;
        var validator = new TcpQueryValidator<T>(fields, transientView, access is not null || options.QueryAccessPolicy is not null);
        return new TcpQueryExecutor<T>(validator, reader is null ? decode : Read, readRevision,
            definitions, transientView ? options with { MaximumCachedPartitions = 0 } : options, view,
            options.LocalIndex is { } settings ? new TcpSearchIndexCheckpoints(settings, registration, typeof(T)) : null,
            registration.Store is ICurrentChangeBatchReader { SupportsCurrentChangeBatches: true }, access);
    }
}
