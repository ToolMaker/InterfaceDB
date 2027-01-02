// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Records;

// One revocable observation can cover several pages without retaining their
// contents. Invalidating any page invalidates the entire observation.
public sealed class PageObservation
{
    private int _invalid;
    public bool IsValid => Volatile.Read(ref _invalid) == 0;
    public void Invalidate() => Volatile.Write(ref _invalid, 1);
}

// Immutable file offsets are valid identities for the life of these append-only
// files. Eviction removes the reference without recycling an active reader's page.
/// <summary>
/// A per-open, thread-safe cache. Pages belong to the file. Never mutate, recycle
/// or share them across files. Clear and eviction must invalidate observations.
/// </summary>
public interface IPageCache<T> where T : class
{
    bool TryGet(long offset, out T page);
    void Add(long offset, T page, int charge);
    /// <summary>Conservatively decline the observation unless this exact page stays resident.</summary>
    void Observe(long offset, T expected, PageObservation observation) => observation.Invalidate();
    int Bytes { get; }
    void Clear();
}

/// <summary>Create a new empty cache for each file. Never reuse a cache between opens or compaction generations.</summary>
public interface IPageCacheFactory
{
    IPageCache<T> Create<T>(int capacityBytes) where T : class;
}

public sealed class PageCacheFactory : IPageCacheFactory
{
    public static PageCacheFactory Default { get; } = new();
    public IPageCache<T> Create<T>(int capacityBytes) where T : class
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacityBytes);
        return new PageCache<T>(capacityBytes);
    }
}

internal sealed class PageCache<T>(int capacity) : IPageCache<T> where T : class
{
    private readonly record struct Entry(long Offset, T Page, int Charge);
    private readonly Dictionary<long, LinkedListNode<Entry>> _entries = [];
    private readonly LinkedList<Entry> _lru = new();
    private readonly Lock _sync = new();
    // Only journals opt in. At most one revocable observation per cached page.
    private Dictionary<long, PageObservation>? _observations;
    private int _bytes;
    public int Bytes { get { lock (_sync) return _bytes; } }

    public bool TryGet(long offset, out T page)
    {
        if (capacity != 0)
        {
            lock (_sync)
            {
                if (_entries.TryGetValue(offset, out var node))
                {
                    if (node != _lru.Last)
                    {
                        _lru.Remove(node);
                        _lru.AddLast(node);
                    }
                    page = node.Value.Page;
                    return true;
                }
            }
        }
        page = null!;
        return false;
    }

    public void Observe(long offset, T expected, PageObservation observation)
    {
        lock (_sync)
        {
            // A miss can race either eviction or another fill at the same offset.
            // Never certify different page instances, even at an immutable address.
            if (!_entries.TryGetValue(offset, out var node) || !ReferenceEquals(node.Value.Page, expected))
            {
                observation.Invalidate();
                return;
            }
            _observations ??= [];
            if (_observations.TryGetValue(offset, out var prior) && !ReferenceEquals(prior, observation))
                prior.Invalidate();
            _observations[offset] = observation;
        }
    }

    public void Add(long offset, T page, int charge)
    {
        if (charge > capacity) return;
        lock (_sync)
        {
            // Concurrent misses can fetch the same immutable page. Charge once.
            if (_entries.ContainsKey(offset)) return;
            while (_bytes + charge > capacity)
            {
                var first = _lru.First!;
                if (_observations is not null && _observations.Remove(first.Value.Offset, out var observation))
                    observation.Invalidate();
                _entries.Remove(first.Value.Offset);
                _bytes -= first.Value.Charge;
                _lru.RemoveFirst();
            }
            _entries.Add(offset, _lru.AddLast(new Entry(offset, page, charge)));
            _bytes += charge;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            if (_observations is not null)
            {
                foreach (var observation in _observations.Values) observation.Invalidate();
                _observations.Clear();
            }
            _entries.Clear();
            _lru.Clear();
            _bytes = 0;
        }
    }
}
