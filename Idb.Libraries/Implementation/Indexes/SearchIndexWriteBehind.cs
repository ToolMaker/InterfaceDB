// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Threading.Channels;

namespace InterfaceDB.Engine.Indexes;

/// <summary>
/// Coalesces mutation signals. Only the consumer snapshots committed data. No request
/// context or entity is captured by the worker, and publishers never wait for disk.
/// </summary>
internal sealed class SearchIndexWriteBehind : IAsyncDisposable
{
    private readonly Channel<byte> _pending = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        AllowSynchronousContinuations = false
    });
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _worker;

    internal SearchIndexWriteBehind(TimeSpan interval, Func<ValueTask> checkpoint, Action<Exception> onFailure)
    {
        Validate(interval);
        if (ExecutionContext.IsFlowSuppressed())
            _worker = Task.Run(() => RunAsync(interval, checkpoint, onFailure));
        else
        {
            using var flow = ExecutionContext.SuppressFlow();
            _worker = Task.Run(() => RunAsync(interval, checkpoint, onFailure));
        }
    }

    internal static void Validate(TimeSpan interval)
    {
        if (interval < TimeSpan.FromMilliseconds(1) || interval > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(interval), "The index write-behind interval must be between 1 ms and 1 day.");
    }

    internal void Signal() => _pending.Writer.TryWrite(0);

    private async Task RunAsync(TimeSpan interval, Func<ValueTask> checkpoint, Action<Exception> onFailure)
    {
        try
        {
            while (await _pending.Reader.WaitToReadAsync(_stopping.Token).ConfigureAwait(false))
            {
                await Task.Delay(interval, _stopping.Token).ConfigureAwait(false);
                // Claim the signal before taking the snapshot. A commit during the write
                // can put back exactly one signal, even for a very large batch.
                if (!_pending.Reader.TryRead(out _)) continue;
                try { await checkpoint().ConfigureAwait(false); }
                catch (Exception error) { onFailure(error); }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
    }

    // The owner drains its remaining dirty state after this worker has stopped.
    public async ValueTask DisposeAsync()
    {
        if (_pending.Writer.TryComplete()) _stopping.Cancel();
        await _worker.ConfigureAwait(false);
        _stopping.Dispose();
    }
}
