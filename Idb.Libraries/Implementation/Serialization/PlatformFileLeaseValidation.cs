// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Files;

/// <summary>Checks the runtime setting and actual exclusive-open behavior. This does not
/// qualify cross-host network filesystems or replace device durability testing.</summary>
public sealed class PlatformFileLeaseValidation : IFileLeaseValidation
{
    public static PlatformFileLeaseValidation Instance { get; } = new();

    internal static void RequireLockingEnabled() => FileLeaseValidation.RequireLockingEnabled();

    public void RequireExclusiveHandles(string directory) => FileLeaseValidation.RequireExclusiveHandles(directory);
}
