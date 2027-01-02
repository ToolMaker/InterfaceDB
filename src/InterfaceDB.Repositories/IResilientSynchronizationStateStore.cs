// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Resilient;

/// <summary>
/// Persists remote invalidation and pull-checkpoint state. Production mobile clients should
/// provide a durable implementation; the default implementation is process-local.
/// </summary>
public interface IResilientSynchronizationStateStore
{
    ValueTask<ResilientSynchronizationState> GetAsync(
        string datasetId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Observes one consistent checkpoint and optionally one key. Existing providers can
    /// use the snapshot fallback. Override to avoid enumerating unrelated keys.
    /// </summary>
    async ValueTask<ResilientSynchronizationSummary> GetSummaryAsync(
        string datasetId, string? storageKey = null, CancellationToken cancellationToken = default)
    {
        var snapshot = await GetAsync(datasetId, cancellationToken).ConfigureAwait(false);
        ResilientDirtyKey? key = null;
        if (storageKey is not null) snapshot.DirtyStorageKeys.TryGetValue(storageKey, out key);
        return new(snapshot.LatestObservedCheckpoint, snapshot.IsDatasetDirty, snapshot.DirtyStorageKeys.Count, key);
    }

    ValueTask MarkChangedAsync(
        RepositoryChangeSignal signal,
        CancellationToken cancellationToken = default);

    ValueTask MarkStorageKeySynchronizedAsync(
        string datasetId,
        string storageKey,
        long throughCheckpoint,
        CancellationToken cancellationToken = default);

    ValueTask MarkDatasetSynchronizedAsync(
        string datasetId,
        long throughCheckpoint,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Advances the durable pull checkpoint only after a complete ordered change-feed page has been applied.
    /// Receiving a push hint or refreshing one key must not call this method.
    /// </summary>
    ValueTask AdvanceAppliedCheckpointAsync(
        string datasetId,
        long throughCheckpoint,
        CancellationToken cancellationToken = default);
}
