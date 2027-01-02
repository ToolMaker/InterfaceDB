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

namespace InterfaceDB.Engine.Indexes;

internal static class SearchIndexDiscovery
{
    private static readonly ConditionalWeakTable<Type, System.Collections.Concurrent.ConcurrentDictionary<MethodInfo, bool>> AutoAccessors = new();

    internal static bool IsAutoAccessor(Type implementation, MethodInfo accessor)
        => AutoAccessors.GetValue(implementation, static _ => new()).GetOrAdd(accessor, static (method, type) =>
        {
            if (method.DeclaringType is not { IsInterface: true } contract || !contract.IsAssignableFrom(type))
                return false;
            var map = type.GetInterfaceMap(contract);
            var slot = Array.IndexOf(map.InterfaceMethods, method);
            return slot >= 0 && map.TargetMethods[slot].IsDefined(typeof(CompilerGeneratedAttribute), false);
        }, implementation);

    // Keep transport expression binding on exactly the same integral conversion
    // rules as local index planning, including char, enum and nullable promotions.
    internal static bool CanPromote(Type from, Type to) => InterfaceDB.Engine.Indexes.ExactNumericConversion.IsOrderPreserving(from, to);
    internal static bool TryNormalize(object value, Type target, out object normalized)
        => InterfaceDB.Engine.Indexes.ExactNumericConversion.TryConvert(value, target, out normalized);

    private static readonly ConditionalWeakTable<Type, Lazy<IReadOnlyList<SearchIndexDefinition>>> Definitions = new();

    public static IReadOnlyList<SearchIndexDefinition> Discover(Type contractType)
    {
        ArgumentNullException.ThrowIfNull(contractType);
        return Definitions.GetValue(contractType, static type => new(() =>
        {
            var definitions = new List<SearchIndexDefinition>();
            DiscoverType(type, inheritedIndexed: false, prefix: string.Empty, accessors: Array.Empty<MemberInfo>(), definitions);
            return definitions.ToArray();
        })).Value;
    }

    private static void DiscoverType(
        Type type,
        bool inheritedIndexed,
        string prefix,
        IReadOnlyList<MemberInfo> accessors,
        List<SearchIndexDefinition> definitions)
    {
        var scopeExcluded = type.IsDefined(typeof(NotSearchIndexedAttribute));
        var scopeIndexed = !scopeExcluded && (inheritedIndexed || type.IsDefined(typeof(SearchIndexAttribute)));
        foreach (var member in GetPublicReadableMembers(type))
        {
            var accessCriterion = member.GetCustomAttribute<StorageAccessClaimAttribute>();
            if (member.GetCustomAttribute<NotSearchIndexedAttribute>() is not null)
            {
                if (accessCriterion is not null) throw new InvalidOperationException("An access criterion cannot disable its index.");
                continue;
            }

            var memberIndex = member.GetCustomAttribute<SearchIndexAttribute>();
            var indexedScope = scopeIndexed;
            if (type.IsInterface && member.DeclaringType != type && !scopeExcluded)
            {
                var declaring = member.DeclaringType!;
                indexedScope = !declaring.IsDefined(typeof(NotSearchIndexedAttribute))
                    && (scopeIndexed || declaring.IsDefined(typeof(SearchIndexAttribute)));
            }
            var memberIndexed = memberIndex is not null || indexedScope || accessCriterion is not null;
            if (!memberIndexed)
            {
                continue;
            }

            var memberType = GetMemberType(member);
            var path = string.IsNullOrWhiteSpace(prefix) ? member.Name : prefix + "." + member.Name;
            var encrypted = member.GetCustomAttribute<EncryptedStorageFieldAttribute>();
            var encoded = encrypted is not null || member.IsDefined(typeof(CompressedStorageFieldAttribute));
            if (encrypted is not null)
            {
                if (accessCriterion is not null)
                    throw new InvalidOperationException("An encrypted property cannot be a storage access criterion.");
                if (memberIndex is null) continue;
                if (!encrypted.AllowSearchIndex || accessors.Count != 0 || !type.IsInterface || !IsIndexableScalar(memberType))
                    throw new InvalidOperationException(
                        $"Encrypted storage field '{path}' requires an explicit top-level scalar index and AllowSearchIndex. " +
                        "Search exposes plaintext in authorized memory.");
            }

            var nextAccessors = accessors.Concat(new[] { member }).ToArray();

            if (memberIndex is not null && (memberIndex.Mode & ~(SearchIndexMode.All | SearchIndexMode.FullText | SearchIndexMode.Vector)) != 0)
                throw new InvalidOperationException($"Unknown index mode on '{path}'.");
            if (memberIndex is not null && (memberIndex.Mode & (SearchIndexMode.FullText | SearchIndexMode.Vector)) != 0
                && (memberType != typeof(string) || accessors.Count != 0 || member is not PropertyInfo || !type.IsInterface))
                throw new InvalidOperationException("Text and vector indexes require a direct string property on an interface.");
            if (IsIndexableScalar(memberType))
            {
                if (accessCriterion is not null && memberType != typeof(string))
                    throw new InvalidOperationException("Access criteria must be string properties.");
                var mode = NormalizeMode(memberType, memberIndex?.Mode ?? (accessCriterion is null ? SearchIndexMode.Default : SearchIndexMode.Exact));
                if (accessCriterion is not null) mode |= SearchIndexMode.Exact;
                if (mode is not SearchIndexMode.Default)
                {
                    var valueType = Nullable.GetUnderlyingType(memberType) ?? memberType;
                    definitions.Add(new SearchIndexDefinition(
                        path,
                        valueType.IsEnum ? Enum.GetUnderlyingType(valueType) : valueType,
                        mode,
                        CreateGetter(nextAccessors)) { Accessors = nextAccessors, Protected = encrypted is not null, Encoded = encoded });
                }

                continue;
            }

            if (memberIndex is not null && IsComplexIndexCandidate(memberType))
            {
                if (accessors.Contains(member))
                    throw new InvalidOperationException($"Recursive search index path '{path}' must terminate at a scalar property.");
                DiscoverType(memberType, inheritedIndexed: true, path, nextAccessors, definitions);
            }
        }
    }

    private static IEnumerable<MemberInfo> GetPublicReadableMembers(Type type)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public;
        var properties = type.GetProperties(flags).AsEnumerable();
        if (type.IsInterface)
        {
            var declarations = properties.Concat(type.GetInterfaces().SelectMany(parent => parent.GetProperties(flags))).Distinct().ToArray();
            if (declarations.GroupBy(p => p.Name, StringComparer.Ordinal).Any(group => group.Count() > 1
                && group.Any(p => p.GetCustomAttribute<StorageAccessClaimAttribute>() is not null ||
                    p.IsDefined(typeof(EncryptedStorageFieldAttribute)) || p.IsDefined(typeof(CompressedStorageFieldAttribute)))))
                throw new InvalidOperationException("An access criterion or stored field cannot be shadowed by another interface property.");
            // GetProperties on an interface omits inherited properties. Include
            // each unambiguous inherited slot once, never a shadowed declaration
            // or an arbitrary choice between two independent base interfaces.
            properties = properties.Concat(declarations.GroupBy(p => p.Name, StringComparer.Ordinal)
                .Where(group => group.Count() == 1).Select(group => group.First()));
        }
        foreach (var property in properties.DistinctBy(property => (property.Name, property.PropertyType)))
        {
            if (property.GetMethod is { IsPublic: true } && property.GetIndexParameters().Length == 0)
            {
                yield return property;
            }
        }

        foreach (var field in type.GetFields(flags))
        {
            yield return field;
        }
    }

    private static Type GetMemberType(MemberInfo member)
        => member switch
        {
            PropertyInfo property => property.PropertyType,
            FieldInfo field => field.FieldType,
            _ => throw new NotSupportedException($"Unsupported index member '{member.Name}'.")
        };

    internal static Func<object, object?> CreateGetter(
        IReadOnlyList<MemberInfo> accessors,
        bool? preferInterpretation = null)
    {
        var instance = Expression.Parameter(typeof(object), "instance");
        var body = ReadMember(Expression.Convert(instance, accessors[0].DeclaringType!), 0);
        return Expression.Lambda<Func<object, object?>>(body, instance)
            .Compile(preferInterpretation ?? !RuntimeFeature.IsDynamicCodeSupported);

        Expression ReadMember(Expression current, int ordinal)
        {
            if (ordinal == accessors.Count)
            {
                return Expression.Convert(current, typeof(object));
            }

            // Evaluate each getter once, including nullable parents and getters with side effects.
            var value = Expression.Variable(current.Type, "parent" + ordinal);
            Expression member = Expression.MakeMemberAccess(value, accessors[ordinal]);
            if (accessors[ordinal] is PropertyInfo)
            {
                // Match PropertyInfo.GetValue's exception contract on the previous reflection path.
                var exception = Expression.Parameter(typeof(Exception), "exception");
                member = Expression.TryCatch(member, Expression.Catch(exception,
                    Expression.Throw(Expression.New(
                        typeof(TargetInvocationException).GetConstructor(new[] { typeof(Exception) })!,
                        exception), member.Type)));
            }

            var next = ReadMember(member, ordinal + 1);
            if (!value.Type.IsValueType || Nullable.GetUnderlyingType(value.Type) is not null)
            {
                next = Expression.Condition(
                    value.Type.IsValueType
                        ? Expression.Not(Expression.Property(value, "HasValue"))
                        : Expression.ReferenceEqual(value, Expression.Constant(null, value.Type)),
                    Expression.Constant(null, typeof(object)),
                    next);
            }

            return Expression.Block(new[] { value }, Expression.Assign(value, current), next);
        }
    }

    private static bool IsComplexIndexCandidate(Type type)
    {
        var actual = Nullable.GetUnderlyingType(type) ?? type;
        return !IsIndexableScalar(actual)
            && actual != typeof(object)
            && !typeof(System.Collections.IEnumerable).IsAssignableFrom(actual);
    }

    private static bool IsIndexableScalar(Type type)
    {
        var actual = Nullable.GetUnderlyingType(type) ?? type;
        return actual.IsEnum
            || actual == typeof(string)
            || actual == typeof(bool)
            || actual == typeof(char)
            || actual == typeof(Guid)
            || actual == typeof(DateTime)
            || actual == typeof(DateTimeOffset)
            || actual == typeof(TimeSpan)
            || actual == typeof(byte)
            || actual == typeof(sbyte)
            || actual == typeof(short)
            || actual == typeof(ushort)
            || actual == typeof(int)
            || actual == typeof(uint)
            || actual == typeof(long)
            || actual == typeof(ulong)
            || actual == typeof(float)
            || actual == typeof(double)
            || actual == typeof(decimal);
    }

    private static SearchIndexMode NormalizeMode(Type type, SearchIndexMode requested)
    {
        var actual = Nullable.GetUnderlyingType(type) ?? type;
        if (requested is SearchIndexMode.Default)
        {
            if (actual == typeof(string))
            {
                return SearchIndexMode.Exact | SearchIndexMode.Prefix;
            }

            if (actual == typeof(bool) || actual.IsEnum || actual == typeof(Guid))
            {
                return SearchIndexMode.Exact;
            }

            return SearchIndexMode.Exact | SearchIndexMode.Range;
        }

        var mode = requested;
        if (actual != typeof(string))
        {
            mode &= ~(SearchIndexMode.Prefix | SearchIndexMode.Suffix | SearchIndexMode.Contains);
        }

        if (!typeof(IComparable).IsAssignableFrom(actual)
            && !actual.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IComparable<>)))
        {
            mode &= ~SearchIndexMode.Range;
        }

        return mode;
    }
}
