// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Resilient;

/// <summary>
/// Controls whether callers may originate mutations through the resilient repository.
/// </summary>
public enum MutationAuthority
{
    /// <summary>
    /// The preferred endpoint accepts local writes and queues them for peer synchronization.
    /// </summary>
    PreferredWritable = 0,

    /// <summary>
    /// The peer is authoritative. The preferred endpoint is a read-through offline cache.
    /// </summary>
    PeerAuthoritativeReadOnly = 1
}
