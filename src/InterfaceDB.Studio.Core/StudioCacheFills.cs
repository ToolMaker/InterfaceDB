// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Tools.Designer.Workspace;

/// <summary>Serialize misses on the same authorized key. Never share an identity, data or cancellation token.</summary>
internal interface IStudioCacheFills
{
    ValueTask<IDisposable> EnterAsync(StudioCacheKey key, CancellationToken token);
}

internal sealed class StudioCacheFills : IStudioCacheFills
{
    // Entries exist only while a request owns or is waiting on the key.
    private sealed class Slot
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private sealed class Lease(StudioCacheFills owner, StudioCacheKey key, Slot slot) : IDisposable
    {
        private StudioCacheFills? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Leave(key, slot, acquired: true);
    }

    private readonly Dictionary<StudioCacheKey, Slot> _active = [];

    public async ValueTask<IDisposable> EnterAsync(StudioCacheKey key, CancellationToken token)
    {
        Slot slot;
        lock (_active)
        {
            if (!_active.TryGetValue(key, out slot!)) _active.Add(key, slot = new());
            ++slot.Users;
        }
        try { await slot.Gate.WaitAsync(token).ConfigureAwait(false); }
        catch
        {
            Leave(key, slot, acquired: false);
            throw;
        }
        return new Lease(this, key, slot);
    }

    private void Leave(StudioCacheKey key, Slot slot, bool acquired)
    {
        if (acquired) slot.Gate.Release();
        lock (_active)
        {
            if (--slot.Users != 0) return;
            _active.Remove(key);
            slot.Gate.Dispose();
        }
    }
}
