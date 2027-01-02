// Copyright (c) 2025-2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System;

namespace InterfaceDB.Contracts;

/// <summary>
/// Marks an interface contract as an on-disk storage scope.
/// Concrete implementations are discovered via reflection at runtime.
/// </summary>
[AttributeUsage(AttributeTargets.Interface, Inherited = false, AllowMultiple = false)]
public sealed class StorageScopeAttribute : Attribute
{
    /// <summary>
    /// Code-defined version tag used to segregate persisted data (e.g., "1.0", "2024-09", "beta").
    /// Defaults to "1.0" when not specified.
    /// </summary>
    public string? VersionTag { get; init; }

    /// <summary>
    /// Optional factory type used to compute file names for stored objects.
    /// </summary>
    public Type? FileNameFactory { get; init; }
}

