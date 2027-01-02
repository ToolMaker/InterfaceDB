// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Synchronization;

namespace InterfaceDB.Repositories.Resilient;

public sealed partial class ResilientRepository<TContract> where TContract : class, IStoredContract<TContract>
{
    private string? _compositionCursor, _nextCompositionCursor;
    private bool _cursorLoaded;
    private string CompositionCursorScope => _policy.DatasetId + "|" + CompositionOptions!.CacheScope + "|" + _compositionIdentity;
    private async ValueTask<Dictionary<string, TContract>> ReadRemoteCompositionAsync(Dictionary<string, TContract> local,
        CancellationToken token, RepositoryDelta<TContract>? prefetched)
    {
        if (_peer is not IRepositoryDeltaSource<TContract> source)
            return await CompositionSnapshotAsync(_peer, false, token).ConfigureAwait(false);
        if (!_cursorLoaded)
        {
            _compositionCursor = CompositionOptions!.CursorStore is { } store
                ? await store.ReadAsync(CompositionCursorScope, token).ConfigureAwait(false) : null;
            _cursorLoaded = true;
        }
        var delta = prefetched;
        if (delta is null)
        {
            var pendingKeys = new List<string>();
            foreach (var (key, entity) in local)
            {
                var metadata = ReadMetadata(entity);
                if (metadata.HasPendingMutation) pendingKeys.Add(metadata.RemoteStorageKey ?? key);
            }
            delta = await source.ReadDeltaAsync(_compositionCursor, pendingKeys, token).ConfigureAwait(false);
        }
        var remote = new Dictionary<string, TContract>(StringComparer.Ordinal);
        if (!delta.IsSnapshot)
        {
            var removed = delta.DeletedPhysicalKeys.ToHashSet(StringComparer.Ordinal);
            foreach (var pair in local)
            {
                var metadata = ReadMetadata(pair.Value);
                if (metadata.HasPendingMutation || removed.Contains(metadata.RemoteStorageKey ?? pair.Key)) continue;
                // Unchanged entries never cross an ownership boundary. They are
                // already the visible local row and must retain its local envelope.
                remote.Add(pair.Key, pair.Value);
            }
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in delta.Records)
        {
            var key = GetRequiredStorageKey(entity);
            if (!seen.Add(key) || entity.Envelope is null || entity.Envelope.RevisionTimestampUtcMicroseconds <= 0
                || ReadMetadata(entity).HasPendingMutation)
                throw new InvalidDataException("Invalid remote delta.");
            remote[key] = entity;
        }
        if (remote.Count > _policy.MaximumSynchronizationScanItems) throw new InvalidDataException("Remote delta exceeds the record bound.");
        _nextCompositionCursor = delta.Cursor;
        return remote;
    }
}
