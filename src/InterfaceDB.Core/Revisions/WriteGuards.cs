// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Revisions;

/// <summary>Acquire once before revision validation. Release after commit and publication.</summary>
internal sealed class WriteGuards
{
    // Remote sessions already hold a host lease and use only the revision logic.
    // Embedded writes share the same gate array for the lifetime of the coordinator.
    private readonly Lazy<SemaphoreSlim[]> _gates = new(static () =>
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray());

    /// <summary>Embedded providers exclusively own the raw store, including its one-writer-process lease.</summary>
    public async ValueTask<IDisposable> AcquireAsync(string key, CancellationToken token)
    {
        var stripes = _gates.Value;
        var gate = stripes[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)stripes.Length];
        await gate.WaitAsync(token).ConfigureAwait(false);
        return new SingleLease(gate);
    }

    /// <summary>Multiple keys acquire distinct gates in a stable order to avoid deadlocks.</summary>
    public async ValueTask<IDisposable> AcquireAsync(IEnumerable<string> keys, CancellationToken token)
    {
        var stripes = _gates.Value;
        var gates = keys.Select(k => (int)((uint)StringComparer.Ordinal.GetHashCode(k) % (uint)stripes.Length)).Distinct().Order().ToArray();
        var acquired = 0;
        try
        {
            for (; acquired < gates.Length; acquired++) await stripes[gates[acquired]].WaitAsync(token).ConfigureAwait(false);
            return new Lease(stripes, gates);
        }
        catch { for (var i = acquired - 1; i >= 0; i--) stripes[gates[i]].Release(); throw; }
    }

    public async ValueTask<IDisposable> AcquireMaintenanceAsync(CancellationToken token)
    {
        var stripes = _gates.Value;
        var indexes = Enumerable.Range(0, stripes.Length).ToArray();
        var acquired = 0;
        try
        {
            for (; acquired < indexes.Length; acquired++) await stripes[acquired].WaitAsync(token).ConfigureAwait(false);
            return new Lease(stripes, indexes);
        }
        catch { for (var i = acquired - 1; i >= 0; i--) stripes[i].Release(); throw; }
    }

    private sealed class SingleLease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    private sealed class Lease(SemaphoreSlim[] gates, int[] indexes) : IDisposable
    {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) for (var i = indexes.Length - 1; i >= 0; i--) gates[indexes[i]].Release(); }
    }
}
