// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage;

/// <summary>
/// Raised when an operation would resurrect or modify an object whose envelope was deleted.
/// </summary>
public sealed class StorageObjectDeletedException : StorageException
{
    public StorageObjectDeletedException(string? storageKey, string? providerLocator)
        : base($"Storage object '{storageKey ?? "<unknown>"}' has been deleted and cannot be saved.")
    {
        StorageKey = storageKey;
        ProviderLocator = providerLocator;
    }

    public string? StorageKey { get; }
    public string? ProviderLocator { get; }
}
