// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;

namespace InterfaceDB.Serialization;

// A serializer may further restrict its wire layout. Bind once at registration.
// Explicit mappings, default interface implementations and computed properties
// must never be inferred from a coincidentally matching CLR name.
internal static class ScalarPropertyMap<T> where T : class, IStoredContract<T>
{
    internal readonly record struct Field(PropertyInfo Member, int Slot);

    internal static Field[]? Bind(Type type, IReadOnlyList<string> properties, bool forRevision = false)
    {
        if (!type.IsSealed || !type.IsVisible || type.Assembly.IsDynamic ||
            type.BaseType != typeof(object) || !typeof(T).IsAssignableFrom(type) ||
            type.GetConstructor(Type.EmptyTypes) is null) return null;

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var members = type.GetProperties(flags);
        if (!StoredContractChangeTracking.HasExpectedFields(type, type.GetFields(flags), members.Length) ||
            type.GetMethods(flags).Any(m => m.Name == "Finalize"))
            return null;
        var slots = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < properties.Count; i++)
            if (!slots.TryAdd(properties[i], i)) return null;

        var result = new List<Field>();
        bool envelope = false;
        foreach (var p in members)
        {
            if (p.GetMethod is not { IsPublic: true } get || p.SetMethod is not { } set ||
                !get.IsDefined(typeof(CompilerGeneratedAttribute)) || !set.IsDefined(typeof(CompilerGeneratedAttribute)) ||
                type.GetField($"<{p.Name}>k__BackingField", flags) is not { } backing ||
                !backing.IsDefined(typeof(CompilerGeneratedAttribute)) || backing.FieldType != p.PropertyType)
                return null;
            if (p.Name == nameof(IStoredContract<T>.Envelope))
            {
                if (p.PropertyType != typeof(IObjectEnvelope<T>)) return null;
                envelope = true;
                continue;
            }
            if (!set.IsPublic || !(forRevision ? PlainValue(p.PropertyType) : Supported(p.PropertyType))) return null;
            int slot = -1;
            if (slots.Remove(p.Name, out var requested))
            {
                if (p.PropertyType == typeof(byte[]) || !MatchesContract(type, p)) return null;
                slot = requested;
            }
            result.Add(new(p, slot));
        }
        return envelope && slots.Count == 0 ? result.ToArray() : null;
    }

    private static bool MatchesContract(Type type, PropertyInfo property)
    {
        if (type == typeof(T)) return true;
        if (!typeof(T).IsInterface) return false;
        bool found = false;
        foreach (var contract in typeof(T).GetInterfaces().Prepend(typeof(T)))
        {
            foreach (var declared in contract.GetProperties().Where(x => x.Name == property.Name))
            {
                if (declared.GetMethod is not { IsStatic: false } getter || declared.PropertyType != property.PropertyType)
                    return false;
                var map = type.GetInterfaceMap(contract);
                var i = Array.IndexOf(map.InterfaceMethods, getter);
                if (i < 0 || map.TargetMethods[i] != property.GetMethod) return false;
                found = true;
            }
        }
        return found;
    }

    private static bool Supported(Type type) =>
        type == typeof(string) || type == typeof(int) || type == typeof(long) ||
        type == typeof(bool) || type == typeof(byte[]);

    // Equality uses the complete encoding, so mutable arrays and lists of values
    // can be compared without retaining or trusting a reference to the draft.
    private static bool PlainValue(Type type)
    {
        if (type.IsArray && type.GetArrayRank() == 1) type = type.GetElementType()!;
        else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            type = type.GetGenericArguments()[0];
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) ||
            type == typeof(Guid) || type == typeof(DateTime) || type == typeof(DateTimeOffset) ||
            type == typeof(DateOnly) || type == typeof(TimeOnly) || type == typeof(TimeSpan);
    }
}
