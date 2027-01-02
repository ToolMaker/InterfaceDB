// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage;

/// <summary>
/// Raised when an envelope-less object attempts to create an existing single-cardinality storage object.
/// </summary>
public sealed class StorageObjectAlreadyExistsException : StorageException
{
    public StorageObjectAlreadyExistsException(string path)
        : base($"A single-cardinality storage object already exists at '{path}'. Load the stored object before updating it.")
    {
        Path = path;
    }

    public string Path { get; }
}
