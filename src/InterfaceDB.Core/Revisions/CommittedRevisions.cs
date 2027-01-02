// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;

namespace InterfaceDB.Engine.Revisions;

/// <summary>
/// Per-store revisions observed under exclusive store ownership. Callers hold the key's
/// write lease when publishing commits. Concurrent reads can only seed unknown keys.
/// </summary>
internal sealed class CommittedRevisions
{
    private int _observationsRetired;
    private readonly object _revisionCacheGate = new();
    private readonly ConcurrentDictionary<string, long> _committed = new(StringComparer.Ordinal);
    private readonly Queue<(string Key, long Stamp)> _missingRevisions = new();
    private long _missingRevisionSequence;

    internal int Count => _committed.Count;

    internal bool TryGet(string key, out long? revision)
    {
        var found = _committed.TryGetValue(key, out var value);
        revision = !found || value < 0 ? null : value;
        return found;
    }

    // Zero is reserved for new, unsaved objects. Only null represents a missing record.
    internal static long RequireStored(long revision)
        => revision > 0 ? revision : throw new InvalidDataException("A committed record must have a positive revision.");

    public void Committed(string key, long? revision)
    {
        lock (_revisionCacheGate)
        {
            if (revision is { } liveRevision)
            {
                // Live revisions scale with current records, as does the provider's primary
                // metadata. Do not evict an entire working set because it exceeds 4,096 keys.
                _committed[key] = RequireStored(liveRevision);
                return;
            }

            var stamp = -checked(++_missingRevisionSequence);
            _committed[key] = stamp;
            _missingRevisions.Enqueue((key, stamp));
            while (_missingRevisions.Count > 1024)
            {
                var retired = _missingRevisions.Dequeue();
                // A read begun before deletion must not seed a retired missing key.
                // After the first retirement only guarded, authoritative reads can seed
                // unknown entries. Current live entries remain valid under the write guard.
                if (_committed.TryGetValue(retired.Key, out var current) && current == retired.Stamp)
                {
                    _observationsRetired = 1;
                    _committed.TryRemove(retired.Key, out _);
                }
            }
        }
    }

    /// <summary>
    /// Seeds an unknown revision from an already materialized, key-validated committed envelope.
    /// A read may finish after a concurrent commit or delete; never replace an existing entry.
    /// </summary>
    public void ObserveCommittedRevision(string key, long revision)
    {
        RequireStored(revision);
        // A known key (including a tombstone) can only be updated under the writer's
        // guard. A stale read must never overwrite it, even after a concurrent removal.
        if (_committed.ContainsKey(key)) return;
        lock (_revisionCacheGate)
        {
            if (_observationsRetired == 0) _committed.TryAdd(key, revision);
        }
    }
}
