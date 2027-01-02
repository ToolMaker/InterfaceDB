// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Analytics;

// Cache the declared shape, never an authorization result or an instance of the contract.
internal static class AnalyticsModel<T> where T : class
{
    private sealed record Field(bool Dimension, bool Calendar, bool Measure, Type Type, SearchIndexMode Mode);
    private static readonly Lazy<Dictionary<string, Field>> Model = new(Discover);

    internal static void ValidateContract() => _ = Model.Value;

    private static Dictionary<string, Field> Discover()
    {
        var shape = new Dictionary<string, Field>(StringComparer.Ordinal);
        var indexes = SearchIndexDiscovery.Discover(typeof(T));
        var properties = typeof(T).GetProperties().AsEnumerable();
        if (typeof(T).IsInterface)
            properties = properties.Concat(typeof(T).GetInterfaces().SelectMany(i => i.GetProperties()));
        foreach (var declarations in properties.GroupBy(p => p.Name, StringComparer.Ordinal))
        {
            foreach (var field in declarations)
            {
                bool dimension = field.IsDefined(typeof(DimensionAttribute));
                bool calendar = field.IsDefined(typeof(TimeDimensionAttribute));
                bool measure = field.IsDefined(typeof(MeasureAttribute));
                if (!dimension && !calendar && !measure) continue;
                var name = field.Name;
                if (declarations.Count() != 1 || field.GetMethod is not { IsPublic: true, IsStatic: false } ||
                    field.GetIndexParameters().Length != 0)
                    throw Invalid(name, "must identify one readable instance property");
                var definition = indexes.SingleOrDefault(d => d.Path == name && d.Accessors.Count == 1);
                if (definition is null || (definition.Mode & (SearchIndexMode.Exact | SearchIndexMode.Range)) == 0)
                    throw Invalid(name, "requires a scalar [SearchIndex]");
                if (definition.Protected)
                    throw Invalid(name, "cannot use a protected field for local reporting");
                Type type = Nullable.GetUnderlyingType(field.PropertyType) ?? field.PropertyType;
                if (dimension && !definition.Mode.HasFlag(SearchIndexMode.Exact))
                    throw Invalid(name, "requires an exact index for grouping");
                if (calendar && ((type != typeof(DateTime) && type != typeof(DateTimeOffset)) ||
                    !definition.Mode.HasFlag(SearchIndexMode.Range)))
                    throw Invalid(name, "requires a DateTime or DateTimeOffset range index");
                if (measure && (type.IsEnum || Type.GetTypeCode(type) is not
                    (TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or
                     TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Decimal)))
                    throw Invalid(name, "requires an integral or decimal measure");
                shape.Add(name, new(dimension, calendar, measure, type, definition.Mode));
            }
        }
        if (shape.Count == 0)
            throw new InvalidOperationException($"Declare at least one indexed analytics property on {typeof(T).Name}.");
        return shape;
    }

    internal static void Validate(AnalyticsQuery<T> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        foreach (var dimension in query.Dimensions)
        {
            var field = Get(dimension.Field);
            if (!field.Dimension && !field.Calendar)
                throw Invalid(dimension.Field, "is not a dimension");
            if (dimension.Period != AnalyticsPeriod.Value && !field.Calendar)
                throw Invalid(dimension.Field, "requires [TimeDimension] for calendar grouping");
        }
        foreach (var filter in query.Filters)
        {
            var field = Get(filter.Field);
            if (filter.Value is not null && filter.Value.GetType() != field.Type)
                throw Invalid(filter.Field, "has an incompatible filter value");
            if (filter.Comparison is not (AnalyticsComparison.Equal or AnalyticsComparison.NotEqual)
                && !field.Mode.HasFlag(SearchIndexMode.Range))
                throw Invalid(filter.Field, "requires a range index for ordered comparisons");
        }
        if (query.MeasureField is { } name && !Get(name).Measure)
            throw Invalid(name, "requires [Measure]");
    }

    internal static void RequireExactDimension(string name)
    {
        if (!Get(name).Dimension) throw Invalid(name, "requires [Dimension] and an exact index");
    }

    internal static Type FieldType(string name) => Get(name).Type;

    private static Field Get(string name) => Model.Value.TryGetValue(name, out var value)
        ? value : throw Invalid(name, "is not declared for analytics");

    private static InvalidOperationException Invalid(string name, string reason)
        => new($"Analytics field {typeof(T).Name}.{name} {reason}.");
}
