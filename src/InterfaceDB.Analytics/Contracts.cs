// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("InterfaceDB.Analytics.Tests")]

namespace InterfaceDB.Analytics;

/// <summary>Allow grouping and filtering by an indexed scalar field.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class DimensionAttribute : Attribute;

/// <summary>Allow calendar grouping and filtering by a date field.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class TimeDimensionAttribute : Attribute;

/// <summary>Allow numeric summaries over an indexed integral or decimal field.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class MeasureAttribute : Attribute;

public sealed record AnalyticsTotals(long Count, long ValueCount, decimal? Sum, decimal? Average,
    decimal? Minimum, decimal? Maximum)
{
    public override string ToString() => nameof(AnalyticsTotals);
}

public sealed record AnalyticsGroup(IReadOnlyList<object?> Dimensions, AnalyticsTotals Totals)
{
    public override string ToString() => nameof(AnalyticsGroup);
}

/// <summary>A complete authorized result. Version is local to the reader, not a resumable cursor.</summary>
public sealed record AnalyticsResult(AnalyticsTotals Total, IReadOnlyList<AnalyticsGroup> Groups,
    long Version, DateTimeOffset VerifiedAt, int RowsExamined, bool Rebuilt)
{
    public override string ToString() => nameof(AnalyticsResult);
}

public sealed class AnalyticsConcurrencyException()
    : InvalidOperationException("The indexed source changed during reporting. Retry the query.");

public sealed class AnalyticsLimitException(string message) : InvalidOperationException(message);

public sealed record AnalyticsLimits(int MaximumRows = 100_000, int MaximumGroups = 1_000);

/// <summary>Each instance is bound to a single registered source.</summary>
public interface IAnalyticsRepository<T> where T : class
{
    ValueTask InitializeAsync(CancellationToken cancellationToken = default);
    ValueTask<long> CountAsync(CancellationToken cancellationToken = default);
    ValueTask<AnalyticsResult> ReadAsync(string reportName, CancellationToken cancellationToken = default);
    ValueTask<AnalyticsResult> QueryAsync(AnalyticsQuery<T> query, CancellationToken cancellationToken = default);
}

/// <summary>Execution boundary for a report. Each opened report belongs to the caller.</summary>
public interface IAnalyticsExecutor<T> where T : class
{
    IAnalyticsReport Open(AnalyticsQuery<T> query, AnalyticsLimits limits, bool maintain);
}

/// <summary>Must verify the caller and data scope on every read, including cached reads.</summary>
public interface IAnalyticsReport : IAsyncDisposable
{
    ValueTask<AnalyticsResult> ReadAsync(CancellationToken cancellationToken);
}
