using System.Reflection;
using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Implementation.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace Idb.Libraries.Implementation.Relationships;

// Only immutable metadata crosses the service-provider boundary. Never retain the service
// collection, inspect application assemblies or resolve a repository to discover its key.
internal sealed record RelationshipStore(Type Contract, string Key, bool Local);

internal sealed record AttributedRelationship(
    string Name, Type Source, RelationshipPath From, Type Target, RelationshipPath To,
    Type KeyType, ServiceDescriptor Definition, ServiceDescriptor Link)
{
    internal static IEnumerable<AttributedRelationship> Discover(Type source)
    {
        foreach (var property in RelationshipPath.Properties(source))
        {
            if (property.GetCustomAttribute<StorageRelationshipAttribute>() is not { } attribute) continue;
            var name = attribute.Name?.Trim() ?? property.Name;
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            var target = attribute.TargetContract ?? property.PropertyType;
            RelationshipPath.ValidateContract(source);
            RelationshipPath.ValidateContract(target);
            RelationshipPath.ValidateProperty(source, property);
            var keys = RelationshipPath.Properties(target).Where(p => p.Name == attribute.TargetKey).ToArray();
            if (keys is not [var key])
                throw new ArgumentException($"Relationship '{name}' requires one readable key '{attribute.TargetKey}' on {target.Name}.");
            RelationshipPath.ValidateProperty(target, key);

            var from = attribute.TargetContract is null
                ? RelationshipPath.Create(property, key) : RelationshipPath.Create(property);
            var to = RelationshipPath.Create(key);
            if (from.ValueType != to.ValueType)
                throw new NotSupportedException($"Relationship '{name}' requires matching key types.");
            var keyType = Nullable.GetUnderlyingType(property.PropertyType) is null ? key.PropertyType : property.PropertyType;
            var authorization = new RelationshipAuthorization(source, target);
            var definition = ServiceDescriptor.KeyedSingleton<RelationshipDefinition>(name,
                (sp, _) => sp.GetRequiredService<RelationshipBindings>().Resolve(name));
            var factory = typeof(RelationshipServiceCollectionExtensions)
                .GetMethod(nameof(RelationshipServiceCollectionExtensions.CreateLink), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(source, target, keyType).CreateDelegate<LinkFactory>();
            yield return new(name, source, from, target, to, keyType, definition, factory(name, from, to, authorization, new(), null));
        }
    }

    private delegate ServiceDescriptor LinkFactory(string name, RelationshipPath from, RelationshipPath to,
        RelationshipAuthorization authorization, RelationshipOptions limits, RelationshipDefinition? explicitMapping);

    internal bool Matches(RelationshipDefinition mapping) =>
        Source == mapping.SourceContract && Target == mapping.TargetContract
        && (Name == mapping.Name || From.Name == mapping.SourcePath && To.Name == mapping.TargetPath);
}
