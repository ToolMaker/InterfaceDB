// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Adapters.Embedded;

/// <summary>
/// Retains the first prior location (including absence) per changed key and occupied
/// generation. Pin and resolve under the provider's visibility lock. Preserve under
/// its write lock, immediately before changing the live directory. Never store bytes.
/// </summary>
internal sealed class JournalVersions<T> where T : struct
{
    // Providers can hold a shared read lock when acquiring a view. This separate
    // short lock protects reader membership only, never file reads or durable writes.
    private readonly Lock _membership = new();
    private readonly HashSet<Generation> _active = [];
    private Generation? _current;
    private int _occupied;

    internal sealed class Generation
    {
        internal int Readers;
        internal Dictionary<string, T?>? Before;
    }

    internal Lease Pin()
    {
        lock (_membership)
        {
            // Sequential reads can reuse an unchanged, empty generation. Preserve
            // detaches it before ever recording a prior location.
            _current ??= new();
            if (_current.Readers++ == 0)
            {
                _active.Add(_current);
                Volatile.Write(ref _occupied, 1);
            }
            return new(this, _current);
        }
    }

    internal bool HasReaders => Volatile.Read(ref _occupied) != 0;

    internal void Preserve(string key, T? before)
    {
        lock (_membership)
        {
            _current = null;
            foreach (var view in _active)
                (view.Before ??= new(StringComparer.Ordinal)).TryAdd(key, before);
        }
    }

    private void Release(Generation view)
    {
        lock (_membership)
        {
            if (--view.Readers != 0) return;
            _active.Remove(view);
            if (_active.Count == 0) Volatile.Write(ref _occupied, 0);
        }
    }

    internal sealed class Lease(JournalVersions<T> owner, Generation generation) : IDisposable
    {
        private Generation? _generation = generation;
        private Generation Current => Volatile.Read(ref _generation) ?? throw new ObjectDisposedException(nameof(Lease));

        internal void ThrowIfDisposed() => _ = Current;

        internal bool TryGetOriginal(string key, out T? value)
        {
            value = null;
            return Current.Before is { } before && before.TryGetValue(key, out value);
        }

        internal bool TryGetValue(IReadOnlyDictionary<string, T> live, string key, out T value)
        {
            if (!TryGetOriginal(key, out var original)) return live.TryGetValue(key, out value);
            value = original.GetValueOrDefault();
            return original.HasValue;
        }

        internal IReadOnlyList<string> GetKeysSnapshot<TValue>(IReadOnlyDictionary<string, TValue> live)
        {
            if (Current.Before is not { } before) return live.Keys.ToArray();
            var keys = new List<string>(live.Count);
            foreach (var key in live.Keys)
                if (!before.ContainsKey(key)) keys.Add(key);
            foreach (var (key, previous) in before)
                if (previous.HasValue) keys.Add(key);
            return keys;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _generation, null) is { } view) owner.Release(view);
        }
    }
}
