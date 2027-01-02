// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Repositories.Synchronization;

namespace InterfaceDB.Repositories.Resilient;

/// <summary>
/// Explicitly marks a provider failure as temporary endpoint unavailability.
/// </summary>
public sealed class ResilientEndpointUnavailableException : RepositoryEndpointUnavailableException
{
    public ResilientEndpointUnavailableException(string message)
        : base(message)
    {
    }

    public ResilientEndpointUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
