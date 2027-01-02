// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Development.Tests.Tools.Analyzers;

// Exact inventory, including multiplicity. Adding an unrelated exception or
// removing a legacy declaration requires deliberate review of this list.
internal static class EngineDesignBaseline
{
    internal static readonly string[] Entries =
    [
        // This is the platform abstraction's own fallback.
        "IDBD001 src/InterfaceDB.Storage.File/DurableFileSystem.cs RandomAccess.FlushToDisk(handle)",
        // SegmentCore preserves its original public name by inheriting the shared contract.
        "IDBD003 InterfaceDB.Storage.SegmentCore/ObjectLog/ObjectLogContracts.cs IDurableFileSystem",
        "IDBD003 src/InterfaceDB.Storage.Abstractions/Files/IDurableFileSystem.cs IDurableFileSystem"
    ];
}
