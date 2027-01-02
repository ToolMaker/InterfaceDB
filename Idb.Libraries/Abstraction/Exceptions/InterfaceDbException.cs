// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories;

/// <summary>
/// Base exception for failures reported by InterfaceDb.
/// </summary>
public abstract class InterfaceDbException : Exception
{
    protected InterfaceDbException(string message)
        : base(message)
    {
    }

    protected InterfaceDbException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
