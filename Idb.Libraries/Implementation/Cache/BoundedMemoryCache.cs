// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Caching;

/// <summary>One bounded LRU per result type. Private snapshots prevent caller changes from poisoning subsequent reads.</summary>
public sealed class BoundedMemoryCache<T> : ICache<T> where T : class
{
    private readonly TimeProvider _time;
    private readonly int _capacity;
    private readonly int _maxUnits;
    private readonly Func<T, T> _copy;
    private readonly Func<T, int> _weight;

    /// <summary>Supply a deep copy and a positive weight per entry. Use an identity copy only for immutable values.</summary>
    public BoundedMemoryCache(TimeProvider time, int capacity, int maxUnits, Func<T, T> copy, Func<T, int> weight)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxUnits);
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _capacity = capacity;
        _maxUnits = maxUnits;
        _copy = copy ?? throw new ArgumentNullException(nameof(copy));
        _weight = weight ?? throw new ArgumentNullException(nameof(weight));
    }

    private sealed record Entry(CacheKey Key, T Value, DateTimeOffset CapturedAt, long Stamp, TimeSpan Ttl, int Units);
    private readonly Dictionary<CacheKey, LinkedListNode<Entry>> _items = [];
    private readonly LinkedList<Entry> _order = [];
    private readonly object _gate = new();
    private int _units;

    public bool TryRead(CacheKey key, out T? value, out DateTimeOffset capturedAt)
    {
        Entry? hit = null;
        lock (_gate)
        {
            if (_items.TryGetValue(key, out var node))
            {
                var entry = node.Value;
                if (_time.GetElapsedTime(entry.Stamp) >= entry.Ttl) Remove(node);
                else
                {
                    _order.Remove(node);
                    _order.AddFirst(node);
                    hit = entry;
                }
            }
        }
        value = hit is null ? null : _copy(hit.Value);
        capturedAt = hit?.CapturedAt ?? default;
        return hit is not null;
    }

    public void Store(CacheKey key, T value, DateTimeOffset capturedAt, TimeSpan lifetime)
    {
        if (lifetime <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(lifetime));
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        var units = _weight(value);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(units);
        if (units > _maxUnits) { Invalidate(key); return; }
        var detached = _copy(value) ?? throw new InvalidOperationException("A cache copy cannot be null.");
        var entry = new Entry(key, detached, capturedAt, _time.GetTimestamp(), lifetime, units);
        lock (_gate)
        {
            if (_items.TryGetValue(key, out var old)) Remove(old);
            while (_items.Count >= _capacity || _units > _maxUnits - units) Remove(_order.Last!);
            _items.Add(key, _order.AddFirst(entry));
            _units += units;
        }
    }

    public void Invalidate(CacheKey key)
    {
        lock (_gate)
            if (_items.TryGetValue(key, out var node)) Remove(node);
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        _items.Remove(node.Value.Key);
        _order.Remove(node);
        _units -= node.Value.Units;
    }
}
