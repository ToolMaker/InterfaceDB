// Copyright (c) 2025-2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories
{
    using InterfaceDB.Contracts;
    using InterfaceDB.Contracts.Migrations;
    using InterfaceDB.Engine.Caching;
    using InterfaceDB.Engine.Indexes;
    using InterfaceDB.Engine.Revisions;
    using InterfaceDB.Engine.Storage;
    using InterfaceDB.Engine.Storage.Files;
    using InterfaceDB.Engine.Storage.Files.Contracts;
    using InterfaceDB.Repositories.Adapters.Files;
    using InterfaceDB.Repositories.Envelopes;
    using InterfaceDB.Repositories.Notifications;
    using InterfaceDB.Repositories.Relationships;
    using InterfaceDB.Security.Encryption;
    using InterfaceDB.Serialization;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.DependencyInjection.Extensions;

    public static partial class RepositoryServiceCollectionExtensions
    {
        public static IServiceCollection AddInterfaceDbEncryption(
            this IServiceCollection services,
            IEncryptor encryptor)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(encryptor);
            services.Replace(ServiceDescriptor.Singleton(encryptor));
            return services;
        }

        public static IServiceCollection AddInterfaceDbEncryption(
            this IServiceCollection services,
            string databaseName,
            IEncryptor encryptor)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(encryptor);
            ReplaceKeyedSingleton(services, ServiceDescriptor.KeyedSingleton(
                typeof(IEncryptor),
                NormalizeDatabaseKey(databaseName),
                encryptor));
            return services;
        }

        public static IServiceCollection AddInterfaceDbAesGcmEncryption(
            this IServiceCollection services,
            IKeyProvider keyProvider,
            AesGcmEncryptorOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(keyProvider);
            services.Replace(ServiceDescriptor.Singleton<IKeyProvider>(keyProvider));
            services.Replace(ServiceDescriptor.Singleton(options ?? new AesGcmEncryptorOptions()));
            services.Replace(ServiceDescriptor.Singleton<IEncryptor, AesGcmEncryptor>());
            return services;
        }

        public static IServiceCollection AddInterfaceDbAesGcmEncryption(
            this IServiceCollection services,
            string databaseName,
            IKeyProvider keyProvider,
            AesGcmEncryptorOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(keyProvider);

            var key = NormalizeDatabaseKey(databaseName);
            ReplaceKeyedSingleton(services, ServiceDescriptor.KeyedSingleton(
                typeof(IKeyProvider),
                key,
                keyProvider));
            ReplaceKeyedSingleton(services, ServiceDescriptor.KeyedSingleton(
                typeof(AesGcmEncryptorOptions),
                key,
                options ?? new AesGcmEncryptorOptions()));
            ReplaceKeyedSingleton(services, ServiceDescriptor.KeyedSingleton(
                typeof(IEncryptor), key, (sp, serviceKey) =>
                new AesGcmEncryptor(
                    sp.GetRequiredKeyedService<IKeyProvider>(serviceKey),
                    sp.GetRequiredKeyedService<AesGcmEncryptorOptions>(serviceKey))));
            return services;
        }

        public static IServiceCollection AddInterfaceDbWindowsCredentialEncryption(
            this IServiceCollection services,
            string databaseName,
            AesGcmEncryptorOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            var keyStore = new WindowsCredentialEncryptionKeyStore(databaseName);
            services.Replace(ServiceDescriptor.Singleton<IEncryptionKeyStore>(keyStore));
            return services.AddInterfaceDbAesGcmEncryption(keyStore, options);
        }

        public static IServiceCollection AddInterfaceDbWindowsCredentialEncryption(
            this IServiceCollection services,
            string registrationKey,
            string credentialDatabaseName,
            AesGcmEncryptorOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            var keyStore = new WindowsCredentialEncryptionKeyStore(credentialDatabaseName);
            ReplaceKeyedSingleton(services, ServiceDescriptor.KeyedSingleton(
                typeof(IEncryptionKeyStore),
                NormalizeDatabaseKey(registrationKey),
                keyStore));
            return services.AddInterfaceDbAesGcmEncryption(registrationKey, keyStore, options);
        }

        public static IServiceCollection AddRepository<TContract>(
            this IServiceCollection services,
            IDbContractConfigDto<TContract> contractConfig,
            MigrationStrategyType strategyType = MigrationStrategyType.None,
            StoragePolicy? storagePolicy = null,
            IEnvelopeStorageIdentityFactory<TContract>? storageIdentityFactory = null,
            StorageDurabilityMode? durabilityMode = null,
            StoredRuntimeTypeAllowlist<TContract>? runtimeTypeAllowlist = null)
            where TContract : class, IStoredContract<TContract>
        {
            ArgumentNullException.ThrowIfNull(contractConfig);
            return contractConfig.RepositoryType switch
            {
                ContractRepositoryType.Memory when strategyType != MigrationStrategyType.None =>
                    throw new NotSupportedException("Run contract migrations on the backing repository before loading memory."),
                ContractRepositoryType.Memory =>
                    services.AddMemoryRepository(contractConfig, storagePolicy: durabilityMode is null
                        ? storagePolicy
                        : RollbackPolicyRegistration.Select(contractConfig.StoragePolicy, storagePolicy) with { DurabilityMode = durabilityMode.Value },
                        storageIdentityFactory: storageIdentityFactory, runtimeTypeAllowlist: runtimeTypeAllowlist),
                ContractRepositoryType.None or ContractRepositoryType.FileSystem =>
                    services.AddFileRepository(
                        contractConfig,
                        strategyType,
                        storagePolicy,
                        storageIdentityFactory,
                        durabilityMode,
                        runtimeTypeAllowlist),
                _ => throw new InvalidOperationException(
                    $"Unsupported repository type '{contractConfig.RepositoryType}'.")
            };
        }

        public static IServiceCollection AddRepository<TContract>(
            this IServiceCollection services,
            IDbContractConfigDto<TContract> contractConfig,
            string databaseKey,
            MigrationStrategyType strategyType = MigrationStrategyType.None,
            StoragePolicy? storagePolicy = null,
            IEnvelopeStorageIdentityFactory<TContract>? storageIdentityFactory = null,
            StorageDurabilityMode? durabilityMode = null,
            StoredRuntimeTypeAllowlist<TContract>? runtimeTypeAllowlist = null)
            where TContract : class, IStoredContract<TContract>
        {
            ArgumentNullException.ThrowIfNull(contractConfig);
            return services.AddRepository(
                WithDatabaseKey(contractConfig, databaseKey),
                strategyType,
                storagePolicy,
                storageIdentityFactory,
                durabilityMode,
                runtimeTypeAllowlist);
        }

        public static IServiceCollection AddFileRepository<TContract>(
            this IServiceCollection services,
            IDbContractConfigDto<TContract> contractConfig,
            MigrationStrategyType strategyType = MigrationStrategyType.None,
            StoragePolicy? storagePolicy = null,
            IEnvelopeStorageIdentityFactory<TContract>? storageIdentityFactory = null,
            StorageDurabilityMode? durabilityMode = null,
            StoredRuntimeTypeAllowlist<TContract>? runtimeTypeAllowlist = null)
            where TContract : class, IStoredContract<TContract>
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(contractConfig);
            ValidateRepositoryType(contractConfig.RepositoryType, ContractRepositoryType.FileSystem);
            return AddFileRepositoryCore(
                services,
                contractConfig,
                strategyType,
                storagePolicy,
                storageIdentityFactory,
                durabilityMode,
                runtimeTypeAllowlist);
        }

        public static IServiceCollection AddFileRepository<TContract>(
            this IServiceCollection services,
            IDbContractConfigDto<TContract> contractConfig,
            string databaseKey,
            MigrationStrategyType strategyType = MigrationStrategyType.None,
            StoragePolicy? storagePolicy = null,
            IEnvelopeStorageIdentityFactory<TContract>? storageIdentityFactory = null,
            StorageDurabilityMode? durabilityMode = null,
            StoredRuntimeTypeAllowlist<TContract>? runtimeTypeAllowlist = null)
            where TContract : class, IStoredContract<TContract>
        {
            ArgumentNullException.ThrowIfNull(contractConfig);
            return services.AddFileRepository(
                WithDatabaseKey(contractConfig, databaseKey),
                strategyType,
                storagePolicy,
                storageIdentityFactory,
                durabilityMode,
                runtimeTypeAllowlist);
        }

        public static IRepository<TContract> GetInterfaceDbRepository<TContract>(
            this IServiceProvider serviceProvider,
            string databaseKey)
            where TContract : class, IStoredContract<TContract>
        {
            ArgumentNullException.ThrowIfNull(serviceProvider);
            return serviceProvider.GetRequiredKeyedService<IRepository<TContract>>(
                NormalizeDatabaseKey(databaseKey));
        }

        private static IServiceCollection AddFileRepositoryCore<TContract>(
            IServiceCollection services,
            IDbContractConfigDto<TContract> contractConfig,
            MigrationStrategyType strategyType,
            StoragePolicy? storagePolicy,
            IEnvelopeStorageIdentityFactory<TContract>? storageIdentityFactory,
            StorageDurabilityMode? durabilityMode,
            StoredRuntimeTypeAllowlist<TContract>? runtimeTypeAllowlist)
            where TContract : class, IStoredContract<TContract>
        {
            ValidateRepositoryType(contractConfig.RepositoryType, ContractRepositoryType.FileSystem);

            var databaseKey = ResolveDatabaseKey(contractConfig);
            var internalKey = new InternalDatabaseServiceKey(databaseKey, typeof(TContract));
            var configuredStoragePolicy = RollbackPolicyRegistration.Select(contractConfig.StoragePolicy, storagePolicy);
            RollbackPolicyRegistration.Validate(services, databaseKey, configuredStoragePolicy);
            var effectiveStoragePolicy = durabilityMode is null
                ? configuredStoragePolicy
                : configuredStoragePolicy with { DurabilityMode = durabilityMode.Value };
            effectiveStoragePolicy.Writes.Validate(effectiveStoragePolicy.DurabilityMode == StorageDurabilityMode.Durable
                || effectiveStoragePolicy.RollbackAnchor is not null);
            var effectiveRuntimeTypeAllowlist = runtimeTypeAllowlist
                ?? StoredRuntimeTypeAllowlist<TContract>.Default;
            var hasExistingFileRegistration = services.Any(descriptor =>
                descriptor.ServiceType == typeof(RegistrationMarker<TContract>)
                && descriptor.ImplementationInstance is RegistrationMarker<TContract> marker
                && marker.Configuration.RepositoryType is ContractRepositoryType.FileSystem or ContractRepositoryType.None);
            // Only an explicit application registration can provide the default file identity.
            // Aliases owned by a provider point at its own root and key rules.
            var defaultIdentity = services.LastOrDefault(descriptor => !descriptor.IsKeyedService
                && descriptor.ServiceType == typeof(IEnvelopeStorageIdentityFactory<TContract>));
            var hasUnkeyedCustomFactory = storageIdentityFactory is null
                && !hasExistingFileRegistration
                && defaultIdentity is not null
                && !services.Any(d => !d.IsKeyedService && d.ImplementationInstance is RepositoryCompatibilityAlias alias
                    && ReferenceEquals(alias.Descriptor, defaultIdentity));

            if (!TryAddRegistrationMarker(services, databaseKey, contractConfig))
            {
                return services;
            }

            services.AddCoreDefaults();
            // File index publication belongs to one contract registration. Only the built-in
            // writer and its owning envelope repository can bind this instance.
            services.TryAddKeyedSingleton<RelationshipPublication<TContract>>(internalKey, (sp, _) =>
                sp.GetKeyedService<PlacementCoordinator<TContract>>(databaseKey) is null ? new() :
                    throw new NotSupportedException("File repositories cannot own coordinated placements."));
            services.TryAddSingleton<IFileRecordReader>(FileRecordStorage.Instance);
            services.TryAddSingleton<IFileProposalWriter>(FileRecordStorage.Instance);
            services.TryAddSingleton<IEncryptor, EncryptionNone>();
            services.TryAddKeyedSingleton<IDbContractConfigDto<TContract>>(databaseKey, contractConfig);
            services.TryAddKeyedSingleton(databaseKey, (sp, id) => SerializerRegistration.WithCompression(sp, id, effectiveStoragePolicy));
            services.TryAddKeyedSingleton(databaseKey, effectiveRuntimeTypeAllowlist);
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
                    (sp, _) => hasUnkeyedCustomFactory
                        ? sp.GetRequiredService<IEnvelopeStorageIdentityFactory<TContract>>()
                        : new FlatFileNameFactory<TContract>(contractConfig));
            }
            services.TryAddKeyedSingleton<IEncryptor>(
                databaseKey,
                (sp, _) => sp.GetRequiredService<IEncryptor>());

            SerializerRegistration.Add<TContract>(services, databaseKey);
            services.TryAddKeyedSingleton<
                IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>>>(
                databaseKey,
                (_, _) => new ObjectEnvelopeDictionary<TContract>());
            var envelopeFactory = EnvelopeFactoryRegistration.Register<TContract>(
                services, databaseKey, () => new FileObjectEnvelope<TContract>(contractConfig)
                {
                    EnvelopeCacheKey = string.Empty,
                    VersionTag = contractConfig.ActiveVersion ?? "1.0.0"
                });
            services.TryAddKeyedSingleton<IEnvelopeLifecycle<TContract>>(databaseKey, (sp, key) =>
                new EnvelopeLifecycle<TContract>(
                    envelopeFactory(sp),
                    sp.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<TContract>>(key),
                    sp.GetRequiredKeyedService<IEncryptor>(key),
                    physicalKey => StorageEncryptionContext.Create(contractConfig, "file", physicalKey),
                    SerializerRegistration.FieldsFor<TContract>(sp, key), sp.GetRequiredKeyedService<StoragePolicy>(key).StringCompression));

            // File-provider write locking. Future providers should register their own IStorageWriteLock
            // implementation from their provider-specific registration path.
            services.TryAddKeyedSingleton<IStorageWriteLock>(
                internalKey,
                (sp, _) => new SidecarFileWriteLock<TContract>(
                    sp.GetRequiredKeyedService<StoragePolicy>(databaseKey)));
            services.TryAddSingleton<IFilePublication>(sp => sp.GetService<IDurableFileSystem>() is { } files
                ? new PlatformFilePublication(files) : PlatformFilePublication.Instance);
            services.TryAddKeyedSingleton<IFilePublication>(databaseKey, (sp, key) =>
                sp.GetKeyedService<IDurableFileSystem>(key) is { } files
                    ? new PlatformFilePublication(files) : sp.GetRequiredService<IFilePublication>());
            services.TryAddSingleton<IFileLeaseValidation>(PlatformFileLeaseValidation.Instance);
            services.TryAddSingleton<IReadyFileDirectory>(ReadyFileDirectory.Instance);
            services.TryAddKeyedSingleton<IFileWriteCoordinator>(internalKey, (sp, _) =>
                new CoalescingFileWriteCoordinator<TContract>(
                    sp.GetRequiredKeyedService<IStorageWriteLock>(internalKey),
                    contractConfig,
                    RollbackPolicyRegistration.Resolve(sp, databaseKey, effectiveStoragePolicy),
                    sp.GetRequiredKeyedService<IFilePublication>(databaseKey), sp.GetRequiredService<IFileLeaseValidation>(),
                    sp.GetRequiredService<IReadyFileDirectory>()));
            services.TryAddKeyedSingleton<IEncryptionKeyMigration<TContract>>(databaseKey, (sp, key) =>
                new FileKeyMigration<TContract>(contractConfig,
                    sp.GetRequiredKeyedService<IObjectSerializer<TContract>>(key),
                    sp.GetRequiredKeyedService<IFileWriteCoordinator>(internalKey),
                    sp.GetRequiredKeyedService<StoragePolicy>(key)));
            services.TryAddKeyedSingleton<IEncryptionRotationOperation<TContract>>(
                databaseKey,
                (sp, key) => new FileSystemEncryptionRotationOperation<TContract>(
                    contractConfig,
                    sp.GetRequiredKeyedService<IEncryptor>(key),
                    sp.GetRequiredKeyedService<IFileWriteCoordinator>(internalKey),
                    sp.GetRequiredKeyedService<StoragePolicy>(key)));
            services.TryAddKeyedSingleton<IEnvelopeStorageChangeSource<TContract>>(
                databaseKey,
                (sp, _) => new FileEnvelopeStorageChangeSource<TContract>(
                    contractConfig,
                    sp.GetRequiredKeyedService<StoragePolicy>(databaseKey),
                    sp.GetRequiredKeyedService<IFilePublication>(databaseKey)));
            services.TryAddKeyedSingleton<IEnvelopeStorageChangeHandler<TContract>>(
                databaseKey,
                (sp, key) => new FileEnvelopeStorageChangeHandler<TContract>(
                    contractConfig,
                    sp.GetRequiredKeyedService<StoragePolicy>(key),
                    sp.GetRequiredKeyedService<IObjectSerializer<TContract>>(key),
                    sp.GetRequiredKeyedService<IEnvelopeLifecycle<TContract>>(key),
                    sp.GetRequiredKeyedService<
                        IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>>>(key),
                    sp.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<TContract>>(key),
                    sp.GetRequiredKeyedService<IFileWriteCoordinator>(internalKey))
                {
                    CacheCopies = SerializerRegistration.CacheCopies<TContract>(sp, key)
                });
            // One built-in pair per database. Repositories, migration and low-level callers
            // must agree on the writer's gates, retained edits and revision coordinator.
            services.TryAddKeyedSingleton<IObjectReader<TContract>>(databaseKey, (sp, key) =>
                new FileObjectReader<TContract>(
                    sp.GetRequiredKeyedService<IObjectSerializer<TContract>>(key),
                    sp.GetRequiredKeyedService<IEnvelopeLifecycle<TContract>>(key),
                    sp.GetRequiredKeyedService<
                        IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>>>(key),
                    contractConfig,
                    sp.GetRequiredKeyedService<StoragePolicy>(key),
                    sp.GetRequiredKeyedService<IFileWriteCoordinator>(internalKey),
                    sp.GetRequiredKeyedService<IEnvelopeStorageChangeSource<TContract>>(key))
                {
                    CacheCopies = SerializerRegistration.CacheCopies<TContract>(sp, key),
                    RecordReader = sp.GetKeyedService<IFileRecordReader>(key) ?? sp.GetRequiredService<IFileRecordReader>()
                });
            services.TryAddKeyedSingleton<IObjectWriter<TContract>>(databaseKey, (sp, key) =>
                new FileObjectWriter<TContract>(
                    sp.GetRequiredKeyedService<IObjectSerializer<TContract>>(key),
                    sp.GetRequiredKeyedService<IEnvelopeLifecycle<TContract>>(key),
                    contractConfig,
                    sp.GetRequiredKeyedService<StoragePolicy>(key),
                    sp.GetRequiredKeyedService<
                        IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>>>(key),
                    sp.GetRequiredKeyedService<IFileWriteCoordinator>(internalKey),
                    sp.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<TContract>>(key),
                    sp.GetKeyedService<IWriteConflictStrategy<TContract>>(key) ?? sp.GetService<IWriteConflictStrategy<TContract>>())
                {
                    CacheCopies = SerializerRegistration.CacheCopies<TContract>(sp, key),
                    RecordReader = sp.GetKeyedService<IFileRecordReader>(key) ?? sp.GetRequiredService<IFileRecordReader>(),
                    IndexPublication = SearchIndexDiscovery.Discover(typeof(TContract)).Count == 0
                        ? null : sp.GetRequiredKeyedService<RelationshipPublication<TContract>>(internalKey),
                    ProposalFileSystem = sp.GetRequiredKeyedService<IFilePublication>(databaseKey).FileSystem,
                    ProposalWriter = sp.GetKeyedService<IFileProposalWriter>(key) ?? sp.GetRequiredService<IFileProposalWriter>()
                });
            var readerLifetime = FileServiceLifetime<IObjectReader<TContract>>(services, databaseKey);
            var writerLifetime = FileServiceLifetime<IObjectWriter<TContract>>(services, databaseKey);
            var pairLifetime = readerLifetime == writerLifetime ? readerLifetime : ServiceLifetime.Transient;
            services.TryAdd(new ServiceDescriptor(typeof(IReaderAndWriter<TContract>), databaseKey, (sp, key) =>
                new ObjectReaderAndWriter<TContract>(
                    sp.GetRequiredKeyedService<IObjectReader<TContract>>(key),
                    sp.GetRequiredKeyedService<IObjectWriter<TContract>>(key)), pairLifetime));

            if (strategyType != MigrationStrategyType.None)
            {
                services.TryAddKeyedSingleton<IMigrationStrategy<TContract>>(databaseKey, (sp, key) =>
                {
                    var migrations = sp.GetServices<IMigration>()
                        .Where(migration => typeof(TContract).IsAssignableFrom(migration.GetType()))
                        .ToList();
                    return strategyType switch
                    {
                        MigrationStrategyType.Lazy => new FileSystemLazyMigrationStrategy<TContract>(
                            contractConfig,
                            sp.GetRequiredKeyedService<IObjectSerializer<TContract>>(key),
                            sp.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<TContract>>(key),
                            migrations,
                            sp.GetRequiredKeyedService<IEncryptor>(key),
                            sp.GetRequiredKeyedService<IFileWriteCoordinator>(internalKey),
                            sp.GetRequiredKeyedService<StoragePolicy>(key),
                            sp.GetRequiredKeyedService<IObjectReader<TContract>>(key),
                            sp.GetRequiredKeyedService<IObjectWriter<TContract>>(key)),
                        MigrationStrategyType.EagerStrict or MigrationStrategyType.EagerTolerant =>
                            new FileSystemEagerMigrationStrategy<TContract>(
                                contractConfig,
                                sp.GetRequiredKeyedService<IObjectSerializer<TContract>>(key),
                                migrations,
                                strategyType,
                                sp.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<TContract>>(key),
                                sp.GetRequiredKeyedService<IEncryptor>(key),
                                sp.GetRequiredKeyedService<IFileWriteCoordinator>(internalKey),
                                sp.GetRequiredKeyedService<StoragePolicy>(key),
                                sp.GetRequiredKeyedService<IObjectReader<TContract>>(key),
                                sp.GetRequiredKeyedService<IObjectWriter<TContract>>(key)),
                        _ => throw new InvalidOperationException(
                            $"Unsupported migration strategy '{strategyType}'.")
                    };
                });
            }

            services.TryAddKeyedSingleton<IEnvelopeRepository<TContract>>(databaseKey, (sp, key) =>
                new FileEnvelopeRepository<TContract>(
                    contractConfig,
                    sp.GetRequiredKeyedService<IReaderAndWriter<TContract>>(key),
                    sp.GetRequiredKeyedService<
                        IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>>>(key),
                    sp.GetRequiredKeyedService<IFileWriteCoordinator>(internalKey),
                    sp.GetRequiredKeyedService<StoragePolicy>(key),
                    envelopeFactory(sp),
                    sp.GetKeyedService<IMigrationStrategy<TContract>>(key),
                    sp.GetRequiredKeyedService<IEnvelopeStorageChangeSource<TContract>>(key),
                    sp.GetRequiredKeyedService<IEnvelopeStorageChangeHandler<TContract>>(key),
                    sp.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<TContract>>(key),
                    sp.GetRequiredKeyedService<IFilePublication>(databaseKey)));
            services.TryAddKeyedSingleton<FileEnvelopeRepositoryFacade<TContract>>(databaseKey, (sp, key) =>
                new FileEnvelopeRepositoryFacade<TContract>(
                    sp.GetRequiredKeyedService<IEnvelopeRepository<TContract>>(key)));
            services.TryAddKeyedSingleton<IIndexManager<TContract>>(databaseKey, (sp, key) =>
                SearchIndexDiscovery.Discover(typeof(TContract)).Count == 0
                    ? new PassthroughIndexManager<TContract>(
                        sp.GetRequiredKeyedService<IEnvelopeRepository<TContract>>(key), null, sp.IndexFactory(key))
                    : new SearchIndexManager<TContract>(
                        sp.GetRequiredKeyedService<IEnvelopeRepository<TContract>>(key),
                        sp.GetRequiredKeyedService<StoragePolicy>(key),
                        sp.GetRequiredKeyedService<RelationshipPublication<TContract>>(internalKey), sp.IndexFactory(key)));
            services.TryAddKeyedSingleton<IRepository<TContract>>(databaseKey, (sp, key) =>
            {
                sp.GetService<RelationshipBindings>()?.ValidateSource(typeof(TContract));
                return new InterfaceRepositoryDb<TContract>(
                    sp.GetRequiredKeyedService<IIndexManager<TContract>>(key),
                    sp.GetRequiredKeyedService<IDbContractConfigDto<TContract>>(key),
                    sp.GetRequiredKeyedService<StoragePolicy>(key),
                    sp.GetRequiredKeyedService<IEnvelopeLifecycle<TContract>>(key),
                    sp.GetRequiredKeyedService<IEnvelopeRepository<TContract>>(key),
                    sp.GetRequiredKeyedService<StoragePolicy>(key).DurabilityMode, sp.ChangeFactory<TContract>(key));
            });
            services.TryAddKeyedSingleton<IEnvelopeMetadataRepository<TContract>>(databaseKey, (sp, key) =>
                (IEnvelopeMetadataRepository<TContract>)sp.GetRequiredKeyedService<IRepository<TContract>>(key));
            services.TryAddKeyedSingleton<IRecordBatchReader<TContract>>(databaseKey, (sp, key) =>
                (IRecordBatchReader<TContract>)sp.GetRequiredKeyedService<IRepository<TContract>>(key));
            services.TryAddKeyedSingleton<IRepositoryNotifications<TContract>>(databaseKey, (sp, key) =>
                (IRepositoryNotifications<TContract>)sp.GetRequiredKeyedService<IRepository<TContract>>(key));

            AddUnkeyedCompatibilityAliases<TContract>(
                services,
                databaseKey,
                internalKey,
                hasUnkeyedCustomFactory,
                strategyType != MigrationStrategyType.None);
            return services;
        }

        private static ServiceLifetime FileServiceLifetime<TService>(IServiceCollection services, string databaseKey)
            => services.Last(d => d.IsKeyedService && d.ServiceType == typeof(TService)
                && Equals(d.ServiceKey, databaseKey)).Lifetime;

        private static void AddUnkeyedCompatibilityAliases<TContract>(
            IServiceCollection services,
            string databaseKey,
            object internalKey,
            bool hasUnkeyedCustomFactory,
            bool hasMigrationStrategy)
            where TContract : class, IStoredContract<TContract>
        {
            var aliasesBefore = services.ToHashSet();
            services.TryAddSingleton<IDbContractConfigDto<TContract>>(sp =>
                sp.GetRequiredKeyedService<IDbContractConfigDto<TContract>>(databaseKey));
            if (!hasUnkeyedCustomFactory)
            {
                services.TryAddSingleton<IEnvelopeStorageIdentityFactory<TContract>>(sp =>
                    sp.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<TContract>>(databaseKey));
            }

            services.TryAddSingleton<StoragePolicy>(sp =>
                sp.GetRequiredKeyedService<StoragePolicy>(databaseKey));
            services.TryAddSingleton<StoredRuntimeTypeAllowlist<TContract>>(sp =>
                sp.GetRequiredKeyedService<StoredRuntimeTypeAllowlist<TContract>>(databaseKey));
            SerializerRegistration.AddDefaultAlias<TContract>(services, databaseKey);
            services.TryAddSingleton<IObjectSerializer<TContract>>(sp =>
                sp.GetRequiredKeyedService<IObjectSerializer<TContract>>(databaseKey));
            services.TryAddSingleton<
                IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>>>(sp =>
                sp.GetRequiredKeyedService<
                    IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>>>(databaseKey));
            services.TryAddTransient<IObjectEnvelope<TContract>>(sp =>
                sp.GetRequiredKeyedService<IObjectEnvelope<TContract>>(databaseKey));
            services.TryAddSingleton<IEnvelopeLifecycle<TContract>>(sp =>
                sp.GetRequiredKeyedService<IEnvelopeLifecycle<TContract>>(databaseKey));
            services.TryAddSingleton<IStorageWriteLock>(sp =>
                sp.GetRequiredKeyedService<IStorageWriteLock>(internalKey));
            services.TryAddSingleton<IFileWriteCoordinator>(sp =>
                sp.GetRequiredKeyedService<IFileWriteCoordinator>(internalKey));
            services.TryAddSingleton<IEncryptionRotationOperation<TContract>>(sp =>
                sp.GetRequiredKeyedService<IEncryptionRotationOperation<TContract>>(databaseKey));
            services.TryAddSingleton<IEnvelopeStorageChangeSource<TContract>>(sp =>
                sp.GetRequiredKeyedService<IEnvelopeStorageChangeSource<TContract>>(databaseKey));
            services.TryAddSingleton<IEnvelopeStorageChangeHandler<TContract>>(sp =>
                sp.GetRequiredKeyedService<IEnvelopeStorageChangeHandler<TContract>>(databaseKey));
            // Mirror application-provided lifetimes instead of promoting a custom reader or writer.
            void AliasFileService<TService>() where TService : class =>
                services.TryAdd(new ServiceDescriptor(typeof(TService),
                    sp => sp.GetRequiredKeyedService<TService>(databaseKey),
                    FileServiceLifetime<TService>(services, databaseKey)));
            AliasFileService<IObjectReader<TContract>>();
            AliasFileService<IObjectWriter<TContract>>();
            AliasFileService<IReaderAndWriter<TContract>>();
            if (hasMigrationStrategy)
            {
                services.TryAddSingleton<IMigrationStrategy<TContract>>(sp =>
                    sp.GetRequiredKeyedService<IMigrationStrategy<TContract>>(databaseKey));
            }
            services.TryAddSingleton<IEnvelopeRepository<TContract>>(sp =>
                sp.GetRequiredKeyedService<FileEnvelopeRepositoryFacade<TContract>>(databaseKey));
            services.TryAddSingleton<IIndexManager<TContract>>(sp =>
                sp.GetRequiredKeyedService<IIndexManager<TContract>>(databaseKey));
            services.TryAddSingleton<IRepository<TContract>>(sp =>
                sp.GetRequiredKeyedService<IRepository<TContract>>(databaseKey));
            services.TryAddSingleton<IRepositoryNotifications<TContract>>(sp =>
                (IRepositoryNotifications<TContract>)sp.GetRequiredService<IRepository<TContract>>());
            services.TryAddSingleton<IEnvelopeMetadataRepository<TContract>>(sp =>
                sp.GetRequiredKeyedService<IEnvelopeMetadataRepository<TContract>>(databaseKey));
            services.TryAddSingleton<IRecordBatchReader<TContract>>(sp =>
                sp.GetRequiredKeyedService<IRecordBatchReader<TContract>>(databaseKey));
            RepositoryCompatibilityAlias.Record(services, typeof(TContract), databaseKey, aliasesBefore);
        }

        private static bool TryAddRegistrationMarker<TContract>(
            IServiceCollection services,
            string databaseKey,
            IDbContractConfigDto<TContract> contractConfig)
            where TContract : class, IStoredContract<TContract>
        {
            var existing = services
                .Where(descriptor =>
                    descriptor.ServiceType == typeof(RegistrationMarker<TContract>)
                    && descriptor.ImplementationInstance is RegistrationMarker<TContract>)
                .Select(descriptor => (RegistrationMarker<TContract>)descriptor.ImplementationInstance!)
                .FirstOrDefault(marker =>
                    string.Equals(marker.DatabaseKey, databaseKey, StringComparison.OrdinalIgnoreCase));

            if (existing is null)
            {
                RelationshipRegistration.AddStore<TContract>(services, databaseKey);
                services.AddSingleton(new RegistrationMarker<TContract>(databaseKey, contractConfig));
                return true;
            }

            if (ReferenceEquals(existing.Configuration, contractConfig))
            {
                return false;
            }

            throw new InvalidOperationException(
                $"InterfaceDB database '{databaseKey}' for contract '{typeof(TContract).FullName}' " +
                "is already registered with a different configuration instance.");
        }

        private static string ResolveDatabaseKey<TContract>(
            IDbContractConfigDto<TContract> contractConfig)
            where TContract : class, IStoredContract<TContract>
        {
            var candidate = string.IsNullOrWhiteSpace(contractConfig.EnvelopeDICacheKey)
                ? contractConfig.ContractName
                : contractConfig.EnvelopeDICacheKey;
            return NormalizeDatabaseKey(candidate);
        }

        private static string NormalizeDatabaseKey(string? databaseName)
        {
            if (string.IsNullOrWhiteSpace(databaseName))
            {
                throw new InvalidOperationException(
                    "InterfaceDB requires EnvelopeDICacheKey or ContractName to define a database registration key.");
            }

            return databaseName.Trim();
        }

        private static void ReplaceKeyedSingleton(
            IServiceCollection services,
            ServiceDescriptor replacement)
        {
            for (var index = services.Count - 1; index >= 0; index--)
            {
                var descriptor = services[index];
                if (descriptor.IsKeyedService
                    && descriptor.ServiceType == replacement.ServiceType
                    && Equals(descriptor.ServiceKey, replacement.ServiceKey))
                {
                    services.RemoveAt(index);
                }
            }

            services.Add(replacement);
        }

        private static IDbContractConfigDto<TContract> WithDatabaseKey<TContract>(
            IDbContractConfigDto<TContract> contractConfig,
            string databaseKey)
            where TContract : class, IStoredContract<TContract>
            => new DatabaseKeyContractConfig<TContract>(
                contractConfig,
                NormalizeDatabaseKey(databaseKey));

        private static void ValidateRepositoryType(
            ContractRepositoryType configuredType,
            ContractRepositoryType expectedType)
        {
            if (configuredType == ContractRepositoryType.None || configuredType == expectedType)
            {
                return;
            }

            throw new InvalidOperationException(
                $"Repository config declares '{configuredType}', but this registration expects '{expectedType}'.");
        }

        private sealed record RegistrationMarker<TContract>(
            string DatabaseKey,
            IDbContractConfigDto<TContract> Configuration)
            where TContract : class, IStoredContract<TContract>;

        private sealed record InternalDatabaseServiceKey(string DatabaseKey, Type ContractType);

        private sealed class DatabaseKeyContractConfig<TContract> : IDbContractConfigDto<TContract>
            where TContract : class, IStoredContract<TContract>
        {
            private readonly IDbContractConfigDto<TContract> _inner;

            public DatabaseKeyContractConfig(
                IDbContractConfigDto<TContract> inner,
                string databaseKey)
            {
                _inner = inner ?? throw new ArgumentNullException(nameof(inner));
                EnvelopeDICacheKey = databaseKey;
            }

            public string EnvelopeDICacheKey { get; }

            public string ContractName => _inner.ContractName;

            public string FileExtension => _inner.FileExtension;

            public string? ImplementationsPath => _inner.ImplementationsPath;

            public string? ContractPath => _inner.ContractPath;

            public string? MigrationsPath => _inner.MigrationsPath;

            public string? DataRoot => _inner.DataRoot;

            public string? ActiveVersion => _inner.ActiveVersion;

            public ContractRepositoryType RepositoryType => _inner.RepositoryType;

            public StorageObjectCardinality ObjectCardinality => _inner.ObjectCardinality;

            public StoragePolicy? StoragePolicy => _inner.StoragePolicy;
        }

    }
}
