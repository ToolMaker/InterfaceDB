// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InterfaceDB.Repositories.Relationships;

public static class RelationshipServiceCollectionExtensions
{
    /// <summary>Declare a read-only relationship. Remote snapshots require an explicit opt-in. Register the two named repositories and, for
    /// protected stores, an IRelationshipAccessPolicy keyed by the relationship name. No writes are inferred.</summary>
    public static IServiceCollection AddRelationship<TSource, TTarget, TKey>(
        this IServiceCollection services, string name, string source, string target,
        Expression<Func<TSource, TKey>> from, Expression<Func<TTarget, TKey>> to,
        RelationshipOptions? options = null)
        where TSource : class, IStoredContract<TSource>
        where TTarget : class, IStoredContract<TTarget>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        name = name.Trim();
        source = source.Trim();
        target = target.Trim();
        if (typeof(TSource) == typeof(TTarget) && source == target)
            throw new ArgumentException("A relationship requires two independent registrations.");
        var limits = options ?? new();
        limits.Validate();
        RelationshipPath.ValidateContract(typeof(TSource));
        RelationshipPath.ValidateContract(typeof(TTarget));
        var left = RelationshipPath.Parse(from);
        var right = RelationshipPath.Parse(to);
        var definition = new RelationshipDefinition(name, source, typeof(TSource), left.Name,
            target, typeof(TTarget), right.Name, typeof(TKey));
        // Compile immutable ownership metadata once. The access policy and grants stay scoped.
        var authorization = new RelationshipAuthorization(typeof(TSource), typeof(TTarget));

        RelationshipRegistration.PreferExplicit(services, definition);

        services.AddKeyedSingleton(name, definition);
        services.TryAddKeyedSingleton<RelationshipPublication<TSource>>(source, (_, _) => new());
        services.TryAddKeyedSingleton<RelationshipPublication<TTarget>>(target, (_, _) => new());
        services.TryAddSingleton<IRelationshipPlanner, RelationshipPlanner>();
        services.Add(CreateLink<TSource, TTarget, TKey>(name, left, right, authorization, limits, definition));
        return services;
    }

    /// <summary>Check all attributed bindings at startup without opening stores or resolving a policy.</summary>
    public static void ValidateStorageRelationships(this IServiceProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        provider.GetService<RelationshipBindings>()?.ValidateAll();
    }

    internal static ServiceDescriptor CreateLink<TSource, TTarget, TKey>(
        string name, RelationshipPath left, RelationshipPath right, RelationshipAuthorization authorization,
        RelationshipOptions limits, RelationshipDefinition? explicitMapping)
        where TSource : class, IStoredContract<TSource>
        where TTarget : class, IStoredContract<TTarget>
        => ServiceDescriptor.KeyedScoped<IRelationship<TSource, TTarget, TKey>>(name, (sp, key) =>
        {
            var definition = explicitMapping ?? sp.GetRequiredService<RelationshipBindings>().Resolve(name);
            // Include the application-wide default so a policy registered without a key
            // cannot silently disappear. Multiple policies require explicit composition.
            var policies = sp.GetServices<IRelationshipAccessPolicy>()
                .Concat(sp.GetKeyedServices<IRelationshipAccessPolicy>(key)).ToArray();
            if (policies.Length > 1 || policies is [null])
                throw new InvalidOperationException("A declared relationship policy must resolve to exactly one instance.");
            var policy = policies.SingleOrDefault() ?? sp.GetKeyedService<IRelationshipAccessPolicy>(key);
            if ((limits.RequireAccessPolicy || limits.AllowRemoteSnapshots) && policy is null)
                throw new UnauthorizedAccessException("This relationship requires a registered access policy.");
            return new Relationship<TSource, TTarget, TKey>(definition, left, right,
                () => sp.GetRequiredKeyedService<IRepository<TSource>>(definition.Source),
                () => sp.GetRequiredKeyedService<IRepository<TTarget>>(definition.Target),
                authorization, policy,
                sp.GetKeyedService<IRelationshipPlanner>(key) ?? sp.GetRequiredService<IRelationshipPlanner>(), limits);
        });
}
