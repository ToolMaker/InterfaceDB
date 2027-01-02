// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Indexes;

/// <summary>A private cursor for a single authorized selection. Dispose releases provider state.
/// Return a nonempty batch no larger than requested, or an empty batch when exhausted.
/// Never return live leases or a continuation for the application.</summary>
public interface IIndexPageCursor<T> : IDisposable
{
    IReadOnlyList<T> Read(int maximumItems, CancellationToken cancellationToken);
}

/// <summary>Optional capability of a scalar index. The engine holds the owner read lock while
/// consuming the cursor. Return every distinct matching physical key exactly once, in any order.</summary>
public interface IPagedPropertyIndex
{
    bool CanPage(SearchComparisonOperator comparison);
    IIndexPageCursor<string> OpenCursor(SearchComparisonOperator comparison, object normalizedValue,
        CancellationToken cancellationToken);
}

/// <summary>Optional capability of a vector index. Keep k fixed for the whole query, apply eligibility
/// before top-k and return neighbours best first. The caller drains at most k, then disposes the cursor.</summary>
public interface IPagedVectorIndex
{
    IVectorPageCursor OpenCursor(IVectorCandidates eligible, ReadOnlyMemory<float> query, int nearest,
        CancellationToken cancellationToken);
}

public interface IVectorPageCursor : IIndexPageCursor<VectorNeighbour>
{
    long DistanceEvaluations { get; }
}

/// <summary>A factory can advertise additional capabilities before a lazily created index exists.
/// An advertised operation must be implemented by each affected index.</summary>
public interface IIndexCursorCapabilities
{
    bool SupportsCursor(Type contract, string property, InterfaceDB.Contracts.SearchIndexMode mode);
}
