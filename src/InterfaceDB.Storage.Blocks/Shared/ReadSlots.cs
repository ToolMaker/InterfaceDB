// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Records;

/// <summary>
/// Limits concurrent physical reads and keeps the file alive until the current
/// operations have released their slots. Never keep a slot across a yield or
/// a call to a protected reader, which may need its own slot.
/// </summary>
internal sealed class ReadSlots(int maximum)
{
    private readonly SemaphoreSlim _slots = new(maximum, maximum);
    private int _closing;

    internal bool IsClosing => Volatile.Read(ref _closing) != 0;

    internal async ValueTask<Lease> EnterAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(IsClosing, this);
        await _slots.WaitAsync(token).ConfigureAwait(false);
        if (!IsClosing) return new(_slots);
        _slots.Release();
        throw new ObjectDisposedException(nameof(ReadSlots));
    }

    // The caller holds the writer semaphore. Once every slot is accounted for,
    // no operation can still reach the handle. Release them so a caller racing
    // the first check in EnterAsync can wake up and observe the closing flag.
    internal async ValueTask CloseAsync()
    {
        Volatile.Write(ref _closing, 1);
        for (var i = 0; i < maximum; i++)
            await _slots.WaitAsync().ConfigureAwait(false);
        _slots.Release(maximum);
    }

    internal readonly struct Lease(SemaphoreSlim slots) : IDisposable
    {
        public void Dispose() => slots.Release();
    }
}
