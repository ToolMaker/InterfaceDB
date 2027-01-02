// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Threading.Channels;

namespace InterfaceDB.Repositories.Resilient;

internal readonly record struct BackgroundRequestOutcome(bool RetryNeeded, bool StopPass);

// Per-repository state for one consumer and concurrent producers. The queue
// determines the order, the set coalesces keys. Both keep the same references.
// Expected O(1) per request, O(limit) space. Never hold the lock during I/O.
internal sealed class SynchronizationRequests(int maximumKeys)
{
    private readonly Queue<string> _order = new();
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private bool _scan;

    internal void Request(string? key)
    {
        lock (_pending)
        {
            if (_scan) return;
            if (key is null || (_pending.Count >= maximumKeys && !_pending.Contains(key)))
                _scan = true;
            else if (_pending.Add(key))
                _order.Enqueue(key);
        }
    }

    private int BeginPass()
    {
        lock (_pending)
        {
            if (!_scan) return _order.Count;
            // A full scan absorbs earlier work. Clear O(pending) references
            // once, on the consumer. A later edit will queue a fresh request.
            _scan = false;
            _pending.Clear();
            _order.Clear();
            return -1;
        }
    }

    private string? Take()
    {
        lock (_pending)
        {
            if (_scan || !_order.TryDequeue(out var key)) return null;
            _pending.Remove(key);
            return key;
        }
    }

    private bool HasWork
    {
        get { lock (_pending) return _scan || _order.Count != 0; }
    }

    // Bound a pass to the work present at entry. An edit of the same key
    // during synchronization and a retry both belong to the next pass.
    internal async ValueTask<bool> ProcessPassAsync(
        Func<string?, CancellationToken, ValueTask<BackgroundRequestOutcome>> synchronize,
        CancellationToken token)
    {
        var count = BeginPass();
        if (count < 0)
        {
            var result = await synchronize(null, token).ConfigureAwait(false);
            if (result.RetryNeeded) Request(null);
            return result.RetryNeeded;
        }

        var retry = false;
        for (var i = 0; i < count && Take() is { } key; i++)
        {
            token.ThrowIfCancellationRequested();
            var outcome = await synchronize(key, token).ConfigureAwait(false);
            if (outcome.RetryNeeded)
            {
                retry = true;
                Request(key);
            }
            // An endpoint outage must leave unattempted keys in the queue.
            if (outcome.StopPass) break;
        }
        return retry;
    }

    internal async Task RunAsync(Channel<byte> signal, TimeSpan retryDelay,
        Func<string?, CancellationToken, ValueTask<BackgroundRequestOutcome>> synchronize,
        CancellationToken token)
    {
        var retry = new RepositoryRetryBackoff(retryDelay);
        try
        {
            while (await signal.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (signal.Reader.TryRead(out _)) { }
                if (await ProcessPassAsync(synchronize, token).ConfigureAwait(false))
                    await Task.Delay(retry.NextDelay(), token).ConfigureAwait(false);
                else retry.Reset();
                if (HasWork) signal.Writer.TryWrite(0);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
