// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Indexes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InterfaceDB.Repositories.Relationships;

internal static class RelationshipRegistration
{
    internal static void AddEmbeddedStore<T>(IServiceCollection services, string key, StoragePolicy policy)
        where T : class, IStoredContract<T>
    {
        AddStore<T>(services, key);
        // Every declared search index participates, even without links, notifications
        // or a restart catalog. Unindexed stores can still opt in through a relationship.
        if (SearchIndexMetadata.HasIndexes(typeof(T)) || policy.CaptureSerializedIndexValues ||
            policy.UsePersistentSearchIndexCatalog && policy.SearchIndexWriteBehindInterval.HasValue)
            services.TryAddKeyedSingleton<RelationshipPublication<T>>(key, (_, _) => new());
    }

    // Track named endpoints only. An unkeyed compatibility alias is the same store.
    internal static void AddStore<T>(IServiceCollection services, string key, bool local = true)
        where T : class, IStoredContract<T>
    {
        if (!local && Instances<PlacementDefinition>(services).Any(x =>
                x.Source == new PlacementKey(typeof(T), key) && x.Consistency != IndexConsistency.Validated))
            throw new NotSupportedException("Coordinated placements require a local owner. Register the placement on the host.");
        var store = new RelationshipStore(typeof(T), key, local);
        var existing = Instances<RelationshipStore>(services).Where(s => s.Contract == typeof(T)).ToArray();
        if (existing.Contains(store)) return;
        if (!local || existing.Any(s => s.Local))
        {
            services.AddSingleton(store);
            return;
        }

        var links = AttributedRelationship.Discover(typeof(T)).ToList();
        if (links.Count > 0)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var link in links)
                if (!names.Add(link.Name)) throw NameConflict(link.Name);

            foreach (var mapping in Instances<ExplicitRelationship>(services))
            {
                var match = Match(links, mapping.Definition);
                if (match is not null) links.Remove(match);
            }
            foreach (var link in links)
                if (HasName(services, link.Name)) throw NameConflict(link.Name);
        }

        services.AddSingleton(store);
        if (links.Count == 0) return;
        services.TryAddSingleton<RelationshipBindings>();
        services.TryAddSingleton<IRelationshipPlanner, RelationshipPlanner>();
        foreach (var link in links)
        {
            services.AddSingleton(link);
            services.Add(link.Definition);
            services.Add(link.Link);
            services.TryAddSingleton(typeof(RelationshipPublication<>).MakeGenericType(link.Source));
            services.TryAddSingleton(typeof(RelationshipPublication<>).MakeGenericType(link.Target));
        }
    }

    internal static void PreferExplicit(IServiceCollection services, RelationshipDefinition definition)
    {
        var link = Match(Instances<AttributedRelationship>(services), definition);
        if (HasName(services, definition.Name) && link?.Name != definition.Name) throw NameConflict(definition.Name);

        // Only an actual AddRelationship call supersedes a declaration, never arbitrary public metadata.
        services.AddSingleton(new ExplicitRelationship(definition));
        if (link is null) return;
        services.Remove(link.Link);
        services.Remove(link.Definition);
        services.Remove(services.Single(s => !s.IsKeyedService && ReferenceEquals(s.ImplementationInstance, link)));
    }

    internal static RelationshipPublication<T>? Publication<T>(IServiceProvider provider, object? key)
        where T : class, IStoredContract<T>
    {
        if (provider.GetKeyedService<RelationshipPublication<T>>(key) is { } declared)
        {
            declared.Coordinator ??= provider.GetKeyedService<PlacementCoordinator<T>>(key);
            return declared;
        }
        return provider.GetService<RelationshipBindings>()?.Includes(typeof(T), key) == true
            ? provider.GetRequiredService<RelationshipPublication<T>>() : null;
    }

    private sealed record ExplicitRelationship(RelationshipDefinition Definition);

    private static AttributedRelationship? Match(IEnumerable<AttributedRelationship> links, RelationshipDefinition definition)
    {
        var matches = links.Where(a => a.Matches(definition)).ToArray();
        if (matches.Length > 1)
            throw new ArgumentException($"Relationship '{definition.Name}' selects two different attributes by name and by path.");
        return matches.SingleOrDefault();
    }

    private static ArgumentException NameConflict(string name) =>
        new($"Relationship name '{name}' is already in use. Give each relationship a unique name.", nameof(name));

    private static bool HasName(IServiceCollection services, string name) =>
        services.Any(s => s.ServiceType == typeof(RelationshipDefinition) && Equals(s.ServiceKey, name));

    private static IEnumerable<T> Instances<T>(IServiceCollection services) =>
        services.Where(s => !s.IsKeyedService && s.ServiceType == typeof(T)).Select(s => s.ImplementationInstance).OfType<T>();
}
