// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories;

/// <summary>Reusable information only. None of these values authorize a read.</summary>
public sealed record QueryShape(Type Contract, Type ResultType, bool Grouped, SearchIndexMode Modes,
    int Branches, bool HasFilter, bool Ordered, bool Ranked, bool CanSeek, PageConsistency Consistency,
    string Location, string? PreferredStrategy);

/// <summary>Planning runs once per compatible structural plan. Selection runs again for each set of arguments.</summary>
public interface IQueryPlanner
{
    string Version => GetType().AssemblyQualifiedName!;
    QueryPlanPolicy Plan(QueryShape shape);
}

public sealed record QueryPlanPolicy(string? PreferredStrategy = null, int MaximumCandidates = 1_000_000);

/// <summary>Information available to page strategies. All filters and access checks stay with the engine.</summary>
public sealed record PageRequest(QueryShape Shape, int PageSize, int MaximumCandidates, int LargestNearest,
    bool Resuming, string? PreferredStrategy, bool HasSelectiveAccess = false)
{
    public int? PageNumber { get; init; }
    public bool CanPosition { get; init; }
    /// <summary>A single word posting is dense enough to favour probing a compatible display order.</summary>
    public bool HasDenseMatches { get; init; }
    public bool CanCheckpoint { get; init; }
    public IReadOnlyList<IndexPageDecision> IndexStrategies { get; init; } = [];
}

/// <summary>A strategy can decline a shape or bound the response more tightly than the requested upper limit.</summary>
public interface IPageStrategy
{
    string Name { get; }
    string Version => GetType().AssemblyQualifiedName!;
    PageDelivery? Plan(PageRequest request);
}

/// <summary>Optional final partitioning of a completed, eligible, deduplicated and ordered selection.
/// Return positive page lengths in order, covering the entire result exactly once. No length may exceed
/// maximumItems. The engine validates and stores the boundaries, never application objects or a provider cursor.</summary>
public interface ICombinedPagePartitioner
{
    string Version => GetType().AssemblyQualifiedName!;
    IEnumerable<int> GetPageSizes(IReadOnlyList<PageEvidence> results, int maximumItems,
        CancellationToken cancellationToken);
}

public sealed record PageDelivery(PageTraversal Traversal, int MaximumItems)
{
    /// <summary>Optional data-dependent page boundaries. Only valid for RetainedResults.</summary>
    public ICombinedPagePartitioner? Partitioner { get; init; }
    /// <summary>Distance in matching records between boundaries for the sparse traversal.</summary>
    public int CheckpointStride { get; init; } = 128;
    /// <summary>Allow the default resolver to use this plan without an explicit selection.</summary>
    public bool AllowAutomatic { get; init; } = true;
}

public sealed record PageChoice(string Name, PageDelivery Delivery);

public interface IPaginationStrategyResolver
{
    string Version => GetType().AssemblyQualifiedName!;
    string Select(PageRequest request, IReadOnlyList<PageChoice> compatibleStrategies);
}

public readonly record struct QueryPlanStatistics(long Hits, long Misses, long Compilations, long Rebindings,
    long Evictions, int Count);

/// <summary>A cache stores immutable, value-free execution plans only. Implementations must bound growth.</summary>
public interface IQueryPlanCache
{
    QueryExecutionPlan GetOrAdd(string fingerprint, Func<QueryExecutionPlan> compile, out bool hit);
    QueryPlanStatistics Statistics { get; }
}

/// <summary>Applications with additional tenant or policy boundaries can provide versioned scope identifiers.</summary>
public interface IQueryAccessScope
{
    ValueTask<QueryAccessScope> GetCurrentAsync(CancellationToken cancellationToken);
}

public sealed record QueryAccessScope(string Principal, string Store, string PolicyVersion)
{
    public override string ToString() => "Query access scope";
}
