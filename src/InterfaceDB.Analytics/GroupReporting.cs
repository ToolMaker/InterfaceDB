// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Globalization;
using InterfaceDB.Repositories.Reporting;

namespace InterfaceDB.Analytics;

/// <summary>Run an existing single-dimension report request against declared analytical indexes.</summary>
public static class GroupReporting
{
    public static async ValueTask<GroupResult> QueryGroupAsync<T>(this IAnalyticsRepository<T> reports,
        GroupQuery query, CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(reports);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentException.ThrowIfNullOrWhiteSpace(query.Dimension);
        if (!Enum.IsDefined(query.Operation)) throw new ArgumentOutOfRangeException(nameof(query));
        string? measure = query.Operation == GroupOperation.Count ? null : query.Measure;
        if (query.Operation != GroupOperation.Count) ArgumentException.ThrowIfNullOrWhiteSpace(measure);
        var result = await reports.QueryAsync(AnalyticsQuery<T>.SingleGroup(query.Dimension, measure), cancellationToken)
            .ConfigureAwait(false);

        var rows = new GroupRow[result.Groups.Count];
        for (int i = 0; i < rows.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var group = result.Groups[i];
            var label = group.Dimensions.Single() switch
            {
                null => null,
                DateTimeOffset instant => instant.ToString("O", CultureInfo.InvariantCulture),
                DateTime date => date.ToString("O", CultureInfo.InvariantCulture),
                var key => Convert.ToString(key, CultureInfo.InvariantCulture)
            };
            if (label is { Length: > 512 }) throw new GroupLimitException();
            rows[i] = new(label, checked((int)group.Totals.Count), Value(group.Totals));
        }
        Array.Sort(rows, static (x, y) => StringComparer.Ordinal.Compare(x.Label, y.Label));
        return new(rows, checked((int)result.Total.Count), Value(result.Total));

        decimal? Value(AnalyticsTotals totals) => query.Operation switch
        {
            GroupOperation.Count => totals.Count,
            GroupOperation.Sum => totals.Sum,
            GroupOperation.Average => totals.Average,
            GroupOperation.Minimum => totals.Minimum,
            GroupOperation.Maximum => totals.Maximum,
            _ => throw new ArgumentOutOfRangeException(nameof(query))
        };
    }
}
