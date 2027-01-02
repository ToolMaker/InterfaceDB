// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;
using InterfaceDB.Repositories.Adapters.Embedded;
using LocationLease = InterfaceDB.Repositories.Adapters.Embedded.JournalVersions<InterfaceDB.Engine.Storage.SegmentCore.ObjectLog.StripedObjectLogRecordAddress>.Lease;

namespace InterfaceDB.Engine.Storage.SegmentCore;

/// <summary>
/// A mutable overlay over either an in-memory or paged checkpoint. SegmentCore's visibility lock
/// supplies synchronization, so this map avoids a second concurrent-dictionary copy at reopen.
/// </summary>
internal sealed class PrimaryIndexMap :
    IReadOnlyDictionary<string, StripedObjectLogRecordAddress>,
    IDisposable
{
    private IReadOnlyDictionary<string, StripedObjectLogRecordAddress> _basis;
    private readonly Dictionary<string, OverlayChange> _changes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StripedObjectLogRecordAddress> _deletions = new(StringComparer.Ordinal);
    private JournalVersions<StripedObjectLogRecordAddress>? _journalVersions;
    private int _count;
    private int _disposed;

    public PrimaryIndexMap(IReadOnlyDictionary<string, StripedObjectLogRecordAddress>? basis = null)
    {
        _basis = basis ?? new Dictionary<string, StripedObjectLogRecordAddress>(StringComparer.Ordinal);
        _count = _basis.Count;
    }

    public int Count => _count;

    public bool IsPaged => _basis is IPagedPrimaryIndexView { IsPaged: true };

    // At open, the overlay contains exactly the final state of each key replayed
    // after the loaded checkpoint, including deletions of keys in the base.
    internal void CopyReplayChangesTo(Dictionary<string, PrimaryIndexChange> pending)
    {
        pending.EnsureCapacity(_changes.Count);
        foreach (var (key, change) in _changes)
        {
            pending.Add(key, new PrimaryIndexChange(change.IsDelete, change.Address));
        }
    }

    internal void Rebase(IReadOnlyDictionary<string, StripedObjectLogRecordAddress> basis,
        IReadOnlyDictionary<string, PrimaryIndexChange> changesAfterCapture)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var previous = _basis;
        _basis = basis;
        _changes.Clear();
        _count = basis.Count;
        foreach (var pair in changesAfterCapture)
        {
            if (pair.Value.IsDelete) TryRemove(pair.Key, out _);
            else Set(pair.Key, pair.Value.Address);
        }
        if (!ReferenceEquals(previous, basis) && previous is IDisposable disposable) disposable.Dispose();
    }

    public IEnumerable<string> Keys => this.Select(static pair => pair.Key);

    public IEnumerable<StripedObjectLogRecordAddress> Values => this.Select(static pair => pair.Value);

    public StripedObjectLogRecordAddress this[string key]
    {
        get => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException();
        set => Set(key, value);
    }

    public bool ContainsKey(string key) => TryGetValue(key, out _);

    internal LocationLease PinJournalVersion() => LazyInitializer.EnsureInitialized(ref _journalVersions).Pin();

    // Resolve once, including for a paged index. Publication needs the latest LSN
    // even for a tombstone, but a reader pinned before a reinsert must see absence.
    internal bool TryGetAddressForMutation(string key, out StripedObjectLogRecordAddress value)
    {
        var deleted = _deletions.TryGetValue(key, out value);
        var found = deleted || TryGetValue(key, out value);
        if (_journalVersions is { HasReaders: true } readers)
            readers.Preserve(key, found && !deleted ? value : null);
        return found;
    }

    internal bool RecordDeletion(string key, StripedObjectLogRecordAddress tombstone)
    {
        var removed = TryRemove(key, out _);
        _deletions[key] = tombstone;
        return removed;
    }

    internal void RetireDeletionMarkers(IReadOnlyList<ObjectLogWritePosition> positions)
    {
        // Capture drained all mutations admitted before these stripe positions. Only
        // newer tombstones can still race an outstanding publication continuation.
        foreach (var pair in _deletions.ToArray())
            if (pair.Value.Address.Lsn <= positions[pair.Value.Stripe].LastLsn)
                _deletions.Remove(pair.Key);
    }

    public bool TryGetValue(string key, out StripedObjectLogRecordAddress value)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_changes.TryGetValue(key, out var change))
        {
            value = change.Address;
            return !change.IsDelete;
        }

        return _basis.TryGetValue(key, out value);
    }

    internal static bool IsBatchSize(int count) => count is >= 192 and <= 4096;

    // The caller holds the same visibility lock for the full resolution. Older
    // checkpoint layers only see keys that were neither updated nor deleted above.
    internal int ResolveMany(IReadOnlyList<string> keys, Span<PhysicalRead> output, CancellationToken token,
        LocationLease? view = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var count = 0;
        if (!IsBatchSize(keys.Count) || _basis is not IPagedPrimaryIndexView { IsPaged: true } paged)
        {
            foreach (var key in keys)
            {
                token.ThrowIfCancellationRequested();
                ArgumentException.ThrowIfNullOrWhiteSpace(key);
                if (view is null ? TryGetValue(key, out var locator) : view.TryGetValue(this, key, out locator))
                    output[count++] = new(key, locator);
            }
            return count;
        }

        var pending = ArrayPool<string>.Shared.Rent(keys.Count);
        try
        {
            var remaining = 0;
            foreach (var key in keys)
            {
                token.ThrowIfCancellationRequested();
                ArgumentException.ThrowIfNullOrWhiteSpace(key);
                if (view is not null && view.TryGetOriginal(key, out var prior))
                {
                    if (prior.HasValue) output[count++] = new(key, prior.Value);
                }
                else if (!_changes.TryGetValue(key, out var change)) pending[remaining++] = key;
                else if (!change.IsDelete) output[count++] = new(key, change.Address);
            }
            return count + paged.ResolveMany(pending.AsSpan(0, remaining), output[count..], token);
        }
        finally { ArrayPool<string>.Shared.Return(pending, clearArray: true); }
    }

    public bool TryAdd(string key, StripedObjectLogRecordAddress value)
    {
        if (ContainsKey(key))
        {
            return false;
        }

        Set(key, value);
        return true;
    }

    public bool TryUpdate(
        string key,
        StripedObjectLogRecordAddress value,
        StripedObjectLogRecordAddress comparisonValue)
    {
        if (!TryGetValue(key, out var current) || current != comparisonValue)
        {
            return false;
        }

        Set(key, value);
        return true;
    }

    public bool TryRemove(string key, out StripedObjectLogRecordAddress value)
    {
        if (!TryGetValue(key, out value))
        {
            return false;
        }

        RemoveKnown(key);
        return true;
    }

    public bool Remove(string key, StripedObjectLogRecordAddress comparisonValue)
    {
        if (!TryGetValue(key, out var current) || current != comparisonValue)
        {
            return false;
        }

        RemoveKnown(key);
        return true;
    }

    public IEnumerator<KeyValuePair<string, StripedObjectLogRecordAddress>> GetEnumerator()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        foreach (var pair in _basis)
        {
            if (!_changes.TryGetValue(pair.Key, out var change))
            {
                yield return pair;
            }
            else if (!change.IsDelete)
            {
                yield return new KeyValuePair<string, StripedObjectLogRecordAddress>(pair.Key, change.Address);
            }
        }

        foreach (var pair in _changes)
        {
            if (!pair.Value.IsDelete && !pair.Value.ExistedInBasis)
            {
                yield return new KeyValuePair<string, StripedObjectLogRecordAddress>(
                    pair.Key,
                    pair.Value.Address);
            }
        }
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _basis is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private void Set(string key, StripedObjectLogRecordAddress value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var hasChange = _changes.TryGetValue(key, out var previous);
        var existedInBasis = hasChange ? previous.ExistedInBasis : _basis.ContainsKey(key);
        var exists = hasChange ? !previous.IsDelete : existedInBasis;
        _changes[key] = new OverlayChange(false, value, existedInBasis);
        _deletions.Remove(key);
        if (!exists)
        {
            _count++;
        }
    }

    private void RemoveKnown(string key)
    {
        var existedInBasis = _changes.TryGetValue(key, out var previous)
            ? previous.ExistedInBasis
            : _basis.ContainsKey(key);
        if (existedInBasis)
        {
            _changes[key] = new OverlayChange(true, default, true);
        }
        else
        {
            _changes.Remove(key);
        }

        _count--;
    }

    private readonly record struct OverlayChange(
        bool IsDelete,
        StripedObjectLogRecordAddress Address,
        bool ExistedInBasis);
}
