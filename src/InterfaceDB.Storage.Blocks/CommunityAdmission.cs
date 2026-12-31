namespace InterfaceDB.Engine.Storage.Titan;

/// <summary>Admission precedes the read slot, write queue or writer semaphore.</summary>
internal interface IBlockAdmission : IDisposable
{
    ValueTask WaitAsync(CancellationToken token);
    ValueTask EnterWriteAsync(CancellationToken token);
    void LeaveWrite();
    AdmissionStatistics Statistics { get; }
}

/// <summary>
/// A busy session alternates between admitting work and resting. At the boundary,
/// stop new writes, drain the already admitted group and keep reads available
/// during the drain. Account for this work before starting the shared timer.
/// </summary>
internal sealed class CommunityAdmission(TimeProvider clock) : IBlockAdmission
{
    private readonly Lock _sync = new();
    private readonly long _quantum = Math.Max(1, clock.TimestampFrequency / 64);
    private readonly CancellationTokenSource _close = new();
    private long _end = long.MinValue;
    private long _pauses, _deferred, _pausedTicks;
    private int _writers;
    private TaskCompletionSource? _resume;
    private bool _closed;

    public AdmissionStatistics Statistics
    {
        get
        {
            lock (_sync)
                return new(_pauses, _deferred, clock.GetElapsedTime(0, _pausedTicks));
        }
    }

    public ValueTask WaitAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (clock.GetTimestamp() < Volatile.Read(ref _end) || Volatile.Read(ref _writers) != 0)
            return ValueTask.CompletedTask;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_writers != 0) return ValueTask.CompletedTask;
            var pause = DelayIfDue();
            return pause is null ? ValueTask.CompletedTask : new(pause.WaitAsync(token));
        }
    }

    public async ValueTask EnterWriteAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task? pause;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                pause = DelayIfDue();
                if (pause is null)
                {
                    _writers++;
                    return;
                }
            }
            await pause.WaitAsync(token).ConfigureAwait(false);
        }
    }

    public void LeaveWrite()
    {
        lock (_sync)
        {
            if (--_writers == 0 && _resume is { } signal)
                _ = ResumeAsync(signal, clock.GetTimestamp());
        }
    }

    // Caller owns _sync. A wait is requested only by a real arrival.
    private Task? DelayIfDue()
    {
        var now = clock.GetTimestamp();
        if (now < _end) return null;
        if (_resume is not null)
        {
            _deferred++;
            return _resume.Task;
        }
        if (_end == long.MinValue || (_writers == 0 && now - _end >= 2 * _quantum))
        {
            Volatile.Write(ref _end, now + _quantum);
            return null;
        }

        // An inline continuation can consume an entire window while its peers
        // remain parked. Cancellation belongs to the caller, never to this timer.
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _resume = signal;
        _deferred++;
        if (_writers == 0) _ = ResumeAsync(signal, now);
        return signal.Task;
    }

    private async Task ResumeAsync(TaskCompletionSource signal, long closedAt)
    {
        try
        {
            var owed = Math.Min(_quantum + (closedAt - _end), 2 * _quantum);
            // Budget a small part of each cycle for waking the waiting callers.
            var target = owed * 9 / 10;
            var interval = TimeSpan.FromSeconds((double)target / clock.TimestampFrequency);
            await Task.Delay(interval, clock, _close.Token).ConfigureAwait(false);
            lock (_sync)
            {
                if (_closed) return;
                // Use actual timer resolution. Bound the adjustment so a suspended
                // process cannot bank a long unmetered interval.
                var now = clock.GetTimestamp();
                var elapsed = now - closedAt;
                _pausedTicks += elapsed;
                _pauses++;
                var correction = Math.Clamp(elapsed * 10 / 9 - owed, -_quantum / 2, _quantum);
                Volatile.Write(ref _end, now + _quantum + correction);
                _resume = null;
            }
            signal.TrySetResult();
        }
        catch (OperationCanceledException) when (_closed)
        {
            // Dispose has already released the waiters.
        }
        catch (Exception error)
        {
            lock (_sync) _resume = null;
            signal.TrySetException(error);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_closed) return;
            _closed = true;
            Volatile.Write(ref _end, long.MinValue);
            // Each operation independently rechecks store lifetime before I/O.
            _resume?.TrySetResult();
            _resume = null;
        }
        _close.Cancel();
        _close.Dispose();
    }
}
