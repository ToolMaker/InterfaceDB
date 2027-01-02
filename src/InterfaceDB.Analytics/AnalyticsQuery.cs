// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Reflection;

namespace InterfaceDB.Analytics;

public enum AnalyticsComparison { Equal, NotEqual, GreaterThan, GreaterThanOrEqual, LessThan, LessThanOrEqual }
public enum AnalyticsPeriod { Value, Year, Month, Day }
public sealed record AnalyticsDimension(string Field, AnalyticsPeriod Period);
public sealed record AnalyticsFilter(string Field, AnalyticsComparison Comparison, object? Value)
{
    public override string ToString() => nameof(AnalyticsFilter);
}

/// <summary>An immutable report definition. Multiple Where clauses are combined with AND.
/// The definition carries field names and scalar constants, never executable application predicates.</summary>
public sealed class AnalyticsQuery<T> where T : class
{
    public ImmutableArray<AnalyticsDimension> Dimensions { get; }
    public ImmutableArray<AnalyticsFilter> Filters { get; }
    public string? MeasureField { get; }

    public AnalyticsQuery() : this([], [], null) { }

    internal static AnalyticsQuery<T> SingleGroup(string dimension, string? measure)
        => new([new(dimension, AnalyticsPeriod.Value)], [], measure);

    private AnalyticsQuery(ImmutableArray<AnalyticsDimension> dimensions,
        ImmutableArray<AnalyticsFilter> filters, string? measure)
        => (Dimensions, Filters, MeasureField) = (dimensions, filters, measure);

    public AnalyticsQuery<T> GroupBy<TValue>(Expression<Func<T, TValue>> selector,
        AnalyticsPeriod period = AnalyticsPeriod.Value)
    {
        if (!Enum.IsDefined(period)) throw new ArgumentOutOfRangeException(nameof(period));
        string name = Field(selector);
        if (Dimensions.Any(d => d.Field == name && d.Period == period))
            throw new ArgumentException("A grouping was specified twice.", nameof(selector));
        if (Dimensions.Length >= 16) throw new AnalyticsLimitException("A report allows up to 16 dimensions.");
        return new(Dimensions.Add(new(name, period)), Filters, MeasureField);
    }

    public AnalyticsQuery<T> Where<TValue>(Expression<Func<T, TValue>> selector, TValue value)
        => Where(selector, AnalyticsComparison.Equal, value);

    public AnalyticsQuery<T> Where<TValue>(Expression<Func<T, TValue>> selector, AnalyticsComparison comparison,
        TValue value)
    {
        if (!Enum.IsDefined(comparison)) throw new ArgumentOutOfRangeException(nameof(comparison));
        if (value is null && comparison is not (AnalyticsComparison.Equal or AnalyticsComparison.NotEqual))
            throw new ArgumentException("An ordered comparison requires a value.", nameof(value));
        if (Filters.Length >= 64) throw new AnalyticsLimitException("A report allows up to 64 filters.");
        return new(Dimensions, Filters.Add(new(Field(selector), comparison, value)), MeasureField);
    }

    /// <summary>Include sum, average, minimum and maximum alongside the record count.</summary>
    public AnalyticsQuery<T> Measure<TValue>(Expression<Func<T, TValue>> selector)
    {
        if (MeasureField is not null) throw new InvalidOperationException("A report already has a measure.");
        return new(Dimensions, Filters, Field(selector));
    }

    private static string Field<TValue>(Expression<Func<T, TValue>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        if (selector.Body is not MemberExpression { Member: PropertyInfo field } access ||
            access.Expression != selector.Parameters[0] || typeof(TValue) != field.PropertyType)
            throw new ArgumentException("Select a single property directly on the stored contract.", nameof(selector));
        return field.Name;
    }
}
