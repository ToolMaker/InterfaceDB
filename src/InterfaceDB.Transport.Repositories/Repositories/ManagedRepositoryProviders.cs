// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Contracts.Migrations;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Embedded;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Networking.Tcp.Managed;

/// <summary>Trusted contract/serializer code shipped with the application, not configuration downloaded from a server.</summary>
public sealed record ManagedRepositoryModel<T>(CompatibilityManifest Manifest, IDbContractConfigDto<T> Contract,
    StoredRuntimeTypeAllowlist<T> RuntimeTypes, IEncryptor Encryptor, IObjectSerializer<T> Serializer,
    StoragePolicy StoragePolicy) where T : class, IStoredContract<T>
{
    /// <summary>Resolved after the remote adapter verifies the approved dataset, before cache registration.
    /// With synchronized record access these keys belong exclusively to the device cache.</summary>
    public IRepositoryKeyResolver? ScopedKeys { get; init; }
    internal ITcpRecordProjection<T>? RecordProjection { get; init; }
    internal ITcpRecordSync<T>? RecordSync { get; init; }
    internal string? StorageEnvelopeFormat { get; init; }
    internal TcpRepositoryTuning TcpTuning { get; init; } = new();
    public ITextEmbeddingProvider? Embeddings { get; init; }
    public ITextEmbeddingResolver? EmbeddingResolver { get; init; }
    public IVectorIndexFactory? VectorIndexes { get; init; }
    public IMultiIndexRanker? Ranker { get; init; }
    public IObjectChangeTrackerFactory<T>? ChangeTrackers { get; init; }

    public static ManagedRepositoryModel<T> FromTcp(TcpRepositoryOptions<T> options)
    {
        options.Validate();
        if (options.RecordProjection is not null && options.RecordSync is null)
            throw new ArgumentException("Use synchronized record access for a local and remote repository.");
        return new(options.Connection.Manifest, options.Contract, options.RuntimeTypes, options.Encryptor,
            options.ResolveSerializer(), options.StoragePolicy)
        {
            TcpTuning = options.Tuning, ChangeTrackers = options.ChangeTrackers,
            Embeddings = options.Embeddings, EmbeddingResolver = options.EmbeddingResolver, Ranker = options.Ranker, VectorIndexes = options.VectorIndexes,
            ScopedKeys = options.ScopedKeys, RecordProjection = options.RecordProjection, RecordSync = options.RecordSync,
            StorageEnvelopeFormat = options.RecordProjection is null ? null : options.SerializerEnvelopeFormat
        };
    }
}

public sealed record ManagedProviderContext<T>(ManagedRepositoryModel<T> Model, string Root) where T : class, IStoredContract<T>
{
    public const string ServiceKey = "managed-cache";
    public IDbContractConfigDto<T> Configure(ContractRepositoryType type, string? dataRoot = null)
        => Model.ScopedKeys is null ? new CacheConfig(Model, dataRoot ?? Root, type)
            : throw new InvalidOperationException("The managed cache must bind its approved encryption scope before registration.");
    private sealed class CacheConfig(ManagedRepositoryModel<T> model, string root, ContractRepositoryType type) : IDbContractConfigDto<T>
    {
        public string EnvelopeDICacheKey => ServiceKey;
        public string ContractName => model.Contract.ContractName;
        public string FileExtension => model.Contract.FileExtension;
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? DataRoot => root;
        public string? ActiveVersion => model.Manifest.ContractVersion;
        public ContractRepositoryType RepositoryType => type;
        public StorageObjectCardinality ObjectCardinality => model.Contract.ObjectCardinality;
        public StoragePolicy? StoragePolicy => model.StoragePolicy with
        {
            DurabilityMode = StorageDurabilityMode.Durable,
            RepositoryNotifications = model.Contract.StoragePolicy?.RepositoryNotifications ?? new()
        };
    }
}

/// <summary>Provider-specific registration and migration. The coordinator never casts to an engine implementation.</summary>
public interface IManagedLocalRepositoryProvider<T> where T : class, IStoredContract<T>
{
    string Id { get; }
    string GetVersionDirectory(ManagedProviderContext<T> context);
    void Register(IServiceCollection services, ManagedProviderContext<T> context);
    ValueTask MigrateAsync(ManagedProviderContext<T> previous, ManagedProviderContext<T> selected,
        IServiceProvider target, CancellationToken cancellationToken);
}

public interface IManagedRemoteRepositoryProvider<T> where T : class, IStoredContract<T>
{
    ValueTask<RepositoryLease<T>> OpenAsync(ManagedRepositoryModel<T> model, CancellationToken cancellationToken);
}

public interface IManagedRepositorySettings
{
    string LocalProviderId { get; }
    RepositoryReadPreference ReadPreference { get; }
}
public sealed record ManagedRepositorySettings(string LocalProviderId, RepositoryReadPreference ReadPreference) : IManagedRepositorySettings;

/// <summary>TCP adapter. Other transports implement IManagedRemoteRepositoryProvider without changing the coordinator.</summary>
public sealed class TcpManagedRemoteRepositoryProvider<T>(Func<ManagedRepositoryModel<T>, TcpRepositoryOptions<T>> options)
    : IManagedRemoteRepositoryProvider<T> where T : class, IStoredContract<T>
{
    public ValueTask<RepositoryLease<T>> OpenAsync(ManagedRepositoryModel<T> model, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var selected = options(model);
        if (model.ChangeTrackers is { } changes) selected = selected with { ChangeTrackers = changes };
        if (selected.RecordProjection is null && !ReferenceEquals(selected.ScopedKeys, model.ScopedKeys))
            throw new InvalidOperationException("The remote and managed model must use the same scoped key resolver.");
        if (selected.RecordProjection?.SchemaId != model.RecordProjection?.SchemaId || selected.RecordSync?.SchemaId != model.RecordSync?.SchemaId)
            throw new InvalidOperationException("The approved model must match the remote record protocol.");
        var repository = new TcpRepository<T>(selected.RecordProjection is null
            ? selected with { Serializer = model.Serializer }
            : model.ScopedKeys is null ? selected : selected with { CacheKeys = model.ScopedKeys, Serializer = model.Serializer });
        return ValueTask.FromResult(new RepositoryLease<T>(repository, repository.DisposeAsync)
            { ChangeTrackers = selected.ChangeTrackers });
    }
}

public sealed class SegmentCoreManagedProvider<T> : IManagedLocalRepositoryProvider<T> where T : class, IStoredContract<T>
{
    public string Id => "segment-core";
    public string GetVersionDirectory(ManagedProviderContext<T> context) => Path.Combine(context.Root, ".segment-core", context.Model.Manifest.ContractVersion);
    public void Register(IServiceCollection services, ManagedProviderContext<T> context) => services.AddSegmentCoreRepository(
        context.Configure(ContractRepositoryType.SegmentCore), encryptor: context.Model.Encryptor, runtimeTypeAllowlist: context.Model.RuntimeTypes);
    public async ValueTask MigrateAsync(ManagedProviderContext<T> previous, ManagedProviderContext<T> selected,
        IServiceProvider target, CancellationToken cancellationToken)
    {
        var result = await target.GetRequiredKeyedService<ISegmentCoreRepositoryMaintenance<T>>(ManagedProviderContext<T>.ServiceKey)
            .MigrateFromAsync(GetVersionDirectory(previous), previous.Model.Manifest.ContractVersion, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.Failures.Count != 0) throw new InvalidDataException("The cache migration did not complete.");
    }
}

public sealed class FileManagedProvider<T> : IManagedLocalRepositoryProvider<T> where T : class, IStoredContract<T>
{
    public string Id => "file";
    // A separate migration root for every generation prevents eager file migration from deleting the active source.
    public string GetVersionDirectory(ManagedProviderContext<T> context) => Path.Combine(context.Root, ".managed-file", context.Model.Manifest.ContractVersion);
    public void Register(IServiceCollection services, ManagedProviderContext<T> context)
    {
        services.AddKeyedSingleton<IEncryptor>(ManagedProviderContext<T>.ServiceKey, context.Model.Encryptor);
        services.AddFileRepository(context.Configure(ContractRepositoryType.FileSystem, GetVersionDirectory(context)),
            MigrationStrategyType.EagerStrict, durabilityMode: StorageDurabilityMode.Durable, runtimeTypeAllowlist: context.Model.RuntimeTypes);
    }
    public async ValueTask MigrateAsync(ManagedProviderContext<T> previous, ManagedProviderContext<T> selected,
        IServiceProvider target, CancellationToken cancellationToken)
    {
        var source = Path.Combine(GetVersionDirectory(previous), previous.Model.Manifest.ContractVersion);
        var seed = Path.Combine(GetVersionDirectory(selected), previous.Model.Manifest.ContractVersion);
        var extension = previous.Model.Contract.FileExtension.NormalizeExtension();
        if (!string.Equals(extension, selected.Model.Contract.FileExtension.NormalizeExtension(), StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Changing a File cache extension requires an explicit conversion.");
        if (!Directory.Exists(source)) throw new InvalidDataException("The active File cache generation is missing.");
        {
            Directory.CreateDirectory(seed);
            foreach (var file in Directory.EnumerateFiles(source))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.Equals(Path.GetExtension(file), extension, StringComparison.OrdinalIgnoreCase))
                    File.Copy(file, Path.Combine(seed, Path.GetFileName(file)), overwrite: false);
            }
        }
        await target.GetRequiredKeyedService<IRepository<T>>(ManagedProviderContext<T>.ServiceKey).InitializeAsync(cancellationToken).ConfigureAwait(false);
    }
}
