// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Adapters.Memory;

/// <summary>What a successful mutation means to the caller of a memory repository.</summary>
public enum MemoryWriteMode
{
    /// <summary>Keep committed records in this process only.</summary>
    MemoryOnly,
    /// <summary>Wait for all targets before publishing the new value in memory.</summary>
    WriteThrough,
    /// <summary>Publish to memory immediately and deliver in order. Pending work is volatile.</summary>
    WriteBehind
}
