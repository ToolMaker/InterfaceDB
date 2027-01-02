// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories;

/// <summary>
/// Raised when a repository query returns a number of results outside the requested bounds.
/// </summary>
public sealed class RepositoryQueryCardinalityException : InvalidOperationException
{
    private RepositoryQueryCardinalityException(string message)
        : base(message)
    {
    }

    public static RepositoryQueryCardinalityException NoMatches()
        => new("The repository query expected exactly one result but found none.");

    public static RepositoryQueryCardinalityException MultipleMatches()
        => new("The repository query expected at most one result but found multiple matches.");
}
