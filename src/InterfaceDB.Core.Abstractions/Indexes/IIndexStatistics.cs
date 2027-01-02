// Copyright (c) 2027 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Indexes;

/// <summary>Size estimates for two individual index lookups in the same store.
/// Paths identify fields on Contract. The first input is the planner's current candidate set.
/// A paired lower and upper bound is reported as Range, regardless of inclusive ends.</summary>
public readonly record struct IndexIntersection(
    Type Contract, string LeftPath, string RightPath, int TotalCount, int LeftCount, int RightCount,
    IndexPredicateKind LeftKind, IndexPredicateKind RightKind);

/// <summary>Predicate families used for statistical planning. Values are never supplied.</summary>
public enum IndexPredicateKind
{
    Equality,
    Range,
    Prefix,
    Suffix,
    Contains
}

/// <summary>
/// Optional, store-local advice for AND planning. Return the expected number of common
/// candidates, or null to use the built-in estimate. Impossible estimates are ignored.
/// Called concurrently under an index read lock. Use only bounded, in-memory operations.
/// Do not perform I/O, reenter the repository, or retain request state across scopes.
/// </summary>
public interface IIndexStatistics
{
    int? EstimateIntersection(in IndexIntersection intersection);
}
