// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files;

namespace InterfaceDB.Engine.Indexes;

// One pending reconciliation per placement. No row copies or queues of arbitrary length.
// The source remains authoritative across restarts, failed writes and lost replies.
internal sealed class PlacementDelivery : IDisposable
{
    private readonly PlacementPlan _plan;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _gate = new();
    private bool _closed;
    private bool _running;
    private bool _requested;
    internal PlacementDefinition Definition { get; }
    internal PlacementJournal Journal { get; }

    internal PlacementDelivery(PlacementDefinition item, string directory, PlacementPlan plan, IFilePublication? publication = null)
    {
        Definition = item;
        _plan = plan;
        static string Tag(string value) => $"{value.Length}:{value}";
        static string Endpoint(PlacementKey key) => Tag(key.Store) + Tag(key.Contract.FullName!)
            + Tag(key.Contract.Assembly.GetName().Name!);
        Journal = new(directory, Tag(item.Name) + Endpoint(item.Source) + Endpoint(item.Target), publication);
    }

    internal void RequestDelivery()
    {
        lock (_gate)
        {
            if (_closed) return;
            _requested = true;
            if (_running) return;
            _running = true;
            // Do not inherit a writer's request context or identity in the retry worker.
            ThreadPool.UnsafeQueueUserWorkItem(static item => _ = item.DrainAsync(), this, preferLocal: false);
        }
    }

    private async Task DrainAsync()
    {
        var token = _shutdown.Token;
        var delay = 25;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_closed) return;
                    _requested = false;
                }
                try
                {
                    var prerequisites = await _plan.PrepareAsync(Definition, token).ConfigureAwait(false);
                    await _plan.Resolve(Definition).RefreshAsync(token).ConfigureAwait(false);
                    await PlacementPlan.VerifyAsync(prerequisites, token).ConfigureAwait(false);
                    if (!Journal.Pending) return;
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    // Keep the durable intent. Explicit synchronization surfaces the original error.
                }
                delay = Math.Min(delay * 2, 5000);
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally
        {
            lock (_gate)
            {
                _running = false;
                if (_closed) _shutdown.Dispose();
                else if (_requested) RequestDelivery();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _shutdown.Cancel();
            if (!_running) _shutdown.Dispose();
        }
        Journal.Dispose();
    }
}
