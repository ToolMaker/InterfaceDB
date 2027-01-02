// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Relationships;

public enum RelationshipHintKind { Property, Inheritance, SharedImplementation }

/// <summary>A possible shape in code. No data access or registration is inferred from a hint.</summary>
public sealed record RelationshipHint(RelationshipHintKind Kind, Type DeclaredOn, string? Property, bool Ambiguous);

public static class RelationshipDiscovery
{
    /// <summary>Inspect one edge only, including inherited declarations and explicitly supplied implementation types.
    /// Cycles do not trigger recursion. Scalar business IDs require a StorageRelationship attribute to appear.</summary>
    public static IReadOnlyList<RelationshipHint> Between<TSource, TTarget>(params Type[] implementations)
        where TSource : class, IStoredContract<TSource>
        where TTarget : class, IStoredContract<TTarget>
    {
        ArgumentNullException.ThrowIfNull(implementations);
        var source = typeof(TSource);
        var target = typeof(TTarget);
        var properties = RelationshipPath.Properties(source).ToArray();
        var matches = properties.Where(p => p.GetMethod is not null && p.GetIndexParameters().Length == 0
            && (target.IsAssignableFrom(p.PropertyType)
                || p.GetCustomAttribute<StorageRelationshipAttribute>()?.TargetContract == target)
            && !p.IsDefined(typeof(EncryptedStorageFieldAttribute))
            && !p.IsDefined(typeof(NotSearchIndexedAttribute))).ToArray();
        var hints = new List<RelationshipHint>();
        foreach (var property in matches)
            hints.Add(new(RelationshipHintKind.Property, property.DeclaringType!, property.Name,
                matches.Length > 1 || properties.Count(other => other.Name == property.Name) > 1));
        if (target != source && target.IsAssignableFrom(source))
            hints.Add(new(RelationshipHintKind.Inheritance, source, null, false));
        foreach (var implementation in implementations.Distinct())
            if (implementation is { IsClass: true, IsAbstract: false }
                && source.IsAssignableFrom(implementation) && target.IsAssignableFrom(implementation))
                hints.Add(new(RelationshipHintKind.SharedImplementation, implementation, null, false));
        return hints;
    }
}
