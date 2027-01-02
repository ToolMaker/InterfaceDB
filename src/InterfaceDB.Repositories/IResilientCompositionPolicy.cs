// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Synchronization;

namespace InterfaceDB.Repositories.Resilient;

/// <summary>Optional composition settings for a policy combining a local repository and an authoritative peer.</summary>
public interface IResilientCompositionPolicy<TContract> : IResilientRepositoryPolicy<TContract>
    where TContract : class, IStoredContract<TContract>
{
    RepositoryReadPreference? ReadPreference { get; }
    string? CacheScope { get; }
    IRepositoryCursorStore? CursorStore => null;
    IRepositoryRefreshGuard? RefreshGuard => null;
    Func<CancellationToken, ValueTask>? ValidateAccessAsync => null;
}
