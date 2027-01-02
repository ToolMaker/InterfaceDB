// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Resilient;

/// <summary>
/// Summary of one explicit synchronization pass.
/// </summary>
public sealed record ResilientSynchronizationResult(
    int PendingMutationsExamined,
    int PeerCommits,
    int Acknowledgements,
    int PreferredRefreshes,
    int Conflicts,
    IReadOnlyList<ResilientRepositoryFailure> Failures)
{
    public bool IsSuccessful => Conflicts == 0 && Failures.Count == 0;
}
