// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Contracts.Migrations;

/// <summary>
/// Raised when a migration declares malformed, backward, or cyclic version metadata.
/// </summary>
public sealed class InvalidMigrationDefinitionException : MigrationException
{
    public InvalidMigrationDefinitionException(
        Type migrationType,
        string sourceVersion,
        string targetVersion,
        string reason)
        : base(
            $"Migration '{migrationType.FullName}' from '{sourceVersion}' to '{targetVersion}' is invalid: {reason}")
    {
        MigrationType = migrationType;
        SourceVersion = sourceVersion;
        TargetVersion = targetVersion;
        Reason = reason;
    }

    public Type MigrationType { get; }
    public string SourceVersion { get; }
    public string TargetVersion { get; }
    public string Reason { get; }
}
