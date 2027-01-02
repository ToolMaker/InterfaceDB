// Copyright (c) 2027 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;

namespace InterfaceDB.Engine.Indexes;

public enum IndexLocation { LocalMemory, LocalPersistent, Remote, Synchronized }

/// <summary>Controls the commitment required from a private destination on a source write.</summary>
public enum IndexConsistency
{
    /// <summary>Refresh before a search or explicit synchronization.</summary>
    Validated,
    /// <summary>Require the private destination to accept changes before committing the source.</summary>
    Transactional,
    /// <summary>Commit locally and retry delivery in the background. Searches still validate.</summary>
    Eventual
}

/// <summary>
/// Plans the preparation order for transactional indexes on one source. Each inner group
/// may run concurrently. Return every index exactly once. The engine retains the commit decision.
/// </summary>
public interface IIndexTransactionStrategy
{
    IReadOnlyList<IReadOnlyList<string>> Plan(IReadOnlyList<string> indexes);
}

/// <summary>Names refer to other placements in the same service provider.</summary>
public sealed record IndexPlacementOptions
{
    public IndexLocation Location { get; init; } = IndexLocation.LocalMemory;
    public IndexConsistency Consistency { get; init; } = IndexConsistency.Validated;
    /// <summary>Dedicated absolute local directory for Transactional or Eventual delivery.</summary>
    public string? JournalDirectory { get; init; }
    public IndexStartupStrategy? Startup { get; init; }
    public IReadOnlyList<string> DependsOn { get; init; } = [];
    public int MaximumEntries { get; init; } = 100_000;
    public int MaximumResults { get; init; } = 10_000;
}

/// <summary>Metadata owned by the placement. Use a dedicated, private repository for this contract.</summary>
public interface IPlacedIndexEntry
{
    [SearchIndex(SearchIndexMode.Exact)] string SourceRecordId { get; set; }
    [NotSearchIndexed] long SourceRevision { get; set; }
    [NotSearchIndexed] string IndexOwner { get; set; }
}

/// <summary>The source or an index dependency moved. No partial query results were returned.</summary>
public sealed class IndexChangedException() : InvalidOperationException(
    "The index or its source changed during this operation. Retry the request.")
{
    // A completed change can be retried. An active writer or uncertain outcome must stop the read.
    internal bool CanRecover { get; init; }
}

public readonly record struct IndexRefresh(bool FullValidation, int Examined, int Saved, int Deleted);

/// <summary>Search a narrow derived index and retrieve the corresponding current source records.</summary>
public interface IPlacedIndex<TSource, TEntry>
    where TSource : class, IStoredContract<TSource>
    where TEntry : class, IStoredContract<TEntry>, IPlacedIndexEntry
{
    ValueTask<IndexRefresh> SynchronizeAsync(CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<TSource>> SearchAsync(Expression<Func<TEntry, bool>> predicate,
        CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<IMultiIndexResult<TSource>>> SearchIndexesAsync(MultiIndexQuery<TEntry> query,
        CancellationToken cancellationToken = default);
}

internal interface IIndexPlacementHost
{
    bool SupportsPlacement(IndexLocation location);
}
