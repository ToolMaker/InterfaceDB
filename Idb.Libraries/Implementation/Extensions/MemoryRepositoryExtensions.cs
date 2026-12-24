using Idb.Storage.Abstractions.Memory;
using Idb.Storage.Memory;
using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services;
using Idb.Libraries.Abstractions.Services.Cache;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Indexes;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Cache;
using Idb.Libraries.Implementation.Encryption;
using Idb.Libraries.Implementation.Indexes;
using Idb.Libraries.Implementation.Relationships;
using Idb.Libraries.Implementation.Repositories;
using Idb.Libraries.Implementation.Repositories.Memory;
using Idb.Libraries.Implementation.Serialization;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Idb.Libraries.Implementation.Extensions;

public static partial class RepositoryServiceCollectionExtensions
{
    /// <summary>Register a process-local repository without a storage path. Resolve by key as IRepository&lt;T&gt;.</summary>
    public static IServiceCollection AddMemoryRepository<T>(this IServiceCollection services, string databaseKey,
        MemoryRepositoryOptions? options = null, StoragePolicy? storagePolicy = null,
        IEnvelopeStorageIdentityFactory<T>? storageIdentityFactory = null,
        StoredRuntimeTypeAllowlist<T>? runtimeTypeAllowlist = null)
        where T : class, IStoredContract<T> =>
        services.AddMemoryRepository(new MemoryConfig<T>(NormalizeDatabaseKey(databaseKey),
            typeof(T).Name, ((StorageScopeAttribute?)Attribute.GetCustomAttribute(typeof(T), typeof(StorageScopeAttribute)))?.VersionTag
                ?? "1.0.0", storageIdentityFactory?.ObjectCardinality ?? StorageObjectCardinality.Multiple, storagePolicy),
            options, storagePolicy, storageIdentityFactory, runtimeTypeAllowlist);

    /// <summary>Register the memory provider and its ordered persistence subscribers in this DI container.</summary>
    public static IServiceCollection AddMemoryRepository<T>(this IServiceCollection services,
        IDbContractConfigDto<T> contractConfig, MemoryRepositoryOptions? options = null, StoragePolicy? storagePolicy = null,
        IEnvelopeStorageIdentityFactory<T>? storageIdentityFactory = null,
        StoredRuntimeTypeAllowlist<T>? runtimeTypeAllowlist = null)
        where T : class, IStoredContract<T>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(contractConfig);
        ValidateRepositoryType(contractConfig.RepositoryType, ContractRepositoryType.Memory);
        var key = ResolveDatabaseKey(contractConfig);
        var settings = (options ?? new()).Validate(key);
        var policy = RollbackPolicyRegistration.Select(contractConfig.StoragePolicy, storagePolicy);
        RollbackPolicyRegistration.Validate(services, key, policy);
        var version = contractConfig.ActiveVersion ?? "1.0.0";
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        if (!Enum.IsDefined(policy.DurabilityMode) || !Enum.IsDefined(policy.ObjectCacheMode)
            || !Enum.IsDefined(policy.EncryptedFieldWrites)
            || !Enum.IsDefined(storageIdentityFactory?.ObjectCardinality ?? contractConfig.ObjectCardinality))
            throw new ArgumentException("Unknown memory storage policy or cardinality.");
        if (policy.RollbackAnchor is not null || policy.RetainedVersions is not null)
            throw new NotSupportedException("Configure rollback anchors and retained history on persistent stores.");
        if (settings.Mode != MemoryWriteMode.WriteThrough && policy.DurabilityMode == StorageDurabilityMode.Durable)
            throw new InvalidOperationException("Durable acknowledgement requires write-through to durable repositories.");
        if (services.Any(d => d.ServiceType == typeof(IRepository<T>) && d.IsKeyedService && Equals(d.ServiceKey, key)))
            throw new InvalidOperationException("A repository is already registered for this contract and key.");
        if (settings.BackingRepositories.Count != 0)
        {
            foreach (var marker in services.Where(d => !d.IsKeyedService && d.ServiceType == typeof(MemoryTargets<T>))
                         .Select(d => d.ImplementationInstance).OfType<MemoryTargets<T>>())
                if (marker.Keys.Intersect(settings.BackingRepositories, StringComparer.OrdinalIgnoreCase).Any())
                    throw new InvalidOperationException("Each backing repository needs a single memory writer.");
            services.AddSingleton(new MemoryTargets<T>(settings.BackingRepositories));
            foreach (var target in settings.BackingRepositories)
                services.AddSingleton(new RelationshipBacking(typeof(T), target));
        }
        var config = new MemoryConfig<T>(key, contractConfig.ContractName, version,
            storageIdentityFactory?.ObjectCardinality ?? contractConfig.ObjectCardinality, policy);
        // Reserve this key for the contract even when File is registered afterwards.
        TryAddRegistrationMarker(services, key, config);
        var internalKey = new InternalDatabaseServiceKey(key, typeof(T));
        services.AddKeyedSingleton<IDbContractConfigDto<T>>(key, config);
        services.TryAddKeyedSingleton(key, policy);
        services.TryAddKeyedSingleton(key, runtimeTypeAllowlist ?? StoredRuntimeTypeAllowlist<T>.Default);
        services.AddCoreDefaults();
        services.TryAddSingleton<IResidentStoreFactory>(ResidentStoreFactory.Instance);
        services.TryAddSingleton<IEncryptor, EncryptionNone>();
        services.TryAddKeyedSingleton<IEncryptor>(key, (sp, _) => sp.GetRequiredService<IEncryptor>());
        services.TryAddKeyedSingleton<IEnvelopeStorageIdentityFactory<T>>(key, (_, _) =>
            storageIdentityFactory ?? new MemoryIdentity<T>(config));
        services.TryAddKeyedSingleton(key, (sp, k) => new BinaryObjectSerializer<T>(
            MessagePackSerializerOptions.Standard.WithResolver(MessagePack.Resolvers.TypelessContractlessStandardResolver.Instance),
            maximumPayloadBytes: policy.NormalizedMaximumStoredObjectBytes, allowLegacyTypelessPayloads: false,
            runtimeTypeAllowlist: sp.GetRequiredKeyedService<StoredRuntimeTypeAllowlist<T>>(k)));
        services.TryAddKeyedSingleton<IObjectSerializer<T>>(key, (sp, k) =>
        {
            var plain = sp.GetRequiredKeyedService<BinaryObjectSerializer<T>>(k);
            var encryptor = sp.GetRequiredKeyedService<IEncryptor>(k);
            return encryptor is EncryptionNone ? plain : new EncryptingObjectSerializer<T>(plain, encryptor);
        });
        var envelopeFactory = EnvelopeFactoryRegistration.Register<T>(services, key, () =>
            new FileObjectEnvelope<T> { EnvelopeCacheKey = string.Empty, VersionTag = version });
        services.TryAddKeyedSingleton<IEnvelopeLifecycle<T>>(key, (sp, k) =>
            new EnvelopeLifecycle<T>(envelopeFactory(sp),
                sp.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<T>>(k), sp.GetRequiredKeyedService<IEncryptor>(k),
                physical => StorageEncryptionContext.Create(config, "memory", physical), policy.EncryptedFieldWrites));

        services.AddKeyedSingleton<ICacheGeneration>(internalKey, static (_, _) => new CacheGeneration());
        services.AddKeyedSingleton<IRevisionTimestampGenerator>(internalKey, static (sp, _) =>
            new MonotonicRevisionTimestampGenerator(sp.GetService<TimeProvider>()));
        services.AddKeyedSingleton<RelationshipPublication<T>>(internalKey, (sp, _) =>
            RelationshipRegistration.Publication<T>(sp, key) ?? new RelationshipPublication<T>());
        services.AddKeyedSingleton<IMemoryBacking<T>[]>(internalKey, (sp, _) =>
            ResolveTargets<T>(sp, settings, version, policy,
                sp.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<T>>(key).ObjectCardinality));
        if (settings.ReuseScalarSnapshots)
            services.AddKeyedSingleton<IMemoryReadCopies<T>>(internalKey, (sp, _) =>
                new ScalarMemoryReads<T>(sp.GetRequiredKeyedService<StoredRuntimeTypeAllowlist<T>>(key).RuntimeTypes));
        services.AddKeyedSingleton<IEnvelopeRepository<T>>(key, (sp, k) =>
        {
            RollbackPolicyRegistration.Resolve(sp, key, policy);
            var serializer = sp.GetRequiredKeyedService<IObjectSerializer<T>>(k);
            var encryptor = sp.GetRequiredKeyedService<IEncryptor>(k);
            if (encryptor is not EncryptionNone && (serializer is not IContextualObjectSerializer<T> encrypted
                || !ReferenceEquals(encrypted.Encryptor, encryptor)))
                throw new InvalidOperationException("The memory serializer must use the configured encryption provider.");
            var lifecycle = sp.GetRequiredKeyedService<IEnvelopeLifecycle<T>>(k);
            var allowCopies = settings.ReuseScalarSnapshots && encryptor is EncryptionNone
                && serializer is BinaryObjectSerializer<T> and IParallelEnvelopeDecoder { SupportsParallelReads: true }
                && lifecycle.GetType() == typeof(EnvelopeLifecycle<T>)
                && lifecycle is IParallelEnvelopeLifecycle { SupportsParallelReads: true };
            return new MemoryRepository<T>(config, policy, settings, lifecycle,
                sp.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<T>>(k),
                serializer, sp.GetRequiredKeyedService<IRevisionTimestampGenerator>(internalKey),
                sp.GetRequiredKeyedService<ICacheGeneration>(internalKey),
                sp.GetRequiredKeyedService<RelationshipPublication<T>>(internalKey),
                sp.GetRequiredKeyedService<IMemoryBacking<T>[]>(internalKey),
                sp.GetKeyedService<IWriteConflictStrategy<T>>(k) ?? sp.GetService<IWriteConflictStrategy<T>>(),
                sp.GetKeyedService<IResidentStoreFactory>(k) ?? sp.GetRequiredService<IResidentStoreFactory>(),
                allowCopies ? sp.GetRequiredKeyedService<IMemoryReadCopies<T>>(internalKey) : null);
        });
        services.AddKeyedSingleton<IMemoryRepositoryControl<T>>(key, (sp, k) =>
            (IMemoryRepositoryControl<T>)sp.GetRequiredKeyedService<IEnvelopeRepository<T>>(k));
        services.AddKeyedSingleton<IReaderAndWriter<T>>(key,
            (sp, k) => sp.GetRequiredKeyedService<IEnvelopeRepository<T>>(k).ReaderAndWriter);
        services.AddKeyedSingleton<IObjectWriter<T>>(key,
            (sp, k) => sp.GetRequiredKeyedService<IReaderAndWriter<T>>(k).Writer);
        services.AddKeyedSingleton<IObjectReader<T>>(key,
            (sp, k) => sp.GetRequiredKeyedService<IReaderAndWriter<T>>(k).Reader);
        services.AddKeyedSingleton<IIndexManager<T>>(key, (sp, k) =>
            RelationshipIndexManagerFactory.Create(sp.GetRequiredKeyedService<IEnvelopeRepository<T>>(k),
                policy, sp.GetRequiredKeyedService<RelationshipPublication<T>>(internalKey), sp.IndexFactory(k)));
        services.AddKeyedSingleton<IRepository<T>>(key, (sp, k) =>
        {
            sp.GetService<RelationshipBindings>()?.ValidateSource(typeof(T));
            var index = sp.GetRequiredKeyedService<IIndexManager<T>>(k);
            var targets = sp.GetRequiredKeyedService<IMemoryBacking<T>[]>(internalKey);
            var durable = settings.Mode == MemoryWriteMode.WriteThrough &&
                targets.All(store => store.Durability == StorageDurabilityMode.Durable);
            return new InterfaceRepositoryDb<T>(index, config, policy, sp.GetRequiredKeyedService<IEnvelopeLifecycle<T>>(k),
                sp.GetRequiredKeyedService<IEnvelopeRepository<T>>(k),
                durable ? StorageDurabilityMode.Durable : StorageDurabilityMode.Performance);
        });
        services.AddKeyedSingleton<IEnvelopeMetadataRepository<T>>(key, (sp, k) =>
            (IEnvelopeMetadataRepository<T>)sp.GetRequiredKeyedService<IRepository<T>>(k));
        services.AddKeyedSingleton<IRepositoryNotifications<T>>(key, (sp, k) =>
            (IRepositoryNotifications<T>)sp.GetRequiredKeyedService<IRepository<T>>(k));

        // A default contributed by one of our own subscribers would bypass the memory writer.
        // Redirect only provider-owned aliases. Preserve explicit application bindings and
        // defaults that refer to an independent dataset of the same contract.
        var defaults = services.Where(d => !d.IsKeyedService && d.ImplementationInstance is RepositoryCompatibilityAlias)
            .Select(d => (RepositoryCompatibilityAlias)d.ImplementationInstance!)
            .Where(a => a.ContractType == typeof(T) && settings.BackingRepositories.Contains(a.DatabaseKey))
            .Select(a => a.Descriptor).ToHashSet();
        var before = services.ToHashSet();
        void Alias<TService>(bool transient = false) where TService : class
        {
            var existing = services.LastOrDefault(d => !d.IsKeyedService && d.ServiceType == typeof(TService));
            if (existing is not null && defaults.Contains(existing)) services.Remove(existing);
            if (transient) services.TryAddTransient(sp => sp.GetRequiredKeyedService<TService>(key));
            else services.TryAddSingleton(sp => sp.GetRequiredKeyedService<TService>(key));
        }
        Alias<IRepository<T>>();
        Alias<IEnvelopeRepository<T>>();
        Alias<IEnvelopeMetadataRepository<T>>();
        Alias<IRepositoryNotifications<T>>();
        Alias<IMemoryRepositoryControl<T>>();
        Alias<IIndexManager<T>>();
        Alias<IEnvelopeLifecycle<T>>();
        Alias<IEnvelopeStorageIdentityFactory<T>>();
        Alias<IObjectEnvelope<T>>(transient: true);
        Alias<IObjectSerializer<T>>();
        Alias<IReaderAndWriter<T>>();
        Alias<IObjectWriter<T>>();
        Alias<IObjectReader<T>>();
        Alias<IDbContractConfigDto<T>>();
        RepositoryCompatibilityAlias.Record(services, typeof(T), key, before);
        return services;
    }

    private static IMemoryBacking<T>[] ResolveTargets<T>(IServiceProvider provider, MemoryRepositoryOptions options,
        string version, StoragePolicy policy, StorageObjectCardinality cardinality) where T : class, IStoredContract<T>
    {
        var targets = new List<IMemoryBacking<T>>();
        var unique = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var name in options.BackingRepositories)
        {
            if (provider.GetRequiredService<IServiceProviderIsKeyedService>()
                .IsKeyedService(typeof(IMemoryRepositoryControl<T>), name))
                throw new InvalidOperationException("A memory repository cannot subscribe to another memory repository.");
            var registered = provider.GetRequiredKeyedService<IRepository<T>>(name);
            if (!unique.Add(registered) || registered is not IEnvelopeMetadataRepository<T> backing ||
                registered is not IEnvelopeImportRepository<T> or not IRevisionFloor ||
                registered is not IRepositoryReadProfile { Placement: RepositoryPlacement.Local, SupportsDetachedReads: true }
                || registered.RepositoryType is ContractRepositoryType.Memory or ContractRepositoryType.Remote)
                throw new NotSupportedException("Use distinct, direct local backing repositories with conditional writes.");
            if (policy.DurabilityMode == StorageDurabilityMode.Durable &&
                backing.CommitDurability != StorageDurabilityMode.Durable)
                throw new InvalidOperationException("Every backing store must confirm durable commits.");
            if (provider.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<T>>(name).ObjectCardinality != cardinality)
                throw new InvalidOperationException("Memory and its backing repositories must agree on key cardinality.");
            var storage = provider.GetRequiredKeyedService<IEnvelopeRepository<T>>(name);
            if (!unique.Add(storage))
                throw new InvalidOperationException("Memory backing repositories must reference distinct stores.");
            targets.Add(new RepositoryBacking<T>(name, backing, version, storage));
        }
        return [.. targets];
    }

    private sealed record MemoryTargets<T>(IReadOnlyList<string> Keys);

    private sealed record MemoryConfig<T>(string EnvelopeDICacheKey, string ContractName, string ActiveVersion,
        StorageObjectCardinality ObjectCardinality, StoragePolicy? StoragePolicy)
        : IDbContractConfigDto<T> where T : class, IStoredContract<T>
    {
        public ContractRepositoryType RepositoryType => ContractRepositoryType.Memory;
        public string FileExtension => string.Empty;
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? DataRoot => null;
    }

    private sealed class MemoryIdentity<T>(IDbContractConfigDto<T> config)
        : IEnvelopeStorageIdentityFactory<T> where T : class, IStoredContract<T>
    {
        public StorageObjectCardinality ObjectCardinality => config.ObjectCardinality;
        public void InitEnvelope(IObjectEnvelope<T> envelope)
        {
            if (string.IsNullOrWhiteSpace(envelope.EnvelopeCacheKey))
                envelope.EnvelopeCacheKey = ObjectCardinality == StorageObjectCardinality.Single
                    ? config.ContractName : Guid.CreateVersion7().ToString("N");
            envelope.Location = envelope.EnvelopeCacheKey;
        }
    }
}
