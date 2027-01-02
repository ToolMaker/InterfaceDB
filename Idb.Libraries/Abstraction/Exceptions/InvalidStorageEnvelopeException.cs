// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage;

namespace InterfaceDB.Contracts;

/// <summary>
/// Raised when the active storage provider cannot use an object's envelope.
/// </summary>
public sealed class InvalidStorageEnvelopeException : StorageException
{
    public InvalidStorageEnvelopeException(string reason, string? storageKey = null, string? providerLocator = null)
        : base($"The storage envelope is invalid: {reason}")
    {
        Reason = reason;
        StorageKey = storageKey;
        ProviderLocator = providerLocator;
    }

    public string Reason { get; }
    public string? StorageKey { get; }
    public string? ProviderLocator { get; }
}
