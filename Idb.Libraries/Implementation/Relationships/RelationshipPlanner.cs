// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Relationships;

internal sealed class RelationshipPlanner : IRelationshipPlanner
{
    public RelationshipStrategy Choose(RelationshipEstimate source, RelationshipEstimate target)
    {
        if (!CanProbe(source) || !CanProbe(target)) return RelationshipStrategy.FilteredHash;
        if (Dense(source) && Dense(target)) return RelationshipStrategy.FilteredHash;
        return source.Candidates <= target.Candidates ? RelationshipStrategy.SourceFirst : RelationshipStrategy.TargetFirst;
    }

    internal static bool CanProbe(RelationshipEstimate side) =>
        side.Access is RelationshipKeyAccess.ExistingIndex or RelationshipKeyAccess.InMemoryIndex;

    // Full materialization wins near saturation. Allow an injected planner to
    // choose a different crossover for known distributions and provider costs.
    private static bool Dense(RelationshipEstimate side) =>
        side.Total is { } total && side.Candidates * 100L >= total * 85L;
}
