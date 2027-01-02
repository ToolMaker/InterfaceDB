// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Networking.Routing.Bandwidth;

/// <summary>One sampler per connection. Count unique bytes once, on delivery, across the
/// streams sharing the link. No payloads, addresses, packet inspection or test traffic.</summary>
public sealed class RelayTrafficSampler
{
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private long _start;
    private long _upload;
    private long _download;
    private bool _running;

    public RelayTrafficSampler(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _start = _clock.GetTimestamp();
    }

    /// <summary>Include newly acknowledged bytes only. A local socket write is not an acknowledgement.</summary>
    public void AcknowledgeUpload(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (_gate) _upload = checked(_upload + bytes);
    }

    public void ReceiveDownload(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (_gate) _download = checked(_download + bytes);
    }

    /// <summary>Close the current window and atomically start the next one. The caller controls
    /// cadence, for example once every 250 ms, independently of the route sweep.</summary>
    public RelayTrafficWindow Capture(RelayLoad upload = default, RelayLoad download = default)
    {
        lock (_gate)
        {
            if (_running) throw new InvalidOperationException("The sampling loop owns this measurement window.");
            return CaptureCore(upload, download);
        }
    }

    /// <summary>Optionally report counters at a cadence independent of route probes. Supply the
    /// transport's current pressure signals. The loop stops when the session is superseded or
    /// removed. Cancel and await at shutdown. Never run two loops on the same sampler.</summary>
    public async Task RunAsync(IRelayTrafficSink monitor, RelaySession session, TimeSpan interval,
        CancellationToken cancellationToken, Func<(RelayLoad Upload, RelayLoad Download)>? readLoad = null)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        if (interval < session.MinimumWindow || interval >= session.MaximumAge)
            throw new ArgumentOutOfRangeException(nameof(interval),
                "Sample at or above the minimum window and before the session's evidence expires.");
        await CollectAsync(interval, window => monitor.Report(session, window) || monitor.Inspect(session) is not null,
            cancellationToken, readLoad).ConfigureAwait(false);
    }

    /// <summary>Collect at a fixed cadence for a host-supplied sink. Return false from
    /// publish to stop. A sampler has exactly one owner of its measurement windows.</summary>
    public async Task CollectAsync(TimeSpan interval, Func<RelayTrafficWindow, bool> publish,
        CancellationToken cancellationToken, Func<(RelayLoad Upload, RelayLoad Download)>? readLoad = null)
    {
        ArgumentNullException.ThrowIfNull(publish);
        cancellationToken.ThrowIfCancellationRequested();
        using var timer = new PeriodicTimer(interval, _clock);
        lock (_gate)
        {
            if (_running) throw new InvalidOperationException("The sampling loop is already running.");
            _running = true;
        }
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                var load = readLoad?.Invoke() ?? default;
                RelayTrafficWindow window;
                lock (_gate) window = CaptureCore(load.Upload, load.Download);
                if (!publish(window)) return;
            }
        }
        finally
        {
            lock (_gate) _running = false;
        }
    }

    private RelayTrafficWindow CaptureCore(RelayLoad upload, RelayLoad download)
    {
        var end = _clock.GetTimestamp();
        var duration = _clock.GetElapsedTime(_start, end);
        if (duration <= TimeSpan.Zero) throw new InvalidOperationException("The measurement window has not advanced.");
        var window = new RelayTrafficWindow(_clock.GetUtcNow(), duration,
            new(_upload, upload), new(_download, download));
        window.Upload.Validate();
        window.Download.Validate();
        _start = end;
        _upload = _download = 0;
        return window;
    }
}
