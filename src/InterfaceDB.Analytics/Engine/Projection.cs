// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Globalization;

namespace InterfaceDB.Analytics;

// Resolve each field once. A property used by a filter, a group and a measure
// occupies a single slot in the source projection.
internal sealed class Projection<T> where T : class
{
    private readonly (int Slot, AnalyticsComparison Comparison, object? Value)[] _filters;
    private readonly (int Slot, AnalyticsPeriod Period)[] _groups;
    private readonly int _measure;

    internal IReadOnlyList<string> Fields { get; }
    internal bool HasMeasure => _measure >= 0;

    internal Projection(AnalyticsQuery<T> query)
    {
        var slots = new Dictionary<string, int>(StringComparer.Ordinal);
        int Slot(string field)
        {
            if (slots.TryGetValue(field, out int i)) return i;
            slots.Add(field, i = slots.Count);
            return i;
        }
        _filters = query.Filters.Select(f => (Slot(f.Field), f.Comparison, f.Value)).ToArray();
        _groups = query.Dimensions.Select(d => (Slot(d.Field), d.Period)).ToArray();
        _measure = query.MeasureField is null ? -1 : Slot(query.MeasureField);
        var fields = new string[slots.Count];
        foreach (var pair in slots) fields[pair.Value] = pair.Key;
        Fields = Array.AsReadOnly(fields);
    }

    internal void Apply(LocalAggregate state, string key, object?[]? values, object?[] tuple)
    {
        if (values is null || !Matches(values))
        {
            state.Apply(key, null, null);
            return;
        }

        for (int i = 0; i < _groups.Length; ++i)
        {
            var (slot, period) = _groups[i];
            var value = values[slot];
            tuple[i] = value is null || period == AnalyticsPeriod.Value ? value : Calendar(value, period);
        }

        decimal? amount = HasMeasure && values[_measure] is { } number
            ? Convert.ToDecimal(number, CultureInfo.InvariantCulture) : null;
        state.Apply(key, tuple, amount);
    }

    private bool Matches(object?[] values)
    {
        if (values.Length != Fields.Count) throw new InvalidDataException("Invalid analytics projection width.");
        foreach (var (slot, comparison, target) in _filters)
        {
            var value = values[slot];
            if (comparison is AnalyticsComparison.Equal or AnalyticsComparison.NotEqual)
            {
                if (Equals(value, target) != (comparison == AnalyticsComparison.Equal)) return false;
                continue;
            }

            if (value is null) return false;
            int order = value is string text ? string.CompareOrdinal(text, (string)target!)
                : ((IComparable)value).CompareTo(target);
            if (!(comparison switch
            {
                AnalyticsComparison.GreaterThan => order > 0,
                AnalyticsComparison.GreaterThanOrEqual => order >= 0,
                AnalyticsComparison.LessThan => order < 0,
                AnalyticsComparison.LessThanOrEqual => order <= 0,
                _ => throw new ArgumentOutOfRangeException(nameof(comparison))
            })) return false;
        }
        return true;
    }

    private static object Calendar(object input, AnalyticsPeriod period)
    {
        DateTime date = input switch
        {
            DateTime time => time,
            DateTimeOffset instant => instant.UtcDateTime,
            _ => throw new InvalidDataException("Expected an indexed date.")
        };
        return period switch
        {
            AnalyticsPeriod.Year => date.Year,
            AnalyticsPeriod.Month => new DateOnly(date.Year, date.Month, 1),
            AnalyticsPeriod.Day => DateOnly.FromDateTime(date),
            _ => throw new ArgumentOutOfRangeException(nameof(period))
        };
    }
}
