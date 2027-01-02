// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Security.Authorization;

/// <summary>Check provider availability before an index-only answer or a reentrant writer lock.</summary>
internal interface IRepositoryAccessGuard
{
    // A provider may certify indexed candidates only while its committed snapshot is usable.
    // Permission checks still apply to every operation, including zero-result queries.
    bool CanReuseIndexedCandidates => false;
    void BeforeIndexedRead();
    void BeforeMutation();
}
