// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Networking.Tcp.Search;

internal static class TcpSearchProtocol
{
    internal const EncodedStoreCapabilities Required = EncodedStoreCapabilities.Read
        | EncodedStoreCapabilities.Enumerate | EncodedStoreCapabilities.GetMany;
    internal const int MaximumBytes = 8192;
    internal const int MaximumTextBytes = 1024;
    internal const int MaximumDepth = 8;
    internal const int MaximumNodes = 31;
    internal const int Version = 1;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
}

// These identifiers are independent of CLR expression, enum and method identifiers.
internal enum SearchOp : byte
{
    Equal = 1, Less = 2, LessOrEqual = 3, Greater = 4, GreaterOrEqual = 5,
    Prefix = 6, Suffix = 7, Contains = 8, And = 9, Or = 10,
    CulturePrefix = 11, CultureSuffix = 12, NotEqual = 13, InstanceEquals = 14
}

internal sealed record TcpSearchField(PropertyInfo Property, SearchIndexDefinition Definition)
{
    internal bool AcceptsNull => !Property.PropertyType.IsValueType || Nullable.GetUnderlyingType(Property.PropertyType) is not null;

    internal bool Allows(SearchOp op)
    {
        // An indexed text column can still be filtered by its stored scalar
        // values when there is no trie for the requested direction.
        if (op is SearchOp.InstanceEquals or SearchOp.Prefix or SearchOp.Suffix or SearchOp.Contains
            or SearchOp.CulturePrefix or SearchOp.CultureSuffix) return Property.PropertyType == typeof(string);
        if (op is SearchOp.Equal or SearchOp.NotEqual) return true;
        return op is (SearchOp.Less or SearchOp.LessOrEqual or SearchOp.Greater or SearchOp.GreaterOrEqual)
            && (Definition.Mode & SearchIndexMode.Range) != 0 && Definition.ValueType != typeof(string)
            && Definition.ValueType != typeof(Guid) && Definition.ValueType != typeof(bool);
    }

    // Only fields discovered on the deployed interface. No type resolution or
    // member lookup from the request. Exclude nested paths and hidden members.
    internal static IReadOnlyDictionary<string, TcpSearchField> Discover<T>(ITcpSearchFields? view = null)
    {
        var type = typeof(T);
        var properties = type.GetInterfaces().Prepend(type).SelectMany(t => t.GetProperties())
            .Where(p => p.GetMethod is { IsStatic: false } && p.GetIndexParameters().Length == 0)
            .ToLookup(p => p.Name, StringComparer.Ordinal);
        var fields = new Dictionary<string, TcpSearchField>(StringComparer.Ordinal);
        foreach (var definition in SearchIndexDiscovery.Discover(type))
        {
            var name = definition.Path;
            if ((definition.Mode & SearchIndexMode.All) == 0
                || name.Length > 128 || name.Contains('.') || properties[name].Count() != 1
                || view is not null && !view.IsVisible(name)) continue;
            var property = properties[name].Single();
            var scalar = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            if (scalar.IsEnum) scalar = Enum.GetUnderlyingType(scalar);
            if (scalar != definition.ValueType || !SearchScalar.Supported(scalar)) continue;
            // Version 1 is a scalar protocol. Do not publish string frames,
            // document terms or vectors as scalar checkpoint values.
            fields.Add(name, new(property, definition with
            {
                Mode = definition.Mode & SearchIndexMode.All, Encoded = false
            }));
        }
        return fields;
    }
}

internal interface ITcpSearchFields
{
    bool IsVisible(string name);
    Func<ReadOnlyMemory<byte>, object?[]>? BindScalarReader(IReadOnlyList<string> paths) => null;
}

// Use invariant, round-trippable values. Both ends infer the scalar type from
// the same manifest-bound field. Never deserialize an application object here.
internal static class SearchScalar
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static string CultureStamp()
    {
        var comparer = CultureInfo.CurrentCulture.CompareInfo;
        var version = comparer.Version;
        return FormattableString.Invariant($"{comparer.Name}/{version.FullVersion}/{version.SortId:N}");
    }

    internal static bool Supported(Type type) => type == typeof(string) || type == typeof(int)
        || type == typeof(short) || type == typeof(ushort) || type == typeof(byte) || type == typeof(sbyte)
        || type == typeof(char) || type == typeof(double) || type == typeof(float)
        || type == typeof(long) || type == typeof(uint) || type == typeof(ulong) || type == typeof(bool)
        || type == typeof(Guid) || type == typeof(decimal) || type == typeof(DateTime)
        || type == typeof(DateTimeOffset) || type == typeof(TimeSpan);

    internal static string? Format(object value)
    {
        string text = value switch
        {
            string s => s,
            char character => ((ushort)character).ToString(Invariant),
            double d => d.ToString("R", Invariant),
            float f => f.ToString("R", Invariant),
            DateTime date => date.ToString("O", Invariant),
            DateTimeOffset offset => offset.ToString("O", Invariant),
            TimeSpan duration => duration.ToString("c", Invariant),
            _ => Convert.ToString(value, Invariant)!
        };
        if (text.Length > TcpSearchProtocol.MaximumTextBytes) return null;
        try { return TcpSearchProtocol.Utf8.GetByteCount(text) <= TcpSearchProtocol.MaximumTextBytes ? text : null; }
        catch (EncoderFallbackException) { return null; }
    }

    internal static object Parse(Type type, string text)
    {
        if (type == typeof(string)) return text;
        if (type == typeof(char)) return (char)ushort.Parse(text, Invariant);
        if (type == typeof(Guid)) return Guid.ParseExact(text, "D");
        if (type == typeof(DateTime)) return DateTime.ParseExact(text, "O", Invariant, DateTimeStyles.RoundtripKind);
        if (type == typeof(DateTimeOffset)) return DateTimeOffset.ParseExact(text, "O", Invariant);
        if (type == typeof(TimeSpan)) return TimeSpan.ParseExact(text, "c", Invariant);
        return Convert.ChangeType(text, type, Invariant);
    }
}

internal readonly record struct SearchBounds(int Records, long Bytes, int ObjectBytes);
internal sealed record ServerSearch<T>(Expression<Func<T, bool>> Predicate, bool First, SearchBounds Bounds,
    HashSet<string>? NonNullReceivers, SearchIndexDefinition[]? ProjectedIndexes)
{
    internal string[]? AccessFields { get; init; }
}

internal readonly record struct TcpSearchPlan(byte[] Payload, bool First);

internal interface ITcpQueryTranslator<T>
{
    TcpSearchPlan? Plan(Expression<Func<T, bool>> predicate, bool first, SearchBounds bounds, ITcpSearchFields? view);
}

internal interface ITcpQueryValidator<T>
{
    ServerSearch<T> Read(ReadOnlyMemory<byte> payload);
}
