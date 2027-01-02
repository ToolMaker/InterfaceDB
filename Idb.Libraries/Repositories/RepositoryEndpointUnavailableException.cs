// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Synchronization;

/// <summary>Explicitly marks temporary endpoint unavailability, distinct from authorization or data errors.</summary>
public class RepositoryEndpointUnavailableException : IOException
{
    public RepositoryEndpointUnavailableException(string message) : base(message) { }
    public RepositoryEndpointUnavailableException(string message, Exception innerException) : base(message, innerException) { }
}
