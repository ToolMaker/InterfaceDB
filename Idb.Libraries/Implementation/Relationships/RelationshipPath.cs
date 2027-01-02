// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Repositories.Relationships;

internal sealed record RelationshipPath(string Name, Type ValueType, Func<object, object?> Read)
{
    private static readonly ConditionalWeakTable<Type, Dictionary<string, PropertyInfo[]>> Members = new();

    internal SearchIndexDefinition AsIndex() => new(Name, ValueType, SearchIndexMode.Exact, Read);

    internal static RelationshipPath Parse<T, TKey>(Expression<Func<T, TKey>> selector) => Create(ReadPath(selector));

    internal static RelationshipPath Create(params PropertyInfo[] path)
    {
        var keyType = ValidateKeyType(path[^1].PropertyType);
        return new(NameOf(path), keyType, SearchIndexDiscovery.CreateGetter(path));
    }

    internal static string NameOf<T, TKey>(Expression<Func<T, TKey>> selector) => NameOf(ReadPath(selector));

    private static string NameOf(PropertyInfo[] path) => string.Join('.', path.Select(p => p.Name));

    private static Type ValidateKeyType(Type type)
    {
        var keyType = Nullable.GetUnderlyingType(type) ?? type;
        if (keyType != typeof(int) && keyType != typeof(long) && keyType != typeof(Guid)
            && keyType != typeof(sbyte) && keyType != typeof(string) && keyType != typeof(short) && keyType != typeof(byte)
            && keyType != typeof(uint) && keyType != typeof(ulong) && keyType != typeof(ushort))
            throw new NotSupportedException("Relationship keys must be integers, GUIDs or ordinal strings.");
        return keyType;
    }

    private static PropertyInfo[] ReadPath<T, TKey>(Expression<Func<T, TKey>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ValidateKeyType(typeof(TKey));
        var body = selector.Body;
        if (body is UnaryExpression { NodeType: ExpressionType.Convert, Method: null } convert
            && Nullable.GetUnderlyingType(convert.Type) == convert.Operand.Type)
            body = convert.Operand;

        var path = new Stack<PropertyInfo>();
        while (body is MemberExpression { Member: PropertyInfo property, Expression: { } parent })
        {
            if (path.Count >= 8) throw new NotSupportedException("Relationship paths have at most eight properties.");
            ValidateProperty(parent.Type, property);
            path.Push(property);
            body = parent;
        }
        if (path.Count == 0 || body != selector.Parameters[0])
            throw new NotSupportedException("Use a direct property path on the declared contract without conversions or calls.");
        return path.ToArray();
    }

    internal static void ValidateContract(Type type)
    {
        if (!type.IsInterface || type.ContainsGenericParameters || !type.IsDefined(typeof(StorageScopeAttribute), inherit: false)
            || !type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IStoredContract<>)
                && i.GenericTypeArguments[0] == type))
            throw new ArgumentException("Each relationship endpoint must be a [StorageScope] interface implementing IStoredContract<T>.");
    }

    internal static IEnumerable<PropertyInfo> Properties(Type type) =>
        type.GetInterfaces().Prepend(type).SelectMany(t => t.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            .Distinct();

    internal static void ValidateReadableProperty(Type owner, PropertyInfo property)
    {
        if (!owner.IsInterface || property.GetMethod is not { IsPublic: true, IsStatic: false }
            || property.GetIndexParameters().Length != 0
            || !Members.GetValue(owner, static type => Properties(type).GroupBy(p => p.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal))
                .TryGetValue(property.Name, out var members)
            || members.Length != 1 || !members[0].Equals(property))
            throw new NotSupportedException("A relationship requires unambiguous readable interface properties.");
        if (property.DeclaringType is { IsGenericType: true } declaration
            && declaration.GetGenericTypeDefinition() == typeof(IStoredContract<>))
            throw new NotSupportedException("Select a stable contract value outside the storage envelope.");
    }

    internal static void ValidateProperty(Type owner, PropertyInfo property)
    {
        ValidateReadableProperty(owner, property);
        if (owner.IsDefined(typeof(NotSearchIndexedAttribute))
            || property.DeclaringType!.IsDefined(typeof(NotSearchIndexedAttribute))
            || property.IsDefined(typeof(NotSearchIndexedAttribute))
            || property.IsDefined(typeof(EncryptedStorageFieldAttribute)))
            throw new NotSupportedException("A relationship cannot index excluded or encrypted properties.");
    }
}
