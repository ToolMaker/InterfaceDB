// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Contracts.Migrations;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Maintenance;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.Atlas.Sessions;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Repositories.Adapters.Embedded;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InterfaceDB.Repositories;

public static class AtlasCoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers a complete InterfaceDB repository backed by AtlasCore. The upper repository and
    /// query/index layers remain unchanged; only envelope persistence is replaced.
    /// </summary>
    public static IServiceCollection AddAtlasCoreRepository<TContract>(
        this IServiceCollection services,
        IDbContractConfigDto<TContract> contractConfig,
        AtlasCoreRepositoryOptions? atlasCoreOptions = null,
        StoragePolicy? storagePolicy = null,
        IEnvelopeStorageIdentityFactory<TContract>? storageIdentityFactory = null,
        IEncryptor? encryptor = null,
        StoredRuntimeTypeAllowlist<TContract>? runtimeTypeAllowlist = null)
        where TContract : class, IStoredContract<TContract>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(contractConfig);
        if (contractConfig.RepositoryType is not (
            ContractRepositoryType.None or ContractRepositoryType.AtlasCore))
        {
            throw new InvalidOperationException(
                $"Repository config declares '{contractConfig.RepositoryType}', but AtlasCore registration was requested.");
        }

        var effectiveConfig = contractConfig.RepositoryType == ContractRepositoryType.AtlasCore
            ? contractConfig
            : new AtlasCoreContractConfig<TContract>(contractConfig);
        var databaseKey = ResolveDatabaseKey(effectiveConfig);
        var policy = RollbackPolicyRegistration.Select(effectiveConfig.StoragePolicy, storagePolicy);
        RollbackPolicyRegistration.Validate(services, databaseKey, policy);
        var options = AtlasCoreRepositoryOptions.Resolve(policy, atlasCoreOptions);

        RelationshipRegistration.AddEmbeddedStore<TContract>(services, databaseKey, policy);
        services.AddCoreDefaults();
        services.TryAddKeyedSingleton<IStorageSessionFactory<AtlasCoreOptions, IAtlasCoreSession>>(databaseKey,
            (sp, key) => sp.GetService<IStorageSessionFactory<AtlasCoreOptions, IAtlasCoreSession>>()
                ?? new AtlasCoreSessionFactory(sp.GetKeyedService<ISegmentWindowReader>(key)
                    ?? sp.GetService<ISegmentWindowReader>()));
        services.TryAddSingleton<IEncryptor, EncryptionNone>();
        services.TryAddKeyedSingleton<IDbContractConfigDto<TContract>>(databaseKey, effectiveConfig);
        services.TryAddKeyedSingleton(databaseKey, (sp, id) => SerializerRegistration.WithCompression(sp, id, policy));
        services.TryAddKeyedSingleton<AtlasCoreRepositoryOptions>(databaseKey, (sp, key) =>
        {
            if (!ReferenceEquals(options.StoreOptions.DurableFileSystem, DurableFileSystem.Instance)) return options;
            var files = sp.GetKeyedService<IDurableFileSystem>(key) ?? sp.GetService<IDurableFileSystem>();
            return files is null || ReferenceEquals(files, DurableFileSystem.Instance) ? options : options with
            {
                StoreOptions = options.StoreOptions with { DurableFileSystem = files }
            };
        });
        if (storageIdentityFactory is not null)
        {
            services.Add(ServiceDescriptor.KeyedSingleton(
                typeof(IEnvelopeStorageIdentityFactory<TContract>),
                databaseKey,
                storageIdentityFactory));
        }
        else
        {
            services.TryAddKeyedSingleton<IEnvelopeStorageIdentityFactory<TContract>>(
                databaseKey,
                (_, _) => new FlatFileNameFactory<TContract>(effectiveConfig));
        }

        if (encryptor is not null)
        {
            services.Add(ServiceDescriptor.KeyedSingleton(typeof(IEncryptor), databaseKey, encryptor));
        }
        else
        {
            services.TryAddKeyedSingleton<IEncryptor>(
                databaseKey,
                (sp, _) => sp.GetRequiredService<IEncryptor>());
        }

        SerializerRegistration.Add(services, databaseKey, runtimeTypeAllowlist,
            retainIndexValues: policy.UseScalarEnvelopeReads);
        services.TryAddKeyedSingleton<
            IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>>>(
            databaseKey,
            (_, _) => new ObjectEnvelopeDictionary<TContract>());
        var envelopeFactory = EnvelopeFactoryRegistration.Register<TContract>(
            services, databaseKey, () => new FileObjectEnvelope<TContract>(effectiveConfig)
            {
                EnvelopeCacheKey = string.Empty,
                VersionTag = effectiveConfig.ActiveVersion ?? "1.0.0"
            });
        services.TryAddKeyedSingleton<IEnvelopeLifecycle<TContract>>(databaseKey, (sp, key) =>
            new EnvelopeLifecycle<TContract>(
                envelopeFactory(sp),
                sp.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<TContract>>(key),
                sp.GetRequiredKeyedService<IEncryptor>(key),
                physicalKey => StorageEncryptionContext.Create(effectiveConfig, "atlas-core", physicalKey),
                SerializerRegistration.FieldsFor<TContract>(sp, key), sp.GetRequiredKeyedService<StoragePolicy>(key).StringCompression));
        services.TryAddKeyedSingleton<IEnvelopeRepository<TContract>>(databaseKey, (sp, key) =>
            new AtlasCoreEnvelopeRepository<TContract>(
                sp.GetRequiredKeyedService<IDbContractConfigDto<TContract>>(key),
                RollbackPolicyRegistration.Resolve(sp, key, sp.GetRequiredKeyedService<StoragePolicy>(key)),
                sp.GetRequiredKeyedService<AtlasCoreRepositoryOptions>(key),
                sp.GetRequiredKeyedService<IObjectSerializer<TContract>>(key),
                sp.GetRequiredKeyedService<IEnvelopeLifecycle<TContract>>(key),
                sp.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<TContract>>(key),
                sp.GetRequiredKeyedService<
                    IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>>>(key),
                envelopeFactory(sp),
                sp.GetRequiredKeyedService<IEncryptor>(key),
                sp.GetServices<IMigration>(),
                sp.GetKeyedService<IWriteConflictStrategy<TContract>>(key) ?? sp.GetService<IWriteConflictStrategy<TContract>>())
            {
                SessionFactory = sp.GetRequiredKeyedService<IStorageSessionFactory<AtlasCoreOptions, IAtlasCoreSession>>(key),
                CacheCopies = SerializerRegistration.CacheCopies<TContract>(sp, key),
                LinkedReads = RelationshipRegistration.Publication<TContract>(sp, key)
            });
        services.TryAddKeyedSingleton<AtlasCoreRepositoryFacade<TContract>>(databaseKey, (sp, key) =>
            new AtlasCoreRepositoryFacade<TContract>(
                sp.GetRequiredKeyedService<IEnvelopeRepository<TContract>>(key)));
        services.TryAddKeyedSingleton<IEncryptionKeyMigration<TContract>>(databaseKey, (sp, key) =>
            sp.GetRequiredKeyedService<AtlasCoreRepositoryFacade<TContract>>(key));
        services.TryAddKeyedSingleton<IAtlasCoreRepositoryMaintenance<TContract>>(databaseKey, (sp, key) =>
            sp.GetRequiredKeyedService<AtlasCoreRepositoryFacade<TContract>>(key));
        services.TryAddKeyedSingleton<ICompactionMaintenance<TContract>>(databaseKey, (sp, key) =>
            sp.GetRequiredKeyedService<AtlasCoreRepositoryFacade<TContract>>(key));
        services.TryAddKeyedSingleton<IAtlasConcurrentRepositoryMaintenance<TContract>>(databaseKey, (sp, key) =>
            sp.GetRequiredKeyedService<AtlasCoreRepositoryFacade<TContract>>(key));
        services.TryAddKeyedSingleton<IReaderAndWriter<TContract>>(databaseKey, (sp, key) =>
            sp.GetRequiredKeyedService<IEnvelopeRepository<TContract>>(key).ReaderAndWriter);
        services.TryAddKeyedSingleton<IIndexManager<TContract>>(databaseKey, (sp, key) =>
            RelationshipIndexManagerFactory.Create(
                sp.GetRequiredKeyedService<IEnvelopeRepository<TContract>>(key),
                sp.GetRequiredKeyedService<StoragePolicy>(key),
                RelationshipRegistration.Publication<TContract>(sp, key), sp.IndexFactory(key)));
        services.TryAddKeyedSingleton<IRepository<TContract>>(databaseKey, (sp, key) =>
        {
            sp.GetService<RelationshipBindings>()?.ValidateSource(typeof(TContract));
            return new InterfaceRepositoryDb<TContract>(
                sp.GetRequiredKeyedService<IIndexManager<TContract>>(key),
                sp.GetRequiredKeyedService<IDbContractConfigDto<TContract>>(key),
                sp.GetRequiredKeyedService<StoragePolicy>(key),
                sp.GetRequiredKeyedService<IEnvelopeLifecycle<TContract>>(key),
                sp.GetRequiredKeyedService<IEnvelopeRepository<TContract>>(key),
                options.StoreOptions.Writes.Acknowledgement == WriteAcknowledgement.AfterWrite
                    ? StorageDurabilityMode.Performance : StorageDurabilityMode.Durable, sp.ChangeFactory<TContract>(key));
        });
        services.TryAddKeyedSingleton<IEnvelopeMetadataRepository<TContract>>(databaseKey, (sp, key) =>
            (IEnvelopeMetadataRepository<TContract>)sp.GetRequiredKeyedService<IRepository<TContract>>(key));
        services.TryAddKeyedSingleton<IRecordBatchReader<TContract>>(databaseKey, (sp, key) =>
            (IRecordBatchReader<TContract>)sp.GetRequiredKeyedService<IRepository<TContract>>(key));
        services.TryAddKeyedSingleton<IRepositoryNotifications<TContract>>(databaseKey, (sp, key) =>
            (IRepositoryNotifications<TContract>)sp.GetRequiredKeyedService<IRepository<TContract>>(key));

        var aliasesBefore = services.ToHashSet();
        services.TryAddSingleton<IDbContractConfigDto<TContract>>(sp =>
            sp.GetRequiredKeyedService<IDbContractConfigDto<TContract>>(databaseKey));
        services.TryAddSingleton<StoragePolicy>(sp =>
            sp.GetRequiredKeyedService<StoragePolicy>(databaseKey));
        services.TryAddSingleton<AtlasCoreRepositoryOptions>(sp =>
            sp.GetRequiredKeyedService<AtlasCoreRepositoryOptions>(databaseKey));
        services.TryAddSingleton<IEnvelopeStorageIdentityFactory<TContract>>(sp =>
            sp.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<TContract>>(databaseKey));
        services.TryAddSingleton<IObjectSerializer<TContract>>(sp =>
            sp.GetRequiredKeyedService<IObjectSerializer<TContract>>(databaseKey));
        services.TryAddTransient<IObjectEnvelope<TContract>>(sp =>
            sp.GetRequiredKeyedService<IObjectEnvelope<TContract>>(databaseKey));
        services.TryAddSingleton<IEnvelopeLifecycle<TContract>>(sp =>
            sp.GetRequiredKeyedService<IEnvelopeLifecycle<TContract>>(databaseKey));
        services.TryAddSingleton<IEnvelopeRepository<TContract>>(sp =>
            sp.GetRequiredKeyedService<AtlasCoreRepositoryFacade<TContract>>(databaseKey));
        services.TryAddSingleton<IAtlasCoreRepositoryMaintenance<TContract>>(sp =>
            sp.GetRequiredKeyedService<IAtlasCoreRepositoryMaintenance<TContract>>(databaseKey));
        services.TryAddSingleton<ICompactionMaintenance<TContract>>(sp =>
            sp.GetRequiredKeyedService<ICompactionMaintenance<TContract>>(databaseKey));
        services.TryAddSingleton<IAtlasConcurrentRepositoryMaintenance<TContract>>(sp =>
            sp.GetRequiredKeyedService<IAtlasConcurrentRepositoryMaintenance<TContract>>(databaseKey));
        services.TryAddSingleton<IReaderAndWriter<TContract>>(sp =>
            sp.GetRequiredKeyedService<IReaderAndWriter<TContract>>(databaseKey));
        services.TryAddSingleton<IIndexManager<TContract>>(sp =>
            sp.GetRequiredKeyedService<IIndexManager<TContract>>(databaseKey));
        services.TryAddSingleton<IRepository<TContract>>(sp =>
            sp.GetRequiredKeyedService<IRepository<TContract>>(databaseKey));
        services.TryAddSingleton<IEnvelopeMetadataRepository<TContract>>(sp =>
            sp.GetRequiredKeyedService<IEnvelopeMetadataRepository<TContract>>(databaseKey));
        services.TryAddSingleton<IRecordBatchReader<TContract>>(sp =>
            sp.GetRequiredKeyedService<IRecordBatchReader<TContract>>(databaseKey));
        services.TryAddSingleton<IRepositoryNotifications<TContract>>(sp =>
            sp.GetRequiredKeyedService<IRepositoryNotifications<TContract>>(databaseKey));
        InterfaceDB.Repositories.RepositoryCompatibilityAlias.Record(services, typeof(TContract), databaseKey, aliasesBefore);
        return services;
    }

    public static IAtlasCoreRepositoryMaintenance<TContract> GetAtlasCoreMaintenance<TContract>(
        this IServiceProvider serviceProvider,
        string databaseKey)
        where TContract : class, IStoredContract<TContract>
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        return serviceProvider.GetRequiredKeyedService<IAtlasCoreRepositoryMaintenance<TContract>>(
            NormalizeDatabaseKey(databaseKey));
    }

    private static string ResolveDatabaseKey<TContract>(IDbContractConfigDto<TContract> config)
        where TContract : class, IStoredContract<TContract> =>
        NormalizeDatabaseKey(string.IsNullOrWhiteSpace(config.EnvelopeDICacheKey)
            ? config.ContractName
            : config.EnvelopeDICacheKey);

    private static string NormalizeDatabaseKey(string? databaseKey)
    {
        if (string.IsNullOrWhiteSpace(databaseKey))
        {
            throw new InvalidOperationException(
                "InterfaceDB requires EnvelopeDICacheKey or ContractName to define a database key.");
        }

        return databaseKey.Trim();
    }

    private sealed class AtlasCoreContractConfig<TContract>(IDbContractConfigDto<TContract> inner)
        : IDbContractConfigDto<TContract>
        where TContract : class, IStoredContract<TContract>
    {
        public string EnvelopeDICacheKey => inner.EnvelopeDICacheKey;
        public string ContractName => inner.ContractName;
        public string FileExtension => inner.FileExtension;
        public string? ImplementationsPath => inner.ImplementationsPath;
        public string? ContractPath => inner.ContractPath;
        public string? MigrationsPath => inner.MigrationsPath;
        public string? DataRoot => inner.DataRoot;
        public string? ActiveVersion => inner.ActiveVersion;
        public ContractRepositoryType RepositoryType => ContractRepositoryType.AtlasCore;
        public StorageObjectCardinality ObjectCardinality => inner.ObjectCardinality;
        public StoragePolicy? StoragePolicy => inner.StoragePolicy;
    }
}
