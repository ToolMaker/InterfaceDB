// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Contracts.Migrations;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Repositories.Synchronization;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Networking.Tcp.Managed;

/// <summary>Composes registered repository providers using settings selected by the version authority.</summary>
public static partial class LocalRemoteRepositoryFactory
{
    /// <summary>Server-selected provider, read mode and baseline. Models and providers are trusted DI services shipped with the client.</summary>
    public static LocalRemoteRepository<T> CreateFromServer<T>(TcpManagedSetupAuthority authority,
        IEnumerable<ManagedRepositoryModel<T>> deployedVersions, IEnumerable<IManagedLocalRepositoryProvider<T>> localProviders,
        string accountDirectory, string accountScope, IResilientEntityMapper<T> mapper,
        IEnumerable<IMigration>? migrations = null, TimeSpan? retryDelay = null,
        Func<CancellationToken, ValueTask>? validateAccessAsync = null, IDatabaseTelemetry? telemetry = null) where T : class, IStoredContract<T>
    {
        var models = deployedVersions.Select(model => model with { Manifest = ManagedSetupProtocol.ClientManifest(model.Manifest) }).ToArray();
        var declaration = StorageAccessPolicy.Find<T>();
        if (declaration is not null) authority.RequireAccess(declaration);
        var parent = Path.GetFullPath(accountDirectory);
        // Never open an older opaque cache or its pending writes as a projected dataset.
        var records = models.Any(model => model.RecordProjection is not null);
        if (records) parent = Path.Combine(parent, "synchronized-records-v1");
        var root = new ManagedCacheLocation(parent, records || declaration is not null || authority.UsesProvider
            ? () => authority.ApprovedCacheKey(accountScope)
            : () => ManagedSetupProtocol.Hash(authority.Scope + "|" + accountScope));
        return CreateCore(models, localProviders, new TcpManagedRemoteRepositoryProvider<T>(model => new()
        {
            Tuning = model.TcpTuning, ChangeTrackers = model.ChangeTrackers,
            Embeddings = model.Embeddings, EmbeddingResolver = model.EmbeddingResolver, Ranker = model.Ranker, VectorIndexes = model.VectorIndexes,
            Connection = authority.DataConnection(model.Manifest), Contract = model.Contract, RuntimeTypes = model.RuntimeTypes,
            // In record mode the local store may use its own encryption. Only the server opens remote envelopes.
            Encryptor = model.RecordProjection is null ? model.Encryptor : new EncryptionNone(),
            Serializer = model.RecordProjection is null ? model.Serializer : null,
            SerializerEnvelopeFormat = model.StorageEnvelopeFormat ?? model.Manifest.EnvelopeFormat,
            RecordProjection = model.RecordProjection, RecordSync = model.RecordSync,
            StoragePolicy = model.StoragePolicy, ScopedKeys = model.RecordProjection is null ? model.ScopedKeys : null,
            ValidateApprovedAccountAsync = token => authority.ValidateAccessAsync(false, token)
        }), authority, authority, root, accountScope, mapper, migrations, validateAccessAsync, retryDelay, null, telemetry);
    }

    public static LocalRemoteRepository<T> Create<T>(IEnumerable<ManagedRepositoryModel<T>> deployedVersions,
        IEnumerable<IManagedLocalRepositoryProvider<T>> localProviders, IManagedRemoteRepositoryProvider<T> remoteProvider,
        IRepositoryVersionAuthority authority, IManagedRepositorySettings settings,
        string accountDirectory, string accountScope, IResilientEntityMapper<T> mapper,
        IEnumerable<IMigration>? migrations = null, Func<CancellationToken, ValueTask>? validateAccessAsync = null,
        TimeSpan? retryDelay = null, Func<Exception, bool>? isUnavailable = null, IDatabaseTelemetry? telemetry = null)
        where T : class, IStoredContract<T>
    {
        var models = deployedVersions.ToArray();
        // The original entry point has no signed setup. Ask the trusted remote adapter for
        // its version-independent partition before looking for a local version receipt.
        var location = new ManagedCacheLocation(accountDirectory)
        {
            ResolvePartitionAsync = StorageAccessPolicy.Find<T>() is null ? null : async token =>
            {
                await using var peer = await remoteProvider.OpenAsync(models[0], token).ConfigureAwait(false);
                return await ManagedCacheLocation.PartitionAsync(peer.Repository, token).ConfigureAwait(false);
            }
        };
        return CreateCore(models, localProviders, remoteProvider, authority, settings, location, accountScope,
            mapper, migrations, validateAccessAsync, retryDelay, isUnavailable, telemetry);
    }

    internal static LocalRemoteRepository<T> CreateCore<T>(IEnumerable<ManagedRepositoryModel<T>> deployedVersions,
        IEnumerable<IManagedLocalRepositoryProvider<T>> localProviders, IManagedRemoteRepositoryProvider<T> remoteProvider,
        IRepositoryVersionAuthority authority, IManagedRepositorySettings settings,
        ManagedCacheLocation location, string accountScope, IResilientEntityMapper<T> mapper,
        IEnumerable<IMigration>? migrations, Func<CancellationToken, ValueTask>? validateAccessAsync,
        TimeSpan? retryDelay, Func<Exception, bool>? isUnavailable, IDatabaseTelemetry? telemetry)
        where T : class, IStoredContract<T>
    {
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(settings);
        var models = deployedVersions.ToArray();
        if (models.Length == 0) throw new ArgumentException("Supply the deployed contract versions.", nameof(deployedVersions));
        if (models.Any(item => item.RecordProjection is not null) && models.Any(item => item.RecordSync is null))
            throw new ArgumentException("Use synchronized record access for every deployed version.", nameof(deployedVersions));
        if (models.Any(item => item.ScopedKeys is not null))
        {
            _ = StorageAccessPolicy.For<T>();
            if (models.Any(item => item.ScopedKeys is null))
                throw new ArgumentException("Configure scoped encryption for every deployed version to avoid a downgrade.", nameof(deployedVersions));
        }
        foreach (var model in models)
        {
            model.Manifest.Validate();
            if (model.RecordProjection is not null)
            {
                if (model.ScopedKeys is not null && (model.Serializer is IContextualObjectSerializer<T> || model.Encryptor is not { IsPassthrough: true }))
                    throw new ArgumentException("Use a plain cache serializer with scoped device keys.", nameof(deployedVersions));
                if (model.ScopedKeys is null && (model.Serializer is IContextualObjectSerializer<T> || model.Encryptor is not { IsPassthrough: true }
                    || TcpRepositoryOptions<T>.RequiresEncryptedCache)
                    && (model.Serializer is not IContextualObjectSerializer<T> { Encryptor: IContextualEncryptor } contextual
                        || !ReferenceEquals(model.Encryptor, contextual.Encryptor)))
                    throw new ArgumentException("Supply matching contextual encryption or scoped device keys for this cache.", nameof(deployedVersions));
            }
            // These values become local directory names only after comparison with deployed code.
            if (!Version.TryParse(model.Manifest.ContractVersion, out _) || model.Manifest.ContractVersion != model.Contract.ActiveVersion)
                throw new ArgumentException("The model must declare the same valid version as its contract.");
        }
        var providers = localProviders.ToDictionary(provider => provider.Id, StringComparer.Ordinal);
        var steps = migrations?.ToArray() ?? [];
        var retry = retryDelay ?? TimeSpan.FromSeconds(5);
        var unavailable = isUnavailable ?? TcpRepositoryAvailability.IsUnavailable;
        IManagedLocalRepositoryProvider<T> SelectedProvider() => providers.TryGetValue(settings.LocalProviderId, out var provider)
            ? provider : throw new InvalidOperationException("The approved client setup requires a provider not installed in this application.");
        static async ValueTask<ManagedRepositoryModel<T>> BindAsync(ManagedRepositoryModel<T> model,
            IRepository<T> remote, CancellationToken token)
        {
            if (model.ScopedKeys is null) return model;
            if (remote is not IApprovedRepositoryEncryption<T> approved)
                throw new NotSupportedException("Scoped encryption requires an approved remote encryption binding.");
            var binding = await approved.GetEncryptionAsync(token).ConfigureAwait(false);
            if (binding?.Encryptor is not IContextualEncryptor encryptor)
                throw new InvalidOperationException("The approved serializer must encrypt the cache with authenticated storage contexts.");
            return model with { Encryptor = encryptor, Serializer = binding, ScopedKeys = null };
        }
        IServiceCollection CacheServices(ManagedRepositoryModel<T> model, IManagedLocalRepositoryProvider<T> provider)
        {
            if (model.ScopedKeys is not null) throw new InvalidOperationException("The cache encryption scope has not been resolved.");
            var services = new ServiceCollection();
            foreach (var step in steps) services.AddSingleton<IMigration>(step);
            services.AddKeyedSingleton<IObjectSerializer<T>>(ManagedProviderContext<T>.ServiceKey, model.Serializer);
            if (model.Embeddings is { } embeddings) services.AddSingleton(embeddings);
            if (model.EmbeddingResolver is { } resolver) services.AddSingleton(resolver);
            if (model.Ranker is { } ranker) services.AddSingleton(ranker);
            if (model.VectorIndexes is { } vectors) services.AddSingleton(vectors);
            if (model.ChangeTrackers is { } trackers) services.AddSingleton(trackers);
            provider.Register(services, new(model, location.Root));
            return services;
        }
        async ValueTask Validate(CancellationToken token)
        {
            await authority.ValidateAccessAsync(false, token).ConfigureAwait(false);
            if (validateAccessAsync is not null) await validateAccessAsync(token).ConfigureAwait(false);
        }
        var plans = models.Select(model => new RepositoryVersionPlan<T>(model.Manifest,
            async (context, token) =>
            {
                await Validate(token).ConfigureAwait(false);
                var provider = SelectedProvider();
                if (context.PreviousVersion is not { } previous) return;
                var prior = models.Single(item => item.Manifest.ContractVersion == previous);
                await using var oldRemote = await remoteProvider.OpenAsync(prior, token).ConfigureAwait(false);
                await using var newRemote = await remoteProvider.OpenAsync(model, token).ConfigureAwait(false);
                await location.VerifyAsync(oldRemote.Repository, token).ConfigureAwait(false);
                await location.VerifyAsync(newRemote.Repository, token).ConfigureAwait(false);
                if (oldRemote.Repository is not IRepositoryCacheIdentity oldIdentity || newRemote.Repository is not IRepositoryCacheIdentity newIdentity)
                    throw new NotSupportedException("Managed remote providers must identify their account and dataset for cache migration.");
                var oldModel = await BindAsync(prior, oldRemote.Repository, token).ConfigureAwait(false);
                var newModel = await BindAsync(model, newRemote.Repository, token).ConfigureAwait(false);
                var root = location.Root;
                var targetPath = Path.GetFullPath(provider.GetVersionDirectory(new(newModel, root)));
                if (!targetPath.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("A managed provider must keep its version directories beneath its cache root.");
                // Never reuse a partial migration: the old generation may have accepted new offline writes.
                if (Directory.Exists(targetPath)) Directory.Move(targetPath, targetPath + ".unactivated-" + Guid.NewGuid().ToString("N"));
                await using var target = CacheServices(newModel, provider).BuildServiceProvider();
                await provider.MigrateAsync(new(oldModel, root), new(newModel, root), target, token).ConfigureAwait(false);
                await RepositoryCacheMigration.RebindAsync(
                    (IEnvelopeMetadataRepository<T>)target.GetRequiredKeyedService<IRepository<T>>(ManagedProviderContext<T>.ServiceKey),
                    accountScope, await oldIdentity.GetCacheIdentityAsync(token).ConfigureAwait(false),
                    await newIdentity.GetCacheIdentityAsync(token).ConfigureAwait(false), mapper, token: token).ConfigureAwait(false);
            },
            async token =>
            {
                await Validate(token).ConfigureAwait(false);
                var remote = await remoteProvider.OpenAsync(model, token).ConfigureAwait(false);
                ServiceProvider? provider = null;
                try
                {
                    await location.VerifyAsync(remote.Repository, token).ConfigureAwait(false);
                    const string remoteKey = "managed-remote";
                    const string composedKey = "managed-composition";
                    var services = CacheServices(await BindAsync(model, remote.Repository, token).ConfigureAwait(false), SelectedProvider());
                    // Borrow the approved remote instance. Its lease owns its lifetime.
                    // The local provider and coordinator belong to this version's DI scope.
                    services.AddKeyedSingleton<IRepository<T>>(remoteKey, remote.Repository);
                    services.AddLocalRemoteRepository(composedKey, ManagedProviderContext<T>.ServiceKey, remoteKey,
                        mapper, new ResilientRepositoryOptions<T>
                        {
                            DatasetId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(authority.Scope))),
                            Telemetry = telemetry ?? model.StoragePolicy.Telemetry,
                            CacheScope = accountScope, ReadPreference = settings.ReadPreference,
                            EnableBackgroundSynchronization = true, BackgroundRetryDelay = retry,
                            CursorStore = new FileRepositoryCursorStore(Path.Combine(location.Root, "cursor-" + model.Manifest.ContractVersion + ".json")),
                            ValidateAccessAsync = Validate, IsUnavailableException = unavailable, IsEndpointWideFailureException = unavailable
                        }, makeDefault: false);
                    provider = services.BuildServiceProvider();
                    return new RepositoryLease<T>(provider.GetRequiredKeyedService<IRepository<T>>(composedKey), CloseAsync)
                        { ChangeTrackers = provider.ChangeFactory<T>(composedKey) };
                }
                catch
                {
                    await CloseAsync().ConfigureAwait(false);
                    throw;
                }

                async ValueTask CloseAsync()
                {
                    try { if (provider is not null) await provider.DisposeAsync().ConfigureAwait(false); }
                    finally { await remote.DisposeAsync().ConfigureAwait(false); }
                }
            }));
        async ValueTask<EncryptionRotationResult> MigrateKeys(string version, RepositoryKeyMigrationTarget target,
            IKeyProvider? previous, CancellationToken token)
        {
            var model = models.Single(item => item.Manifest.ContractVersion == version);
            if (target == RepositoryKeyMigrationTarget.RemoteStore && model.RecordProjection is not null)
                throw new NotSupportedException("The trusted host owns storage key migration for record access.");
            if (model.ScopedKeys is null) throw new InvalidOperationException("Configure scoped encryption for this generation first.");
            async ValueTask ValidateMigration(CancellationToken cancellationToken)
            {
                await authority.ValidateAccessAsync(true, cancellationToken).ConfigureAwait(false);
                if (validateAccessAsync is not null) await validateAccessAsync(cancellationToken).ConfigureAwait(false);
            }
            await ValidateMigration(token).ConfigureAwait(false);
            await using var remote = await remoteProvider.OpenAsync(model, token).ConfigureAwait(false);
            await location.VerifyAsync(remote.Repository, token).ConfigureAwait(false);
            if (target == RepositoryKeyMigrationTarget.RemoteStore)
            {
                var operation = remote.Repository as IEncryptionKeyMigration<T>
                    ?? throw new NotSupportedException("The remote provider does not support key migration.");
                return await operation.MigrateKeysAsync(previous, new(ValidateMigration), token).ConfigureAwait(false);
            }
            if (remote.Repository is not IRepositoryCachePartition partition)
                throw new NotSupportedException("Cache key migration requires an authorized account and dataset identity.");
            var identity = await partition.GetCacheIdentityAsync(token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(identity) || identity.Length > 256)
                throw new InvalidDataException("Invalid remote cache identity.");
            void ValidateOwner(long revision, ReadOnlyMemory<byte> extension)
            {
                // A previous store key can have been shared. Enforce the same ownership
                // and revision checks used when the composed repository opens its cache.
                var metadata = ResilientEnvelopeMetadataCodec.Decode(extension.ToArray());
                if (revision <= 0 || !metadata.BelongsToCache(accountScope, identity))
                    throw new InvalidDataException("A cache record belongs to another account or requires a separate cache migration.");
            }
            var binding = await BindAsync(model, remote.Repository, token).ConfigureAwait(false);
            await using var cache = CacheServices(binding, SelectedProvider()).BuildServiceProvider();
            var local = cache.GetKeyedService<IEncryptionKeyMigration<T>>(ManagedProviderContext<T>.ServiceKey)
                ?? throw new NotSupportedException("The local provider does not support key migration.");
            return await local.MigrateKeysAsync(previous, new(ValidateMigration, ValidateOwner), token).ConfigureAwait(false);
        }
        return new(authority, plans, location, accountScope, retry, unavailable, telemetry)
            { MigrateApprovedKeys = MigrateKeys };
    }
}
