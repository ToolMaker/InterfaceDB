// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;

namespace InterfaceDB.Tools.Designer.Workspace;

/// <summary>Build the design from trusted, explicitly enrolled types, without constructing records or invoking getters.</summary>
internal sealed class StudioSchema<T> where T : class, IStoredContract<T>
{
    private readonly string[] _classes;
    private readonly string[] _bases;
    private readonly string[] _attributes;
    private readonly StudioField[] _fields;
    private readonly StudioProjection _projection;
    private readonly string _declaredVersion;
    private readonly bool _hasClaim;
    public bool CanRead { get; }
    public string Alias { get; }
    public string Key { get; }
    public StorageAccessAttribute? Access { get; }
    public StudioLayerFields? LayerFields { get; }

    public StudioSchema(string alias, string key, string[] fields, IReadOnlyList<Type> implementations, StudioLayerOptions? layer)
    {
        Alias = alias;
        Key = key;
        var type = typeof(T);
        if (!type.IsInterface) throw new ArgumentException("Studio expects a storage interface.");
        var all = StudioMetadata.Types(type);
        var declarations = all.Select(t => t.GetCustomAttribute<StorageAccessAttribute>(false))
            .OfType<StorageAccessAttribute>().ToArray();
        Access = declarations.FirstOrDefault();
        if (declarations.Any(d => d.Mode != Access!.Mode || d.Membership != Access.Membership))
            throw new InvalidOperationException("Conflicting storage access declarations.");
        _declaredVersion = type.GetCustomAttribute<StorageScopeAttribute>()?.VersionTag ?? "Unspecified";
        _bases = all.Skip(1).Where(t => !StudioMetadata.Infrastructure(t)).Select(t => t.Name).ToArray();
        _classes = implementations.Select(t => t.Name).ToArray();
        _attributes = all.SelectMany(StudioMetadata.Attributes).Distinct(StringComparer.Ordinal).ToArray();
        var properties = StudioMetadata.Properties(type);
        var declared = all.SelectMany(t => t.GetProperties()).ToArray();
        var byName = declared.ToLookup(p => p.Name, StringComparer.Ordinal);
        var encryptedNames = StudioMetadata.EncryptedNames(type);
        _hasClaim = declared.Any(p => p.IsDefined(typeof(StorageAccessClaimAttribute)));
        if (_hasClaim && Access is not null) throw new InvalidOperationException("Conflicting contract and property access declarations.");
        _projection = StudioProjection.Create(type, fields, properties, encryptedNames);
        CanRead = _projection.HasFields && !_hasClaim && !all.Any(t => t.IsDefined(typeof(EncryptedStorageAttribute), false));
        if (layer is not null) LayerFields = new StudioLayerFields(layer, CanRead, _projection.ReportFields);
        var nullability = new NullabilityInfoContext();
        _fields = properties.Select(p =>
        {
            var encrypted = encryptedNames.Contains(p.Name);
            var nullable = !p.PropertyType.IsValueType && nullability.Create(p).ReadState == NullabilityState.Nullable;
            var attributes = byName[p.Name].SelectMany(StudioMetadata.Attributes).Distinct().ToArray();
            return new StudioField(p.Name, StudioMetadata.TypeLabel(p.PropertyType) + (nullable ? "?" : ""),
                p.DeclaringType!.Name, attributes, encrypted, _projection.Includes(p.Name));
        }).ToArray();
    }

    public StudioContract Describe(StudioRepository<T> binding, bool canRead)
    {
        var repository = binding.Records;
        var readable = canRead && CanRead;
        var provider = repository.RepositoryType switch
        {
            ContractRepositoryType.FileSystem => "File",
            ContractRepositoryType.SegmentCore => "SegmentCore",
            ContractRepositoryType.AtlasCore => "Atlas",
            ContractRepositoryType.Memory => "Memory",
            ContractRepositoryType.Remote => "Remote",
            _ => "Application"
        };
        return new(Alias, typeof(T).Name, repository.RunningVersion ?? _declaredVersion, provider,
            _hasClaim ? "Claim policy · design only" : binding.Access, readable,
            [.. _classes], [.. _bases], [.. _attributes], _fields.Select(f => f with
            {
                Visible = readable && f.Visible, Attributes = [.. f.Attributes]
            }).ToArray());
    }

    public StudioRow Project(T item, ref int remaining) => _projection.Read(item, ref remaining);
}

internal static class StudioMetadata
{
    internal static bool Infrastructure(Type t) => t.IsGenericType &&
        t.GetGenericTypeDefinition() == typeof(IStoredContract<>);

    public static Type[] Types(Type type) => [type, .. type.GetInterfaces().OrderBy(t => t.FullName, StringComparer.Ordinal)];

    public static PropertyInfo[] Properties(Type type)
    {
        var types = type.IsInterface ? Types(type) : [type];
        return types.Where(t => !Infrastructure(t)).SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            .Where(p => p.Name != "Envelope" && p.GetMethod is { IsPublic: true } && p.GetIndexParameters().Length == 0)
            .DistinctBy(p => p.Name, StringComparer.Ordinal).ToArray();
    }

    public static HashSet<string> EncryptedNames(Type type) => Types(type)
        .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        .Where(p => p.IsDefined(typeof(EncryptedStorageFieldAttribute)))
        .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

    public static string TypeLabel(Type t)
    {
        if (Nullable.GetUnderlyingType(t) is { } inner) return TypeLabel(inner) + "?";
        if (t.IsArray) return TypeLabel(t.GetElementType()!) + "[]";
        if (t.IsGenericType) return t.Name.Split('`')[0] + "<" + string.Join(", ", t.GenericTypeArguments.Select(TypeLabel)) + ">";
        return t == typeof(int) ? "int" : t == typeof(string) ? "string" : t == typeof(bool) ? "bool" :
            t == typeof(long) ? "long" : t == typeof(double) ? "double" : t == typeof(decimal) ? "decimal" : t.Name;
    }

    public static IEnumerable<string> Attributes(MemberInfo member)
    {
        // Only allow known schema attributes. Never serialize attribute instances, profile names, providers or paths.
        if (member.GetCustomAttribute<StorageScopeAttribute>(false) is { } scope)
            yield return scope.VersionTag is { } tag ? $"StorageScope(\"{tag}\")" : "StorageScope";
        if (member.GetCustomAttribute<StorageAccessAttribute>(false) is { } access)
            yield return access.Membership is null ? $"StorageAccess({access.Mode})" : $"StorageAccess(Membership, \"{access.Membership}\")";
        if (member.GetCustomAttribute<SearchIndexAttribute>(false) is { } search)
            yield return search.Mode == SearchIndexMode.Default ? "SearchIndex" : $"SearchIndex({search.Mode})";
        if (member.IsDefined(typeof(StorageAccessClaimAttribute), false)) yield return "StorageAccessClaim";
        if (member.IsDefined(typeof(EncryptedStorageAttribute), false)) yield return "EncryptedStorage";
        if (member.IsDefined(typeof(EncryptedStorageFieldAttribute), false)) yield return "EncryptedStorageField";
        if (member.IsDefined(typeof(NotSearchIndexedAttribute), false)) yield return "NotSearchIndexed";
        if (member.IsDefined(typeof(HashIgnoreAttribute), false)) yield return "HashIgnore";
        if (member.IsDefined(typeof(StorageRelationshipAttribute), false)) yield return "StorageRelationship";
    }
}
