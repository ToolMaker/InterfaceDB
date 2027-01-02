// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Relationships;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InterfaceDB.Repositories.Resilient;

public static class ResilientServiceCollectionExtensions
{
    /// <summary>
    /// Composes two existing keyed repositories into one resilient repository. Both endpoints
    /// must implement <see cref="IEnvelopeMetadataRepository{TContract}"/>.
    /// </summary>
    /// <param name="services">The dependency-injection service collection.</param>
    /// <param name="resilientRepositoryKey">The distinct key assigned to the composed repository.</param>
    /// <param name="preferredRepositoryKey">The key of the preferred physical repository.</param>
    /// <param name="peerRepositoryKey">The key of the peer physical repository.</param>
    /// <param name="entityMapper">The logical-identity and deep-copy mapper.</param>
    /// <param name="policy">Optional repository or key-specific behavior policy.</param>
    /// <param name="makeDefault">
    /// Whether the composition also replaces the unkeyed repository registrations for this contract.
    /// </param>
    /// <param name="synchronizationStateStore">
    /// Optional invalidation/checkpoint store. The default is process-local and non-durable.
    /// </param>
    /// <typeparam name="TContract">The InterfaceDB stored contract exposed by the composition.</typeparam>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddResilientRepository<TContract>(
        this IServiceCollection services,
        string resilientRepositoryKey,
        string preferredRepositoryKey,
        string peerRepositoryKey,
        IResilientEntityMapper<TContract> entityMapper,
        IResilientRepositoryPolicy<TContract>? policy = null,
        bool makeDefault = true,
        IResilientSynchronizationStateStore? synchronizationStateStore = null)
        where TContract : class, IStoredContract<TContract>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(entityMapper);

        resilientRepositoryKey = NormalizeKey(resilientRepositoryKey, nameof(resilientRepositoryKey));
        preferredRepositoryKey = NormalizeKey(preferredRepositoryKey, nameof(preferredRepositoryKey));
        peerRepositoryKey = NormalizeKey(peerRepositoryKey, nameof(peerRepositoryKey));

        if (string.Equals(preferredRepositoryKey, peerRepositoryKey, StringComparison.Ordinal))
        {
            throw new ArgumentException("Preferred and peer repository keys must be different.");
        }

        if (string.Equals(resilientRepositoryKey, preferredRepositoryKey, StringComparison.Ordinal)
            || string.Equals(resilientRepositoryKey, peerRepositoryKey, StringComparison.Ordinal))
        {
            throw new ArgumentException("The resilient repository key must differ from both endpoint keys.");
        }

        var effectivePolicy = ResilientRepositoryOptions<TContract>.Capture(policy);
        // A ServiceCollection can be used to build more than one account container.
        // The default checkpoints belong to this composition in this provider only.
        var stateKey = new StateKey(typeof(TContract), resilientRepositoryKey);
        if (synchronizationStateStore is null)
        {
            var capacity = effectivePolicy.MaximumPendingSynchronizationKeys;
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
            services.AddKeyedSingleton<IResilientSynchronizationStateStore>(stateKey,
                (_, _) => new InMemoryResilientSynchronizationStateStore(capacity));
        }

        services.AddKeyedSingleton<ResilientRepository<TContract>>(
            resilientRepositoryKey,
            (serviceProvider, _) => new ResilientRepository<TContract>(
                serviceProvider.GetRequiredKeyedService<IRepository<TContract>>(preferredRepositoryKey),
                serviceProvider.GetRequiredKeyedService<IRepository<TContract>>(peerRepositoryKey),
                entityMapper,
                effectivePolicy,
                synchronizationStateStore ?? serviceProvider.GetRequiredKeyedService<IResilientSynchronizationStateStore>(stateKey),
                serviceProvider.ChangeFactory<TContract>(resilientRepositoryKey)));
        services.AddKeyedSingleton<IResilientRepository<TContract>>(
            resilientRepositoryKey,
            (serviceProvider, _) => serviceProvider
                .GetRequiredKeyedService<ResilientRepository<TContract>>(resilientRepositoryKey));
        RelationshipRegistration.AddStore<TContract>(services, resilientRepositoryKey, local: false);
        services.AddKeyedSingleton<IRepository<TContract>>(
            resilientRepositoryKey,
            (serviceProvider, _) => serviceProvider
                .GetRequiredKeyedService<ResilientRepository<TContract>>(resilientRepositoryKey));

        if (makeDefault)
        {
            services.Replace(ServiceDescriptor.Singleton<IRepository<TContract>>(serviceProvider =>
                serviceProvider.GetRequiredKeyedService<IRepository<TContract>>(resilientRepositoryKey)));
            services.Replace(ServiceDescriptor.Singleton<IResilientRepository<TContract>>(serviceProvider =>
                serviceProvider.GetRequiredKeyedService<IResilientRepository<TContract>>(resilientRepositoryKey)));
        }

        return services;
    }

    private sealed record StateKey(Type Contract, string Key);

    private static string NormalizeKey(string key, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("A repository key is required.", parameterName);
        }

        return key.Trim();
    }
}
