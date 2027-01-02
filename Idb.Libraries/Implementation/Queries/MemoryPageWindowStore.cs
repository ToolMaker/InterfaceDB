// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories;

/// <summary>Process-local, absolute expiry and least-recently-used eviction. Bookmarks never move a shared cursor.</summary>
public sealed class MemoryPageWindowStore : IPageWindowStore, IDisposable
{
    private sealed record Entry(PageWindow Window, DateTimeOffset Deadline);
    private readonly Dictionary<Guid, LinkedListNode<Entry>> _byId = new();
    private readonly LinkedList<Entry> _age = new();
    private readonly Dictionary<string, Usage> _principals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Usage> _stores = new(StringComparer.Ordinal);
    private readonly Usage _total = new();
    private readonly PageWindowLimits _limits;
    private readonly TimeProvider _clock;
    private ITimer? _timer;
    private bool _disposed;
    private long _evictions, _expirations;
    private readonly object _gate = new();

    public MemoryPageWindowStore(PageWindowLimits? limits = null, TimeProvider? clock = null)
    {
        _limits = limits ?? new();
        _clock = clock ?? TimeProvider.System;
        if (_limits.Lifetime <= TimeSpan.Zero || _limits.Lifetime > TimeSpan.FromHours(24) ||
            new[] { _limits.Result, _limits.Principal, _limits.Store, _limits.Global }
                .Any(q => q is null || q.Windows < 1 || q.Bytes < 1 || q.Hits < 1))
            throw new ArgumentOutOfRangeException(nameof(limits));
    }

    public void Add(PageWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        var empty = new Usage();
        if (!empty.Fits(_limits.Result, window) || !empty.Fits(_limits.Principal, window)
            || !empty.Fits(_limits.Store, window) || !empty.Fits(_limits.Global, window))
            throw new QueryBudgetExceededException("The result exceeds the retained page budget. Narrow the query.");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_byId.ContainsKey(window.Id)) throw new InvalidOperationException("Duplicate window.");
            var now = _clock.GetUtcNow();
            bool pruned = false;
            while (true)
            {
                bool principalFull = _principals.TryGetValue(window.Principal, out var p) && !p.Fits(_limits.Principal, window);
                bool storeFull = _stores.TryGetValue(window.Store, out var s) && !s.Fits(_limits.Store, window);
                if (!principalFull && !storeFull && _total.Fits(_limits.Global, window)) break;
                if (!pruned)
                {
                    // Replaying an old bookmark moves it to the front of the
                    // recency order, but never extends its absolute lifetime.
                    DropExpired(now);
                    pruned = true;
                    continue;
                }
                var oldest = _age.First!;
                while (principalFull ? oldest.Value.Window.Principal != window.Principal
                    : storeFull && oldest.Value.Window.Store != window.Store) oldest = oldest.Next!;
                Drop(oldest);
                _evictions++;
            }
            if (_timer is null) StartExpiryTimer();
            _byId.Add(window.Id, _age.AddLast(new Entry(window, now + _limits.Lifetime)));
            AddUsage(_principals, window.Principal, window);
            AddUsage(_stores, window.Store, window);
            _total.Change(window, 1);
        }
    }

    private void StartExpiryTimer()
    {
        // The timer outlives this request. Never carry an ambient principal, DI scope
        // or the current page measurement into its background callback.
        var interval = TimeSpan.FromMilliseconds(Math.Clamp(_limits.Lifetime.TotalMilliseconds, 50, 30_000));
        using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
        _timer = _clock.CreateTimer(static state => ((MemoryPageWindowStore)state!).Expire(),
            this, interval, interval);
    }

    public PageWindow? Find(Guid id)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_byId.TryGetValue(id, out var node)) return null;
            if (node.Value.Deadline <= _clock.GetUtcNow())
            {
                Drop(node);
                _expirations++;
                return null;
            }
            _age.Remove(node);
            _age.AddLast(node);
            return node.Value.Window;
        }
    }

    public void Remove(Guid id)
    {
        lock (_gate) if (_byId.TryGetValue(id, out var node)) Drop(node);
    }

    public PageWindowStatistics Statistics
    {
        get
        {
            lock (_gate)
            {
                Expire();
                return new(_byId.Count, _total.Hits, _total.Bytes, _evictions, _expirations);
            }
        }
    }

    private void Expire()
    {
        lock (_gate)
        {
            DropExpired(_clock.GetUtcNow());
            if (_byId.Count == 0) { _timer?.Dispose(); _timer = null; }
        }
    }

    private void DropExpired(DateTimeOffset now)
    {
        for (var node = _age.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.Deadline <= now) { Drop(node); _expirations++; }
            node = next;
        }
    }

    private void Drop(LinkedListNode<Entry> node)
    {
        var window = node.Value.Window;
        _byId.Remove(window.Id);
        _age.Remove(node);
        if (_principals[window.Principal].Change(window, -1) == 0) _principals.Remove(window.Principal);
        if (_stores[window.Store].Change(window, -1) == 0) _stores.Remove(window.Store);
        _total.Change(window, -1);
    }

    private static void AddUsage(Dictionary<string, Usage> owners, string key, PageWindow window)
    {
        if (!owners.TryGetValue(key, out var usage)) owners.Add(key, usage = new());
        usage.Change(window, 1);
    }

    private sealed class Usage
    {
        internal long Hits, Bytes;
        private int _windows;
        internal bool Fits(PageQuota limit, PageWindow window) => _windows < limit.Windows &&
            Hits <= limit.Hits - window.HitCount && Bytes <= limit.Bytes - window.EstimatedBytes;
        internal int Change(PageWindow window, int delta)
        {
            Hits += delta * window.HitCount;
            Bytes += delta * window.EstimatedBytes;
            return _windows += delta;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
            while (_age.First is { } first) Drop(first);
        }
    }
}
