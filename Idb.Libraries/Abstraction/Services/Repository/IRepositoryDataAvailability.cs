// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories;

/// <summary>Optional completeness contract. An incomplete enumeration must never be
/// used as an authoritative inventory for reconciliation, deletion or export.</summary>
public interface IRepositoryDataAvailability
{
    bool IsDataComplete { get; }
}

public static class RepositoryDataAvailability
{
    public static void RequireComplete(object repository)
    {
        if (repository is IRepositoryDataAvailability { IsDataComplete: false })
            throw new InvalidOperationException("Repository data is incomplete. Complete its recovery before synchronization or authoritative export.");
    }
}
