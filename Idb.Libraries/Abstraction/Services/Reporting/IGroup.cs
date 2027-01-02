// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Reporting;

public enum GroupOperation { Count, Sum, Average, Minimum, Maximum }
public sealed record GroupQuery(string Dimension, GroupOperation Operation, string? Measure = null);
public sealed record GroupRow(string? Label, int Records, decimal? Value)
{
    public override string ToString() => nameof(GroupRow);
}
public sealed record GroupResult(GroupRow[] Rows, int Records, decimal? Total);
/// <summary>One authorized row in a group. Null group keys and null values retain their meaning.</summary>
public readonly record struct GroupInput(string? Label, decimal? Value)
{
    public override string ToString() => nameof(GroupInput);
}

/// <summary>Aggregate a complete, authorized stream. No storage or caching policy is implied.</summary>
public interface IGroup
{
    ValueTask<GroupResult> CalculateAsync(GroupOperation operation, IAsyncEnumerable<GroupInput> rows,
        int maximumRows, int maximumGroups, CancellationToken token = default);
}

public sealed class GroupLimitException() : InvalidOperationException("The report exceeds its configured limit.");
