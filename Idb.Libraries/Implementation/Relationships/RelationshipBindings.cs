// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Relationships;

internal sealed record RelationshipBacking(Type Contract, string Key);

/// <summary>Immutable per-provider endpoint choices. Discovery reads registration metadata only.
/// Do not use a separately replaceable public RelationshipDefinition to route reads or select a policy.</summary>
internal sealed class RelationshipBindings
{
    private readonly Dictionary<string, Lazy<RelationshipDefinition>> _definitions;
    private readonly ILookup<Type, AttributedRelationship> _sources;
    private readonly ILookup<Type, AttributedRelationship> _targets;

    public RelationshipBindings(IEnumerable<RelationshipStore> registrations, IEnumerable<AttributedRelationship> attributes,
        IEnumerable<RelationshipBacking> backingStores)
    {
        // A configured persistence subscriber is the same dataset. Only the owning repository
        // participates in automatic discovery. Explicitly named links keep their selected keys.
        var backings = backingStores.ToHashSet();
        var stores = registrations.Where(s => !s.Local || !backings.Contains(new(s.Contract, s.Key))).ToLookup(s => s.Contract);
        var links = attributes.ToArray();
        _definitions = links.ToDictionary(link => link.Name, link => new Lazy<RelationshipDefinition>(
            () => Bind(link, stores)), StringComparer.Ordinal);

        // A private single-store container, such as a managed cache, can use the contract on its own.
        // Resolving the link or validating all declared relationships always requires both endpoints.
        var active = links.Where(link => stores.Contains(link.Target)).ToArray();
        _sources = active.ToLookup(link => link.Source);
        _targets = active.ToLookup(link => link.Target);
    }

    internal RelationshipDefinition Resolve(string name) => _definitions[name].Value;

    internal void ValidateAll()
    {
        foreach (var definition in _definitions.Values) _ = definition.Value;
    }

    internal void ValidateSource(Type source)
    {
        foreach (var link in _sources[source]) Resolve(link.Name);
    }

    internal bool Includes(Type contract, object? key) =>
        _sources[contract].Any(link => Equals(Resolve(link.Name).Source, key))
        || _targets[contract].Any(link => Equals(Resolve(link.Name).Target, key));

    private static RelationshipDefinition Bind(AttributedRelationship link, ILookup<Type, RelationshipStore> stores)
    {
        if (link.Source == link.Target)
            throw new InvalidOperationException($"Relationship '{link.Name}' needs two independent stores. Use AddRelationship to select both keys.");
        return new(link.Name, Select(link.Source), link.Source, link.From.Name,
            Select(link.Target), link.Target, link.To.Name, link.KeyType);

        string Select(Type contract) => stores[contract].ToArray() switch
        {
            [{ Local: true } store] => store.Key,
            [] => throw new InvalidOperationException($"Relationship '{link.Name}' requires a registered local repository for {contract.Name}."),
            [{ Local: false }] => throw new NotSupportedException($"Relationship '{link.Name}' requires a direct local repository for {contract.Name}."),
            _ => throw new InvalidOperationException($"Relationship '{link.Name}' is ambiguous for {contract.Name}. Use AddRelationship to select the repository keys.")
        };
    }
}
