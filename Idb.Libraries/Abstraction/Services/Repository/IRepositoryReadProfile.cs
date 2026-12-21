using Idb.Libraries.Abstractions.Enums;

namespace Idb.Libraries.Abstractions.Services.Repository;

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
