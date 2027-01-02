// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Caching;

/// <summary>
/// An in-process generation for a dataset whose owner coordinates every writer. Readers compare
/// Current before and after access. No monitor is held for I/O. After an unconfirmed change, replace
/// the tracker only after quiescing writers and recovering a known complete dataset.
/// </summary>
public sealed class CacheGeneration : ICacheGeneration
{
    private readonly object _gate = new();
    private Guid? _current = Guid.NewGuid();
    private int _writers;
    private bool _uncertain;

    public Guid? Current { get { lock (_gate) return _current; } }

    public ICacheChange BeginChange()
    {
        lock (_gate)
        {
            _current = null;
            _writers = checked(_writers + 1);
        }
        return new Change(this);
    }

    private void End(bool known)
    {
        lock (_gate)
        {
            _uncertain |= !known;
            if (--_writers == 0 && !_uncertain) _current = Guid.NewGuid();
        }
    }

    private sealed class Change(CacheGeneration owner) : ICacheChange
    {
        private CacheGeneration? _owner = owner;

        public void Complete() => Interlocked.Exchange(ref _owner, null)?.End(known: true);
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.End(known: false);
    }
}
