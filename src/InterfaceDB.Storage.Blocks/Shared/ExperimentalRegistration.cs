// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InterfaceDB.Repositories.Adapters.Embedded;

internal interface IRepositoryLimits<out TOptions>
{
    StorageWriteOptions Writes { get; }
    TOptions WithCacheFactory(IPageCacheFactory? factory);
    TOptions WithPolicy(int maximum, CommitMethod method, StorageWriteOptions writes);
    int MaximumBatchRecords { get; }
    int MaximumBatchBytes { get; }
    int IndexedReadKeys { get; }
}

// The two formats differ in file layout and access paths. Serialization, revisions,
// notifications and cache semantics stay in one shared adapter.
internal static class ExperimentalRegistration
{
    internal static IServiceCollection Add<T, TOptions, TStore, TRecord>(IServiceCollection services,
        IDbContractConfigDto<T> contractConfig, TOptions options, StoragePolicy? storagePolicy,
        IEnvelopeStorageIdentityFactory<T>? storageIdentityFactory, IEncryptor? encryptor,
        StoredRuntimeTypeAllowlist<T>? runtimeTypeAllowlist, StoreFormat format,
        Func<IDurableFileSystem?, ISegmentWindowReader?, IStorageSessionFactory<TOptions, TStore>> createFactory,
        Func<TRecord, (string Key, byte[] Payload)> unpack)
        where T : class, IStoredContract<T>
        where TOptions : class, IRepositoryLimits<TOptions>
        where TStore : class, IRecordSession<TRecord>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(contractConfig);
        if (contractConfig.RepositoryType != ContractRepositoryType.None && contractConfig.RepositoryType != format.Kind)
            throw new ArgumentException($"Registration requires RepositoryType.None or {format.Kind}. Cannot replace a configured provider.");
        IDbContractConfigDto<T> config = new ExperimentalConfig<T>(contractConfig, format.Kind);
        if (!string.IsNullOrWhiteSpace(config.MigrationsPath))
            throw new NotSupportedException("Automatic contract upgrades are not implemented by this experimental provider.");
        var key = string.IsNullOrWhiteSpace(config.EnvelopeDICacheKey) ? config.ContractName : config.EnvelopeDICacheKey;
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        key = key.Trim();
        var policy = RollbackPolicyRegistration.Select(config.StoragePolicy, storagePolicy);
        if (policy.RetainedVersions is not null || policy.UsePersistentSearchIndexCatalog || policy.SearchIndexWriteBehindInterval is not null)
            throw new NotSupportedException("These experiments require no retained versions and UsePersistentSearchIndexCatalog=false (no write-behind). Live indexes remain enabled.");
        RollbackPolicyRegistration.Validate(services, key, policy);
        options = options.WithPolicy(policy.NormalizedReadConcurrency, policy.CommitMethod, policy.Writes);
        options.Writes.Validate(policy.DurabilityMode == StorageDurabilityMode.Durable || policy.RollbackAnchor is not null);
        RelationshipRegistration.AddEmbeddedStore<T>(services, key, policy);
        services.AddCoreDefaults();
        services.TryAddKeyedSingleton<IStorageSessionFactory<TOptions, TStore>>(key, (sp, k) =>
            sp.GetService<IStorageSessionFactory<TOptions, TStore>>()
                ?? createFactory(sp.GetKeyedService<IDurableFileSystem>(k) ?? sp.GetService<IDurableFileSystem>(),
                    sp.GetKeyedService<ISegmentWindowReader>(k) ?? sp.GetService<ISegmentWindowReader>()));
        services.TryAddKeyedSingleton<IOfflineCompactor<TOptions>>(key, (sp, k) =>
            sp.GetRequiredKeyedService<IStorageSessionFactory<TOptions, TStore>>(k) as IOfflineCompactor<TOptions>
                ?? throw new NotSupportedException("This session factory does not provide offline compaction."));
        services.TryAddKeyedSingleton(key, config);
        services.TryAddKeyedSingleton(key, (sp, id) => SerializerRegistration.WithCompression(sp, id, policy));
        services.TryAddKeyedSingleton<TOptions>(key, (sp, k) => options.WithCacheFactory(
            sp.GetKeyedService<IPageCacheFactory>(k) ?? sp.GetService<IPageCacheFactory>()));
        services.TryAddKeyedSingleton<IEnvelopeStorageIdentityFactory<T>>(key, (_, _) => storageIdentityFactory ?? new FlatFileNameFactory<T>(config));
        services.TryAddKeyedSingleton<IEncryptor>(key, (sp, _) => encryptor ?? sp.GetService<IEncryptor>() ?? new EncryptionNone());
        SerializerRegistration.Add(services, key, runtimeTypeAllowlist, retainIndexValues: true);
        services.TryAddKeyedSingleton<IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<T>>>(key, (_, _) => new ObjectEnvelopeDictionary<T>());
        var envelopeFactory = EnvelopeFactoryRegistration.Register<T>(services, key,
            () => new FileObjectEnvelope<T>(config) { EnvelopeCacheKey = string.Empty, VersionTag = config.ActiveVersion ?? "1.0.0" });
        services.TryAddKeyedSingleton<IEnvelopeLifecycle<T>>(key, (sp, k) => new EnvelopeLifecycle<T>(envelopeFactory(sp),
            sp.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<T>>(k), sp.GetRequiredKeyedService<IEncryptor>(k),
            physicalKey => StorageEncryptionContext.Create(config, format.Context, physicalKey),
            SerializerRegistration.FieldsFor<T>(sp, k), sp.GetRequiredKeyedService<StoragePolicy>(k).StringCompression));
        services.TryAddKeyedSingleton<IEnvelopeRepository<T>>(key, (sp, k) =>
        {
            var settings = sp.GetRequiredKeyedService<TOptions>(k);
            var factory = sp.GetRequiredKeyedService<IStorageSessionFactory<TOptions, TStore>>(k);
            var binding = new StoreBinding<TRecord>(format, settings.MaximumBatchRecords, settings.MaximumBatchBytes, settings.IndexedReadKeys,
                async directory => await factory.OpenAsync(directory, settings).ConfigureAwait(false), unpack);
            return new ExperimentalEnvelopeRepository<T, TRecord>(config, RollbackPolicyRegistration.Resolve(sp, k, sp.GetRequiredKeyedService<StoragePolicy>(k)), binding,
                sp.GetRequiredKeyedService<IObjectSerializer<T>>(k), sp.GetRequiredKeyedService<IEnvelopeLifecycle<T>>(k),
                sp.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<T>>(k),
                sp.GetRequiredKeyedService<IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<T>>>(k), envelopeFactory(sp),
                sp.GetKeyedService<IWriteConflictStrategy<T>>(k) ?? sp.GetService<IWriteConflictStrategy<T>>(),
                RelationshipRegistration.Publication<T>(sp, k))
            {
                CacheCopies = SerializerRegistration.CacheCopies<T>(sp, k)
            };
        });
        services.TryAddKeyedSingleton<IReaderAndWriter<T>>(key, (sp, k) => sp.GetRequiredKeyedService<IEnvelopeRepository<T>>(k).ReaderAndWriter);
        services.TryAddKeyedSingleton<IIndexManager<T>>(key, (sp, k) => RelationshipIndexManagerFactory.Create(
            sp.GetRequiredKeyedService<IEnvelopeRepository<T>>(k), policy, RelationshipRegistration.Publication<T>(sp, k), sp.IndexFactory(k)));
        services.TryAddKeyedSingleton<IRepository<T>>(key, (sp, k) => new InterfaceRepositoryDb<T>(
            sp.GetRequiredKeyedService<IIndexManager<T>>(k), config, policy, sp.GetRequiredKeyedService<IEnvelopeLifecycle<T>>(k),
            sp.GetRequiredKeyedService<IEnvelopeRepository<T>>(k), sp.GetRequiredKeyedService<TOptions>(k).Writes.Acknowledgement == WriteAcknowledgement.AfterWrite
                ? StorageDurabilityMode.Performance : StorageDurabilityMode.Durable, sp.ChangeFactory<T>(k)));
        services.TryAddKeyedSingleton<IEnvelopeMetadataRepository<T>>(key, (sp, k) => (IEnvelopeMetadataRepository<T>)sp.GetRequiredKeyedService<IRepository<T>>(k));
        services.TryAddKeyedSingleton<IRecordBatchReader<T>>(key, (sp, k) => (IRecordBatchReader<T>)sp.GetRequiredKeyedService<IRepository<T>>(k));
        services.TryAddKeyedSingleton<IRepositoryNotifications<T>>(key, (sp, k) => (IRepositoryNotifications<T>)sp.GetRequiredKeyedService<IRepository<T>>(k));
        var aliasesBefore = services.ToHashSet();
        services.TryAddSingleton<IDbContractConfigDto<T>>(sp => sp.GetRequiredKeyedService<IDbContractConfigDto<T>>(key));
        services.TryAddSingleton<IObjectSerializer<T>>(sp => sp.GetRequiredKeyedService<IObjectSerializer<T>>(key));
        services.TryAddSingleton<IEnvelopeRepository<T>>(sp => sp.GetRequiredKeyedService<IEnvelopeRepository<T>>(key));
        services.TryAddSingleton<IReaderAndWriter<T>>(sp => sp.GetRequiredKeyedService<IReaderAndWriter<T>>(key));
        services.TryAddSingleton<IIndexManager<T>>(sp => sp.GetRequiredKeyedService<IIndexManager<T>>(key));
        services.TryAddSingleton<IRepository<T>>(sp => sp.GetRequiredKeyedService<IRepository<T>>(key));
        services.TryAddSingleton<IEnvelopeMetadataRepository<T>>(sp => sp.GetRequiredKeyedService<IEnvelopeMetadataRepository<T>>(key));
        services.TryAddSingleton<IRecordBatchReader<T>>(sp => sp.GetRequiredKeyedService<IRecordBatchReader<T>>(key));
        services.TryAddSingleton<IRepositoryNotifications<T>>(sp => sp.GetRequiredKeyedService<IRepositoryNotifications<T>>(key));
        RepositoryCompatibilityAlias.Record(services, typeof(T), key, aliasesBefore);
        return services;
    }

    private sealed class ExperimentalConfig<T>(IDbContractConfigDto<T> inner, ContractRepositoryType kind) : IDbContractConfigDto<T>
        where T : class, IStoredContract<T>
    {
        public string EnvelopeDICacheKey => inner.EnvelopeDICacheKey;
        public string ContractName => inner.ContractName;
        public string FileExtension => inner.FileExtension;
        public string? ImplementationsPath => inner.ImplementationsPath;
        public string? ContractPath => inner.ContractPath;
        public string? MigrationsPath => inner.MigrationsPath;
        public string? DataRoot => inner.DataRoot;
        public string? ActiveVersion => inner.ActiveVersion;
        public ContractRepositoryType RepositoryType => kind;
        public StorageObjectCardinality ObjectCardinality => inner.ObjectCardinality;
        public StoragePolicy? StoragePolicy => inner.StoragePolicy;
    }
}
