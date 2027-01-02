// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Queries;

/// <summary>
/// Describes how InterfaceDB intends to obtain candidates for an inspectable search expression.
/// </summary>
/// <param name="PlanText">Hierarchical, human-readable query-plan text.</param>
/// <param name="UsesIndexes">Whether at least one search index contributes candidates.</param>
/// <param name="EstimatedCandidateCount">Estimated candidate count, or <see langword="null" /> when unavailable.</param>
/// <param name="EstimatedCost">Relative planner cost used to compare access paths.</param>
/// <param name="ResidualPredicateCount">Conditions applied after candidate retrieval.</param>
public sealed record SearchQueryPlanExplanation(
    string PlanText,
    bool UsesIndexes,
    int? EstimatedCandidateCount,
    double EstimatedCost,
    int ResidualPredicateCount)
{
    /// <summary>Runtime reason that prevents index use, independently of telemetry.</summary>
    public string? FallbackReason { get; init; }

    /// <summary>Whether live mutable cached objects are checked alongside index candidates.</summary>
    public bool RechecksCachedObjects { get; init; }
}
