// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Indexes;

internal static class IndexStartup
{
    internal static IndexStartupStrategy Resolve(IndexStartupStrategy? requested, IIndexStartupPolicy? policy,
        in IndexStartupContext context)
    {
        var strategy = requested ?? policy?.Select(in context) ?? IndexStartupStrategy.ValidateAndRepair;
        return strategy switch
        {
            IndexStartupStrategy.ValidateAndRepair or IndexStartupStrategy.Rebuild => strategy,
            IndexStartupStrategy.ReplayChanges => context.HasChangeFeed ? strategy : IndexStartupStrategy.ValidateAndRepair,
            _ => throw new ArgumentOutOfRangeException(nameof(strategy), strategy, "Unknown index startup strategy.")
        };
    }
}
