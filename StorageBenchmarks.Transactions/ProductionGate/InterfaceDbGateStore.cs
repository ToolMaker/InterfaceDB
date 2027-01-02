// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Benchmarks.Transactions.ProductionGate;

internal sealed class InterfaceDbGateStore : IProductionGateStore, IExistenceGateStore, IOrdinalStringGateStore, ICacheReadProbeGateStore, IBatchInsertGateStore, IComparisonIndexProbe
{
    private readonly string _dataRoot;
    private readonly StorageObjectCacheMode _cacheMode;
    private readonly StorageDurabilityMode _durabilityMode;
    private readonly bool _useSearchIndexes;
    private readonly bool _useSidecarWriteLocks;
    private readonly Action<IServiceCollection, ProductionGateContractOptions>? _register;
    private readonly string? _engineName;
    private readonly Func<IRevisionObjectSerializer<IProductionGateRecord>>? _serializerFactory;
    private readonly ContractRepositoryType _repositoryType;
    private readonly ComparisonFeatures _features;
    private readonly IComparisonObserver? _observer;
    private readonly bool _primaryOnly;
    private ServiceProvider? _provider;
    private IRepository<IProductionGateRecord>? _repository;

    public InterfaceDbGateStore(
        string dataRoot,
        StorageObjectCacheMode cacheMode,
        StorageDurabilityMode durabilityMode,
        bool useSearchIndexes = true,
        bool useSidecarWriteLocks = true,
        Action<IServiceCollection, ProductionGateContractOptions>? register = null,
        string? engineName = null,
        ContractRepositoryType repositoryType = ContractRepositoryType.FileSystem,
        Func<IRevisionObjectSerializer<IProductionGateRecord>>? serializerFactory = null,
        ComparisonFeatures? features = null,
        IComparisonObserver? observer = null,
        bool primaryOnly = false)
    {
        _dataRoot = dataRoot;
        _cacheMode = cacheMode;
        _durabilityMode = durabilityMode;
        _features = features ?? ComparisonFeatures.None;
        _observer = observer;
        _primaryOnly = primaryOnly;
        _useSearchIndexes = useSearchIndexes && !primaryOnly;
        _useSidecarWriteLocks = useSidecarWriteLocks;
        _register = register;
        _engineName = engineName;
        _repositoryType = repositoryType;
        _serializerFactory = serializerFactory;
    }

    public string EngineName => _engineName ?? ((_useSearchIndexes, _useSidecarWriteLocks) switch
    {
        (false, _) => "InterfaceDB no search indexes",
        (_, false) => "InterfaceDB no sidecar locks",
        _ => "InterfaceDB"
    });
    public string CacheModeName => _cacheMode.ToString();
    public string DurabilityModeName => _durabilityMode.ToString();

    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_repository is not null)
        {
            throw new InvalidOperationException("InterfaceDB gate store is already initialized.");
        }

        Directory.CreateDirectory(_dataRoot);
        var options = new ProductionGateContractOptions(
            _dataRoot,
            _cacheMode,
            _durabilityMode,
            _useSidecarWriteLocks, _features, _observer?.Telemetry) { RepositoryType = _repositoryType };
        var services = new ServiceCollection();
        var registered = _serializerFactory?.Invoke();
        IObjectSerializer<IProductionGateRecord>? serializer = registered;
        if (_observer?.Encryptor is { } encryptor)
        {
            services.AddKeyedSingleton<IEncryptor>(options.EnvelopeDICacheKey, encryptor);
            // The normal registration wraps its default serializer. A pre-registered
            // format (Protobuf) must use the same authenticated wrapper explicitly.
            if (registered is not null)
                serializer = new EncryptingObjectSerializer<IProductionGateRecord>(
                    registered, encryptor,
                    options.StoragePolicy!.MaximumStoredObjectBytes);
        }
        if (serializer is not null)
            services.AddKeyedSingleton(options.EnvelopeDICacheKey, serializer);
        if (_register is not null) _register(services, options);
        else services.AddRepository<IProductionGateRecord>(
                options, storageIdentityFactory: new ProductionGateIdentityFactory(options));
        if (!_useSearchIndexes)
        {
            services.AddKeyedSingleton<IIndexManager<IProductionGateRecord>>(
                options.EnvelopeDICacheKey,
                (serviceProvider, key) => new PassthroughIndexManager<IProductionGateRecord>(
                    serviceProvider.GetRequiredKeyedService<IEnvelopeRepository<IProductionGateRecord>>(key)));
        }

        _provider = services.BuildServiceProvider();
        if (serializer is not null && !ReferenceEquals(serializer,
                _provider.GetRequiredKeyedService<IObjectSerializer<IProductionGateRecord>>(options.EnvelopeDICacheKey)))
            throw new InvalidOperationException("The selected serializer was replaced during registration.");
        if (_features.Encryption &&
            (_provider.GetRequiredKeyedService<IObjectSerializer<IProductionGateRecord>>(options.EnvelopeDICacheKey)
                is not IContextualObjectSerializer<IProductionGateRecord> encrypted ||
                !ReferenceEquals(encrypted.Encryptor, _observer?.Encryptor)))
            throw new InvalidOperationException("The requested authenticated serializer is missing.");
        _repository = _provider.GetRequiredService<IRepository<IProductionGateRecord>>();
        await _repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (_durabilityMode == StorageDurabilityMode.Durable &&
            _provider.GetRequiredKeyedService<IEnvelopeMetadataRepository<IProductionGateRecord>>(
                options.EnvelopeDICacheKey).CommitDurability != _durabilityMode)
            throw new InvalidOperationException("The repository did not provide the requested durable commit guarantee.");
        if (_observer is not null)
            await _observer.AttachAsync(_provider.GetRequiredService<IEnvelopeRepository<IProductionGateRecord>>(),
                _provider.GetRequiredService<IRepositoryNotifications<IProductionGateRecord>>(),
                _features.Watchers ? _provider.GetRequiredKeyedService<IEnvelopeStorageChangeSource<IProductionGateRecord>>(
                    options.EnvelopeDICacheKey) : null).ConfigureAwait(false);
    }

    public async ValueTask SeedAsync(
        IReadOnlyList<GateRecord> records,
        CancellationToken cancellationToken = default)
    {
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Repository.SaveAsync(ToStorageRecord(record), cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask<GateQueryResult> QueryAsync(
        GateQueryKind kind,
        string exactId,
        CancellationToken cancellationToken = default)
    {
        var materialized = new List<IProductionGateRecord>();
        var results = kind switch
        {
            GateQueryKind.Exact when _primaryOnly => Repository.QueryManyByStorageKeyAsync(exactId, cancellationToken),
            GateQueryKind.Exact => Repository.SearchManyAsync(record => record.Id == exactId, cancellationToken),
            GateQueryKind.Range => Repository.SearchManyAsync(record => record.Age >= 75, cancellationToken),
            GateQueryKind.Prefix => Repository.SearchManyAsync(record => record.Name.StartsWith("customer-00000"), cancellationToken),
            GateQueryKind.Suffix => Repository.SearchManyAsync(record => record.Name.EndsWith("special-tail"), cancellationToken),
            GateQueryKind.Contains => Repository.SearchManyAsync(record => record.Content.Contains("rare-needle"), cancellationToken),
            GateQueryKind.BroadConjunction => Repository.SearchManyAsync(
                record => record.Role == "student" && record.Age >= 40,
                cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };

        await foreach (var record in results.ConfigureAwait(false))
        {
            materialized.Add(record);
        }

        long checksum = 0;
        foreach (var record in materialized)
        {
            checksum += MaterializedChecksum(record);
        }

        GC.KeepAlive(materialized);
        return new GateQueryResult(materialized.Count, checksum);
    }

    public async ValueTask InsertAsync(GateRecord record, CancellationToken cancellationToken = default)
    {
        await Repository.SaveAsync(ToStorageRecord(record), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask InsertBatchAsync(GateRecord[] records, CancellationToken token = default)
    {
        var saved = await Repository.SaveManyAsync(records.Select(ToStorageRecord), token).ConfigureAwait(false);
        if (saved.Count != records.Length) throw new InvalidDataException("Incomplete repository batch.");
    }

    // The gate identity factory assigns the six-field record's ID as its physical key.
    // Keep an ID lookup on the primary key even when secondary search indexes are absent.
    private ValueTask<IProductionGateRecord?> FindAsync(string id, CancellationToken cancellationToken = default)
        => _primaryOnly ? Repository.QueryFirstByStorageKeyAsync(id, cancellationToken)
            : Repository.SearchFirstAsync(candidate => candidate.Id == id, cancellationToken);

    public async ValueTask<Func<ValueTask<bool>>> PrepareExistenceProbeAsync(string id)
    {
        var entity = await FindAsync(id).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Existence probe requires an existing record.");
        return () => Repository.ExistsAsync(entity);
    }

    public async ValueTask<IDisposable> RetainReadObjectsAsync(int expectedCount)
    {
        var objects = new List<IProductionGateRecord>();
        await foreach (var record in Repository.QueryManyAsync(static _ => true)) objects.Add(record);
        if (objects.Count != expectedCount) throw new InvalidOperationException("Cache population count differs.");
        return new ReadRetention(objects);
    }

    public async ValueTask<Func<ValueTask<GateQueryResult>>> PreparePointReadProbeAsync(string id)
    {
        var entity = await FindAsync(id)
            ?? throw new InvalidOperationException("Point-read probe requires an existing record.");
        var key = entity.Envelope!.EnvelopeCacheKey;
        var envelopes = _provider!.GetRequiredService<IEnvelopeRepository<IProductionGateRecord>>();
        return async () =>
        {
            var envelope = await envelopes.GetPhysicalAsync(key)
                ?? throw new InvalidOperationException("Point-read probe lost its record.");
            var record = envelope.ObjectInstance;
            if (record is null && envelope.ObjectInstanceWeakReference is { } weak) weak.TryGetTarget(out record);
            if (record is null) throw new InvalidOperationException("Point-read probe did not materialize its record.");
            return new GateQueryResult(1, MaterializedChecksum(record));
        };
    }

    private sealed class ReadRetention(List<IProductionGateRecord> objects) : IDisposable
    {
        private List<IProductionGateRecord>? _objects = objects;
        public void Dispose() { GC.KeepAlive(_objects); _objects = null; }
    }

    public async ValueTask<GateQueryResult> QueryOrdinalAsync(GateQueryKind kind)
    {
        var results = kind switch
        {
            GateQueryKind.Prefix => Repository.SearchManyAsync(record =>
                record.Name.StartsWith("customer-00000", StringComparison.Ordinal)),
            GateQueryKind.Suffix => Repository.SearchManyAsync(record =>
                record.Name.EndsWith("special-tail", StringComparison.Ordinal)),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var materialized = new List<IProductionGateRecord>();
        await foreach (var record in results.ConfigureAwait(false)) materialized.Add(record);
        var checksum = materialized.Sum(MaterializedChecksum);
        GC.KeepAlive(materialized);
        return new(materialized.Count, checksum);
    }

    private IIndexManager<IProductionGateRecord> IndexManager =>
        _provider!.GetRequiredKeyedService<IIndexManager<IProductionGateRecord>>("ProductionGate");

    public ValueTask<(bool SecondaryIndexes, string Evidence)> ProbeIndexesAsync()
    {
        var range = IndexManager.ExplainSearch(record => record.Age >= 75);
        return ValueTask.FromResult((range.UsesIndexes, range.PlanText));
    }

    public Dictionary<string, string> ExplainStringQueries()
    {
        var manager = IndexManager;
        var prefix = manager.ExplainSearch(record => record.Name.StartsWith("customer-00000", StringComparison.Ordinal));
        var suffix = manager.ExplainSearch(record => record.Name.EndsWith("special-tail", StringComparison.Ordinal));
        if (!prefix.UsesIndexes || !suffix.UsesIndexes)
            throw new InvalidOperationException("The ordinal string control must use the configured indexes.");
        return new()
        {
            ["prefix-default"] = manager.ExplainSearch(record => record.Name.StartsWith("customer-00000")).PlanText,
            ["prefix-ordinal"] = prefix.PlanText,
            ["suffix-default"] = manager.ExplainSearch(record => record.Name.EndsWith("special-tail")).PlanText,
            ["suffix-ordinal"] = suffix.PlanText
        };
    }

    public async ValueTask<bool> UpdateAsync(GateRecord record, CancellationToken cancellationToken = default)
    {
        var existing = await FindAsync(record.Id, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return false;
        }

        existing.Age = record.Age;
        existing.Content = record.Content;
        existing.Revision = record.Revision;
        await Repository.SaveAsync(existing, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async ValueTask<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        var existing = await FindAsync(id, cancellationToken).ConfigureAwait(false);
        return existing is not null
            && await Repository.DeleteAsync(existing, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<Dictionary<string, GateRecord>> SnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, GateRecord>(StringComparer.Ordinal);
        await foreach (var record in Repository.QueryManyAsync(static _ => true, cancellationToken).ConfigureAwait(false))
        {
            var materialized = ((ProductionGateRecord)record).ToGateRecord();
            if (!result.TryAdd(materialized.Id, materialized))
            {
                throw new InvalidOperationException($"InterfaceDB contains duplicate logical id '{materialized.Id}'.");
            }
        }

        return result;
    }

    public async ValueTask ReopenAsync(CancellationToken cancellationToken = default)
    {
        await DisposeProviderAsync().ConfigureAwait(false);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
    }

    public GateStorageStats GetStorageStats()
    {
        if (!Directory.Exists(_dataRoot))
        {
            return default;
        }

        long bytes = 0;
        var files = 0;
        foreach (var path in Directory.EnumerateFiles(_dataRoot, "*", SearchOption.AllDirectories))
        {
            var info = new FileInfo(path);
            bytes += info.Length;
            files++;
        }

        return new GateStorageStats(bytes, files);
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeProviderAsync().ConfigureAwait(false);
    }

    private IRepository<IProductionGateRecord> Repository =>
        _repository ?? throw new InvalidOperationException("InterfaceDB gate store is not initialized.");

    private async ValueTask DisposeProviderAsync()
    {
        _repository = null;
        if (_provider is not null)
        {
            var provider = _provider;
            _provider = null;
            try
            {
                if (_observer is not null) await _observer.DetachAsync().ConfigureAwait(false);
            }
            finally { await provider.DisposeAsync().ConfigureAwait(false); }
        }
    }

    private static ProductionGateRecord ToStorageRecord(GateRecord record) =>
        new(record.Id, record.Name, record.Age, record.Role, record.Content, record.Revision);

    private static long MaterializedChecksum(IProductionGateRecord record) =>
        GateRecordMaterialization.Checksum(
            record.Id,
            record.Name,
            record.Age,
            record.Role,
            record.Content,
            record.Revision);
}

internal sealed class ProductionGateIdentityFactory : IEnvelopeStorageIdentityFactory<IProductionGateRecord>
{
    private readonly ProductionGateContractOptions _options;

    public ProductionGateIdentityFactory(ProductionGateContractOptions options)
    {
        _options = options;
    }

    public StorageObjectCardinality ObjectCardinality => StorageObjectCardinality.Multiple;

    public void InitEnvelope(IObjectEnvelope<IProductionGateRecord> envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var record = envelope.ObjectInstance
            ?? throw new InvalidOperationException("Envelope must contain a production-gate record.");
        envelope.EnvelopeCacheKey = string.IsNullOrWhiteSpace(envelope.EnvelopeCacheKey)
            ? record.Id
            : envelope.EnvelopeCacheKey;
        envelope.Location ??= Path.Combine(
            _options.DataRoot!,
            envelope.VersionTag,
            envelope.EnvelopeCacheKey + _options.FileExtension);
    }
}
