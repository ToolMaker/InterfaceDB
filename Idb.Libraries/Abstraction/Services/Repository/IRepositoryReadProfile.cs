// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Caching;
using InterfaceDB.Repositories.Adapters.Memory;

namespace InterfaceDB.Repositories;

/// <summary>Configured placement of a repository. Temporary loss of connectivity does not change this metadata.</summary>
public enum RepositoryPlacement { Unspecified, Local, Remote, LocalFirst, RemoteFirst, Replicated, Paired }

/// <summary>
/// Optional read-only description of a repository. A wrapper that has its own per-read checks must
/// keep detached reads disabled, even when its underlying provider supports them.
/// </summary>
public interface IRepositoryReadProfile
{
    RepositoryPlacement Placement { get; }
    StorageObjectCacheMode? ObjectCacheMode { get; }
    /// <summary>Present for a memory provider. Never discloses backing repository identities.</summary>
    MemoryWriteMode? MemoryWrites => null;
    /// <summary>Opaque data generation in the host process. An unavailable memory snapshot
    /// cannot be served from a report or page cache. Authorization remains host-owned.</summary>
    Guid? MemorySnapshotId => null;

    /// <summary>Can a separately authorized host reuse an isolated result for the same verified snapshot?</summary>
    bool SupportsDetachedReads => false;
}

// An ordinary read gives this consumer its own object graph. It can replace
// the envelope without changing another reader, the provider or a later read.
// This says nothing about write results, events, or authorization.
internal interface IReadResultOwnership
{
    bool TransfersReadOwnership { get; }
}

// Internal, candidate-only optimization. Null requests the caller's normal scan.
// The caller supplies its complete ordered inventory, holds its publication stable
// during enumeration and rechecks the predicate on an isolated copy.
internal interface IIndexedCandidateSource<T> where T : class
{
    IAsyncEnumerable<T>? TryQueryCandidates(System.Linq.Expressions.Expression<Func<T, bool>> predicate,
        IReadOnlyCollection<string> orderedPhysicalKeys, CancellationToken token);
}

// Local publication marker for a dedicated projection. Null requires a normal
// lookup. It must never be used as a durable cursor or an authorization grant.
internal interface ILocalMutationSource
{
    long? MutationGeneration { get; }
}
