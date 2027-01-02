// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Relationships;

/// <summary>Limits for one relationship read. Limits fail the whole read before any rows are returned.
/// Candidate and object counts apply to each input independently.</summary>
public sealed record RelationshipOptions
{
    /// <summary>Require an explicit grant even for contracts without ownership attributes.</summary>
    public bool RequireAccessPolicy { get; init; }
    /// <summary>Permit direct TCP or a composed repository's authorized application view as an input.
    /// Use an explicit mapping and a common relationship policy. Each remote input is read again
    /// to confirm membership and revisions before delivery. No distributed transaction is created.</summary>
    public bool AllowRemoteSnapshots { get; init; }
    public int MaximumAttempts { get; init; } = 4;
    public int MaximumCandidates { get; init; } = 250_000;
    public int MaximumObjects { get; init; } = 100_000;
    public int MaximumResults { get; init; } = 250_000;
    public int MaximumKeyBytes { get; init; } = 32 * 1024 * 1024;
    public int MaximumSnapshotBytes { get; init; } = 64 * 1024 * 1024;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumAttempts, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumAttempts, 32);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumCandidates, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumObjects, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumResults, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumKeyBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumSnapshotBytes, 1);
        if (Timeout <= TimeSpan.Zero || Timeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(Timeout));
    }
}
