// Copyright (c) 2025-2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories;

/// <summary>
/// Enumerates repository implementations available for contract storage.
/// </summary>
public enum ContractRepositoryType
{
    /// <summary>
    /// No repository explicitly configured.
    /// </summary>
    None = 0,

    /// <summary>
    /// Uses the flat file-system backed repository implementation.
    /// </summary>
    FileSystem,

    /// <summary>
    /// Uses the append-only, striped SegmentCore storage provider.
    /// </summary>
    SegmentCore,

    /// <summary>
    /// Uses the adaptive, bounded AtlasCore storage provider.
    /// </summary>
    AtlasCore,

    /// <summary>Uses an authenticated remote physical storage provider.</summary>
    Remote,

    /// <summary>Stores committed records in process memory, optionally backed by named repositories.</summary>
    Memory,

    /// <summary>Experimental immutable block provider. Explicit project registration only; not production-qualified.</summary>
    Blocks,

    /// <summary>Experimental copy-on-write ordered tree. Explicit project registration only.</summary>
    OrderedTree,

}
