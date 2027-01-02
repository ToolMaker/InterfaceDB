// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Reflection;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Repositories;

public enum PageConsistency { Automatic, Live, Stable }
public enum PageTraversal { OrderedSeek, RetainedResults, Positional, Offset, SparseCheckpoints }

/// <summary>One response. A null token, including on a full page, marks the end.</summary>
public interface IPage<out T>
{
    IReadOnlyList<T> Items { get; }
    string? NextToken { get; }
    /// <summary>Bookmark for the preceding slice when supported. Use the same size for symmetric navigation.</summary>
    string? PreviousToken => null;
    bool HasMore => NextToken is not null;
    /// <summary>One entry per item. Empty matches identify an ordinary scalar result.</summary>
    IReadOnlyList<PageEvidence> Evidence { get; }
    QueryPageDiagnostics Diagnostics { get; }
}

/// <summary>All views refer to the same entity instances and advance with one combined token.</summary>
public interface IMultiIndexPage<out T> : IPage<T>
{
    IReadOnlyList<T> Combined { get; }
    IReadOnlyList<T> Exact { get; }
    IReadOnlyList<T> FullText { get; }
    IReadOnlyList<T> Vector { get; }
    /// <summary>Zero-based declaration order. Vector branches retain native order within the page.</summary>
    IReadOnlyList<T> Branch(int ordinal);
}

public sealed record PageEvidence(IReadOnlyList<IndexMatch> Matches, int? Rank, double? Score);

/// <summary>Per-request measurements. No query text, record identities or continuation data.</summary>
public sealed record QueryPageDiagnostics
{
    public required string Location { get; init; }
    public required string Strategy { get; init; }
    public required string Indexes { get; init; }
    public required string Reason { get; init; }
    public required PageTraversal Traversal { get; init; }
    public required PageConsistency Consistency { get; init; }
    public VectorPrecision? Precision { get; init; }
    public bool Resumed { get; init; }
    public bool PlanCacheHit { get; init; }
    public long KeysExamined { get; init; }
    public long RowsRead { get; init; }
    public long Candidates { get; init; }
    public long ModelCalls { get; init; }
    public long QueryEmbeddingCalls { get; init; }
    public long DistanceEvaluations { get; init; }
    public long RankerCalls { get; init; }
    public long EntitiesHydrated { get; init; }
    public long Frames { get; init; }
    public long BytesTransferred { get; init; }
    public long RetainedBytes { get; init; }
    public long OrderedIndexBuildRows { get; init; }
    public IReadOnlyList<IndexPageDecision> IndexStrategies { get; init; } = [];
    public bool CombinedFallback { get; init; }
    public int CheckpointCount { get; init; }
    public long SkippedMatches { get; init; }
    public long TemplateHits { get; init; }
    public long TemplateMisses { get; init; }
    public long TemplateCompilations { get; init; }
    public long TemplateEvictions { get; init; }
    public QueryPlanStatistics Plans { get; init; }
}

/// <summary>Ordinal strings, explicit direction and null precedence, followed by a private ordinal identity tie.</summary>
public sealed class QueryOrder<T> where T : class
{
    internal OrderField[] Fields { get; }
    internal QueryOrder(OrderField[] fields) => Fields = fields;

    public static QueryOrder<T> By<TValue>(Expression<Func<T, TValue>> property,
        bool descending = false, bool nullsLast = false) =>
        new([Field(property, descending, nullsLast)]);

    public QueryOrder<T> ThenBy<TValue>(Expression<Func<T, TValue>> property,
        bool descending = false, bool nullsLast = false)
    {
        var field = Field(property, descending, nullsLast);
        if (Fields.Length >= 8 || Fields.Any(f => f.Name == field.Name))
            throw new ArgumentException("Specify up to eight distinct indexed order fields.", nameof(property));
        return new([.. Fields, field]);
    }

    private static OrderField Field(LambdaExpression property, bool descending, bool nullsLast)
    {
        ArgumentNullException.ThrowIfNull(property);
        if (property.Body is not MemberExpression { Member: PropertyInfo member } access || access.Expression != property.Parameters[0])
            throw new ArgumentException("Order by a direct indexed scalar property.", nameof(property));
        return new(member.Name, member, descending, nullsLast);
    }
}

internal sealed record OrderField(string Name, PropertyInfo Property, bool Descending, bool NullsLast);

public enum ContinuationFailure { Invalid, Incompatible, ExpiredOrEvicted, Stale }

public sealed class QueryContinuationException(ContinuationFailure failure)
    : InvalidOperationException($"The query continuation is {failure}. Restart the query.")
{
    public ContinuationFailure Failure { get; } = failure;
}

public sealed class QueryBudgetExceededException(string message) : InvalidOperationException(message);
