// Copyright (c) 2025-2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Contracts.Migrations;

/// <summary>
/// Represents a contract that can migrate its current state between schema versions.
/// </summary>
public interface IMigration
{
    string SourceVersion { get; }
    string TargetVersion { get; }
    /// <summary>
    /// Upgrades the current instance to the target (newer) schema.
    /// </summary>
    /// <returns><c>true</c> when the migration succeeded; otherwise <c>false</c>.</returns>
    bool Up();

    /// <summary>
    /// Downgrades the current instance to the source (older) schema.
    /// </summary>
    /// <returns><c>true</c> when the migration succeeded; otherwise <c>false</c>.</returns>
    bool Down();
}
