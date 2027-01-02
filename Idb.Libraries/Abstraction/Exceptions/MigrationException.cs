// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Repositories;

namespace InterfaceDB.Contracts.Migrations;

/// <summary>
/// Base exception for invalid migration definitions and migration execution failures.
/// </summary>
public abstract class MigrationException : InterfaceDbException
{
    protected MigrationException(string message)
        : base(message)
    {
    }

    protected MigrationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
