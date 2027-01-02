// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InterfaceDB.Networking.Tcp.Repositories;

public static class TcpRepositoryServiceCollectionExtensions
{
    /// <summary>Register a singleton for a provider owned by one account. Use AddScopedTcpRepository for a shared host.</summary>
    public static IServiceCollection AddTcpRepository<TContract>(this IServiceCollection services,
        TcpRepositoryOptions<TContract> options, string? databaseKey = null)
        where TContract : class, IStoredContract<TContract>
        => AddTcpRepository(services, options, databaseKey, serializerKey: null);

    /// <summary>Reuse exactly one serializer registered under serializerKey; null uses the repository's own key.</summary>
    public static IServiceCollection AddTcpRepository<TContract>(this IServiceCollection services,
        TcpRepositoryOptions<TContract> options, string? databaseKey, string? serializerKey)
        where TContract : class, IStoredContract<TContract>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var key = databaseKey ?? options.Contract.EnvelopeDICacheKey;
        return Register(services, key, serializerKey, options, null, options.ScopedKeys is not null);
    }

    /// <summary>One repository and authenticated connection owner per explicit login scope and database key.
    /// The options factory runs once per scope. Dispose the scope asynchronously when the account changes.</summary>
    public static IServiceCollection AddScopedTcpRepository<TContract>(this IServiceCollection services,
        string databaseKey, Func<IServiceProvider, TcpRepositoryOptions<TContract>> optionsFactory,
        string? serializerKey = null, bool registerKeyMigration = false)
        where TContract : class, IStoredContract<TContract>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(optionsFactory);
        return Register(services, databaseKey, serializerKey, null, optionsFactory, registerKeyMigration);
    }

    private sealed record RootProvider(IServiceProvider Provider);
    private sealed record Login<T>(TcpRepositoryOptions<T> Options) where T : class, IStoredContract<T>;

    private static IServiceCollection Register<TContract>(IServiceCollection services, string key, string? serializerKey,
        TcpRepositoryOptions<TContract>? fixedOptions, Func<IServiceProvider, TcpRepositoryOptions<TContract>>? optionsFactory,
        bool registerKeyMigration) where TContract : class, IStoredContract<TContract>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (services.Any(descriptor => descriptor.IsKeyedService && Equals(descriptor.ServiceKey, key)
            && descriptor.ServiceType == typeof(IRepository<TContract>)))
            throw new InvalidOperationException("A repository is already registered under this database key.");
        var selectedKey = serializerKey ?? key;
        ArgumentException.ThrowIfNullOrWhiteSpace(selectedKey);
        var registered = services.Any(descriptor => descriptor.IsKeyedService && Equals(descriptor.ServiceKey, selectedKey)
            && descriptor.ServiceType == typeof(IObjectSerializer<TContract>));
        var lifetime = optionsFactory is null ? ServiceLifetime.Singleton : ServiceLifetime.Scoped;
        if (optionsFactory is not null)
        {
            services.TryAddSingleton(provider => new RootProvider(provider));
            services.AddKeyedScoped<Login<TContract>>(key, (provider, _) =>
            {
                // Also protect applications which have disabled the container's scope validation.
                if (ReferenceEquals(provider, provider.GetRequiredService<RootProvider>().Provider))
                    throw new InvalidOperationException("Open a login scope before resolving a scoped TCP repository.");
                var options = optionsFactory(provider) ?? throw new InvalidOperationException("Login options are required.");
                options.Validate();
                CheckSerializer(options);
                if (registerKeyMigration && options.ScopedKeys is null)
                    throw new InvalidOperationException("Key migration requires scoped encryption.");
                return new Login<TContract>(options);
            });
        }
        else CheckSerializer(fixedOptions!);

        TcpRepositoryOptions<TContract> Options(IServiceProvider provider)
            => fixedOptions ?? provider.GetRequiredKeyedService<Login<TContract>>(key).Options;

        void CheckSerializer(TcpRepositoryOptions<TContract> options)
        {
            if (options.Serializer is not null && (registered || serializerKey is not null))
                throw new ArgumentException("Select the serializer through options or a DI registration, not both.", nameof(options));
        }

        if (serializerKey is null && !registered)
            services.Add(new ServiceDescriptor(typeof(IObjectSerializer<TContract>), selectedKey,
                (provider, _) => Options(provider).ResolveSerializer(), lifetime));
        if (optionsFactory is not null || fixedOptions!.Connection.Routing is { Manager: null })
            services.AddInterfaceDbNetworking();
        services.AddCoreDefaults();
        services.TryAddSingleton<ITcpQueryTranslator<TContract>, TcpQueryTranslator<TContract>>();
        services.TryAddSingleton<ITcpRepositoryFactory<TContract>>(TcpRepositoryFactory<TContract>.Default);
        services.Add(new ServiceDescriptor(typeof(TcpRepository<TContract>), key, (provider, _) =>
        {
            var options = Options(provider);
            var serializers = provider.GetKeyedServices<IObjectSerializer<TContract>>(selectedKey).ToArray();
            if (serializers.Length != 1)
                throw new InvalidOperationException("Exactly one serializer must be registered under the selected serializer key.");
            var connection = options.Connection;
            if (connection.Routing is { Manager: null } routing)
                connection = connection with { Routing = routing with { Manager = provider.GetRequiredService<INetworkManager>() } };
            return new TcpRepository<TContract>(options with
                {
                    Serializer = serializers[0], Connection = connection,
                    StoragePolicy = SerializerRegistration.WithCompression(provider, key, options.StoragePolicy)
                },
                provider.IndexFactory(key), provider.GetRequiredService<ITcpRepositoryFactory<TContract>>(),
                provider.GetRequiredService<ITcpQueryTranslator<TContract>>(), provider.ChangeFactory<TContract>(key));
        }, lifetime));
        RelationshipRegistration.AddStore<TContract>(services, key, local: false);
        Alias<IRepository<TContract>>(isDefault: true);
        Alias<ITcpRecordReader<TContract>>(isDefault: true);
        Alias<IEnvelopeMetadataRepository<TContract>>();
        Alias<IRecordBatchReader<TContract>>(isDefault: true);
        if (registerKeyMigration) Alias<IEncryptionKeyMigration<TContract>>();
        return services;

        void Alias<TService>(bool isDefault = false) where TService : class
        {
            services.Add(new ServiceDescriptor(typeof(TService), key, (provider, serviceKey) =>
                provider.GetRequiredKeyedService<TcpRepository<TContract>>(serviceKey), lifetime));
            if (isDefault)
                services.TryAdd(new ServiceDescriptor(typeof(TService),
                    provider => provider.GetRequiredKeyedService<TService>(key), lifetime));
        }
    }
}
