// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections;
using System.Globalization;
using System.Reflection;
using InterfaceDB.Contracts;

namespace InterfaceDB.Tools.Designer.Workspace;

/// <summary>Compile an allowlist of scalar leaves. Never serialize a domain object, invoke an encrypted
/// getter, walk arbitrary runtime properties, or call application ToString methods.</summary>
internal sealed class StudioProjection
{
    private sealed record Member(PropertyInfo Property, bool Mask, bool Collection, StudioProjection? Nested);
    private readonly List<Member> _members = [];
    public bool HasFields => _members.Count > 0;
    public bool Includes(string name) => _members.Any(m => m.Property.Name == name && !m.Mask);
    public IEnumerable<PropertyInfo> ReportFields =>
        _members.Where(m => !m.Mask && m.Nested is null).Select(m => m.Property);

    public static StudioProjection Create(Type type, string[] paths, IReadOnlyList<PropertyInfo> properties,
        IReadOnlySet<string> encrypted, int depth = 0)
    {
        if (depth > StudioLimits.MaximumDepth || paths.Length > StudioLimits.MaximumMembersPerRow)
            throw new ArgumentException("The Studio projection exceeds the nesting or property limit.");
        var result = new StudioProjection();
        var available = properties.ToDictionary(p => p.Name, StringComparer.Ordinal);
        foreach (var group in paths.GroupBy(p => p.Split('.')[0], StringComparer.Ordinal))
        {
            var property = available.GetValueOrDefault(group.Key)
                ?? throw new ArgumentException($"Unknown Studio property on {type.Name}.");
            var field = property.PropertyType;
            var mask = encrypted.Contains(group.Key);
            var nested = group.Where(p => p.Length > group.Key.Length).Select(p => p[(group.Key.Length + 1)..]).ToArray();
            var collection = false;
            StudioProjection? children = null;
            if (!mask && nested.Length != 0)
            {
                if (nested.Length != group.Count()) throw new ArgumentException("Select only individual leaves of a nested property.");
                var list = field.GetInterfaces().Prepend(field).FirstOrDefault(t => t.IsGenericType &&
                    t.GetGenericTypeDefinition() == typeof(IReadOnlyList<>));
                collection = list is not null;
                var target = list is null ? field : list.GetGenericArguments()[0];
                if (StudioMetadata.Types(target).Any(t => t.IsDefined(typeof(EncryptedStorageAttribute), false) ||
                    t.IsDefined(typeof(StorageAccessAttribute), false) ||
                    t.GetProperties().Any(p => p.IsDefined(typeof(StorageAccessClaimAttribute), false))))
                    throw new ArgumentException("Enroll protected contracts separately instead of expanding their data.");
                if (Scalar(target) || target == typeof(object) || typeof(IEnumerable).IsAssignableFrom(target))
                    throw new ArgumentException("Only named objects or lists of objects can be expanded.");
                children = Create(target, nested, StudioMetadata.Properties(target),
                    StudioMetadata.EncryptedNames(target), depth + 1);
            }
            else if (!mask && !Scalar(field))
                throw new ArgumentException($"Select individual scalar leaves of {property.Name}.");
            result._members.Add(new(property, mask, collection, children));
        }
        return result;
    }

    private static bool Scalar(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        return t.IsEnum || (t.IsPrimitive && t != typeof(IntPtr) && t != typeof(UIntPtr)) ||
            t == typeof(string) || t == typeof(Guid) || t == typeof(decimal) || t == typeof(DateTime) ||
            t == typeof(DateTimeOffset) || t == typeof(DateOnly) || t == typeof(TimeOnly) || t == typeof(TimeSpan);
    }

    public StudioRow Read(object record, ref int remaining)
    {
        var budget = StudioLimits.MaximumMembersPerRow;
        return new(ReadMembers(record, ref budget, ref remaining));
    }

    private StudioCell[] ReadMembers(object record, ref int budget, ref int remaining)
    {
        var cells = new List<StudioCell>();
        foreach (var member in _members)
        {
            var name = member.Property.Name;
            if (--budget < 0 || remaining <= 0)
            {
                cells.Add(new(name, "Limit reached"));
                break;
            }
            if (member.Mask)
            {
                cells.Add(new(name, "Encrypted"));
                continue;
            }
            var value = member.Property.GetValue(record);
            if (value is null) cells.Add(new(name, null));
            else if (member.Nested is null) cells.Add(new(name, Format(value, ref remaining)));
            else if (!member.Collection) cells.Add(new(name, null, member.Nested.ReadMembers(value, ref budget, ref remaining)));
            else
            {
                var entries = new List<StudioCell>();
                foreach (var item in (IEnumerable)value)
                {
                    if (--budget < 0 || remaining <= 0)
                    {
                        entries.Add(new("…", "Limit reached"));
                        break;
                    }
                    entries.Add(new($"[{entries.Count}]", null, item is null ? null :
                        member.Nested.ReadMembers(item, ref budget, ref remaining)));
                }
                cells.Add(new(name, null, entries.ToArray()));
            }
        }
        return cells.ToArray();
    }

    private static string Format(object value, ref int remaining)
    {
        var text = value switch
        {
            string s => s,
            DateTimeOffset date => date.ToString("O", CultureInfo.InvariantCulture),
            DateTime date => date.ToString("O", CultureInfo.InvariantCulture),
            DateOnly date => date.ToString("O", CultureInfo.InvariantCulture),
            _ when Scalar(value.GetType()) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
            _ => throw new InvalidOperationException("Unsupported Studio value.")
        };
        var limit = Math.Min(StudioLimits.MaximumCharacters, remaining);
        if (text.Length > limit)
        {
            if (char.IsHighSurrogate(text[limit - 1])) limit--;
            text = text[..limit] + "…";
        }
        remaining -= text.Length;
        return text;
    }
}
