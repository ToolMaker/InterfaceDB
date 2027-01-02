// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Resilient;

/// <summary>
/// Identifies the state snapshot carried by a pending synchronization operation.
/// </summary>
public enum PendingMutationKind : byte
{
    None = 0,
    Upsert = 1,
    Delete = 2
}
