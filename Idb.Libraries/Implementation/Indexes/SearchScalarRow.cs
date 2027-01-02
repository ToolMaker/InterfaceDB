// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Indexes;

// The repository owns these immutable scalar rows. An upsert replaces the
// entire array. A projected search borrows the same row outside the lock.
internal readonly struct SearchScalarRow
{
    private readonly object?[] _values;
    internal SearchScalarRow(object?[] values) => _values = values;
    internal object? Get(int slot) => _values[slot] is SearchDocument doc ? doc.Scalar : _values[slot];
    internal SearchDocument? Document(int slot) => _values[slot] as SearchDocument;
    internal ReadOnlySpan<object?> Values => _values;
    internal object?[] Copy() => (object?[])_values.Clone();
}

internal readonly record struct SearchScalarSelection(int Total, int Count, int Slot, object? Value);

internal static class SearchScalarValues
{
    // Implementation-only indexes are scalar. Discover their slots without creating
    // a provider or acquiring the publication lock while the writer is staging.
    internal static object?[] PrepareRuntimeValues(object implementation)
    {
        var definitions = SearchIndexDiscovery.Discover(implementation.GetType());
        if (definitions.Count == 0) return [];
        var values = new object?[definitions.Count];
        for (var i = 0; i < values.Length; i++)
            values[i] = NormalizeValue(definitions[i].Getter(implementation));
        return values;
    }

    internal static object? NormalizeValue(object? value)
    {
        if (value is null)
        {
            return null;
        }

        var type = value.GetType();
        return type.IsEnum ? Convert.ChangeType(value, Enum.GetUnderlyingType(type)) : value;
    }
}
