// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Indexes;

/// <summary>Operations on one normalized scalar value, independent of contract discovery or LINQ.</summary>
[Flags]
public enum IndexFeatures
{
    None = 0,
    Exact = 1,
    Range = 2,
    Prefix = 4,
    Suffix = 8,
    Contains = 16,
    All = Exact | Range | Prefix | Suffix | Contains
}

public enum SearchComparisonOperator
{
    Equal,
    GreaterThan,
    GreaterThanOrEqual,
    LessThan,
    LessThanOrEqual,
    StartsWith,
    EndsWith,
    Contains
}

public readonly record struct ObjectRangeQuery(
    bool HasLowerBound,
    object? LowerBound,
    bool IncludeLowerBound,
    bool HasUpperBound,
    object? UpperBound,
    bool IncludeUpperBound)
{
    public static ObjectRangeQuery From(SearchComparisonOperator comparisonOperator, object value)
        => comparisonOperator switch
        {
            SearchComparisonOperator.Equal => new(true, value, true, true, value, true),
            SearchComparisonOperator.GreaterThan => new(true, value, false, false, null, false),
            SearchComparisonOperator.GreaterThanOrEqual => new(true, value, true, false, null, false),
            SearchComparisonOperator.LessThan => new(false, null, false, true, value, false),
            SearchComparisonOperator.LessThanOrEqual => new(false, null, false, true, value, true),
            _ => throw new ArgumentOutOfRangeException(
                nameof(comparisonOperator),
                comparisonOperator,
                "The comparison cannot be represented as an ordered range.")
        };
}

/// <summary>Creates a fresh, empty index per property. The caller owns its lifetime and synchronization.</summary>
public interface IPropertyIndexFactory
{
    IPropertyIndex Create(Type valueType, IndexFeatures features);
}

/// <summary>
/// Optional ordering for combining repeated bounds on one property. The comparer must
/// order normalized values exactly as SearchRange does. Return null for an index
/// without range support. Providers with opaque ordering can omit this interface.
/// </summary>
public interface IPropertyIndexRangeOrder
{
    System.Collections.IComparer? RangeComparer { get; }
}

/// <summary>
/// The owner serializes mutations and bulk loads. Read operations can run concurrently.
/// Search and SearchRange return sets owned by the caller. An empty set means no matches.
/// Returning null from either search or estimate declines the operation, even after a successful estimate.
/// </summary>
public interface IPropertyIndex : IDisposable
{
    void Clear();
    void BeginBulkLoad();
    void CompleteBulkLoad();
    void Add(object value, string physicalKey);
    void Remove(object value, string physicalKey);
    bool TryNormalizeValue(object value, out object normalized);

    /// <summary>
    /// When Exact was requested, provide all keys for this normalized value or null for no matches.
    /// Only read the borrowed posting list while holding the owner's read lock.
    /// </summary>
    HashSet<string>? BorrowExact(object value);
    HashSet<string>? Search(SearchComparisonOperator comparisonOperator, object value);
    HashSet<string>? SearchRange(ObjectRangeQuery query);
    int? EstimateCount(SearchComparisonOperator comparisonOperator, object value);
    int? EstimateRange(ObjectRangeQuery query);

    /// <summary>If unsupported, return false and leave the target unchanged.</summary>
    bool TryIntersect(HashSet<string> target, int total, SearchComparisonOperator comparisonOperator, object value);
    bool TryIntersect(HashSet<string> target, int total, ObjectRangeQuery query);
}
