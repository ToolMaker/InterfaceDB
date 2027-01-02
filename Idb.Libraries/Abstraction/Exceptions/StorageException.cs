// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Repositories;

namespace InterfaceDB.Engine.Storage;

/// <summary>
/// Base exception for storage-provider failures.
/// </summary>
public abstract class StorageException : InterfaceDbException
{
    protected StorageException(string message)
        : base(message)
    {
    }

    protected StorageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
