// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Resilient;

/// <summary>
/// Authenticated hint that a peer key, or the whole dataset, may contain a later revision.
/// The notification is a hint; reconnect logic must still pull from the durable checkpoint.
/// </summary>
public sealed record RepositoryChangeSignal(
    string DatasetId,
    string? StorageKey,
    long RevisionTimestampUtcMicroseconds,
    long Checkpoint);

/// <summary>
/// One key awaiting a peer revision check.
/// </summary>
public sealed record ResilientDirtyKey(
    long RevisionTimestampUtcMicroseconds,
    long Checkpoint);

/// <summary>
/// Snapshot of invalidation and checkpoint state for one dataset.
/// </summary>
public sealed record ResilientSynchronizationState(
    long LatestObservedCheckpoint,
    long LastAppliedCheckpoint,
    long? DatasetDirtyThroughCheckpoint,
    IReadOnlyDictionary<string, ResilientDirtyKey> DirtyStorageKeys)
{
    public bool IsDatasetDirty => DatasetDirtyThroughCheckpoint.HasValue;
}

/// <summary>Constant-size invalidation state observed at one checkpoint. DirtyKey refers only to the requested key.</summary>
public readonly record struct ResilientSynchronizationSummary(
    long LatestObservedCheckpoint, bool IsDatasetDirty, int DirtyKeyCount, ResilientDirtyKey? DirtyKey)
{
    public bool HasPendingChanges => IsDatasetDirty || DirtyKeyCount != 0;
}
