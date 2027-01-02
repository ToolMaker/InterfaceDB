// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Networking.Routing.Bandwidth;

/// <summary>One connection's measurement history. The owning manager serializes changes
/// to this history with changes to its reservations.</summary>
public sealed class RelayMeter
{
    private readonly Direction _up;
    private readonly Direction _down;
    private readonly RelayBandwidthOptions _options;
    private readonly DateTimeOffset _registeredAt;
    private DateTimeOffset? _last;

    public RelayMeter(string id, long uploadCeilingKbps, long downloadCeilingKbps,
        RelayBandwidthOptions options, DateTimeOffset registeredAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(uploadCeilingKbps);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(downloadCeilingKbps);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _up = new(uploadCeilingKbps, options.LocalUploadKbps, options);
        _down = new(downloadCeilingKbps, options.LocalDownloadKbps, options);
        _options = options;
        _registeredAt = registeredAt;
        Session = new(id, Guid.NewGuid(), options.MinimumWindow, options.MaximumAge);
    }

    public RelaySession Session { get; }

    public bool Fresh(DateTimeOffset now) => _up.Fresh(now) && _down.Fresh(now);

    public RelayBandwidthStatus Inspect(DateTimeOffset now, long reservedUploadKbps, long reservedDownloadKbps) =>
        new(_last, _up.Inspect(now), _down.Inspect(now), reservedUploadKbps, reservedDownloadKbps);

    public RelayBandwidthStatus? Apply(RelayTrafficWindow window, DateTimeOffset now,
        long reservedUploadKbps, long reservedDownloadKbps)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentOutOfRangeException.ThrowIfNegative(reservedUploadKbps);
        ArgumentOutOfRangeException.ThrowIfNegative(reservedDownloadKbps);
        var options = _options;
        if (window.EndedAt > now || window.EndedAt <= (_last ?? _registeredAt) ||
            window.Duration < options.MinimumWindow || window.Duration > options.MaximumAge ||
            now - window.EndedAt >= options.MaximumAge) return null;
        // Corroboration requires distinct measurement intervals. Allow small differences
        // between the wall timestamp and the monotonic interval clock.
        if (window.EndedAt - (_last ?? _registeredAt) < window.Duration - TimeSpan.FromMilliseconds(1))
            return null;
        window.Upload.Validate();
        window.Download.Validate();
        var until = window.EndedAt + options.MaximumAge;
        _up.Update(window.Upload, window.Duration, now, until, reservedUploadKbps);
        _down.Update(window.Download, window.Duration, now, until, reservedDownloadKbps);
        _last = window.EndedAt;
        return Inspect(now, reservedUploadKbps, reservedDownloadKbps);
    }

    private sealed class Direction(long ceiling, long localReserve, RelayBandwidthOptions options)
    {
        private long _delivered;
        private long _lowest;
        private int _wins;
        private bool _congested;
        private DateTimeOffset? _until;
        public long Budget { get; private set; }

        public bool Fresh(DateTimeOffset now) => _until > now;
        public DirectionBandwidth Inspect(DateTimeOffset now) =>
            new(_delivered, Fresh(now) ? Budget : 0, _until, Fresh(now) ? _wins : 0, _congested);

        public void Update(RelayDelivery sample, TimeSpan duration, DateTimeOffset now, DateTimeOffset until, long reserved)
        {
            if (!Fresh(now))
            {
                Budget = 0;
                _wins = 0;
            }

            // 8 bits per byte and 10,000 ticks per millisecond. Bits/ms equals decimal kbps.
            var rate = (Int128)sample.Bytes * 80_000 / duration.Ticks;
            _delivered = rate > long.MaxValue ? long.MaxValue : (long)rate;
            var safe = (long)(_delivered * (1m - (decimal)options.HeadroomFraction));
            var offered = Math.Min(ceiling, Math.Max(0, safe - localReserve));
            var load = sample.Load;
            _congested = load.QueueDelay >= options.QueueDelayLimit || load.LossFraction >= options.LossLimit;
            if (_congested)
            {
                // Protect the host player's own traffic. A fresh run of clean windows is needed.
                Budget = 0;
                _wins = 0;
                _until = until;
                return;
            }

            if (offered < Budget && !load.Backlogged)
            {
                // A quiet link cannot renew unused headroom. If all currently reserved work
                // is arriving cleanly, keep that work without inferring additional capacity.
                if (reserved > 0 && _delivered - localReserve >= reserved)
                {
                    Budget = reserved;
                    _until = until;
                }
                _wins = 0;
                return;
            }
            _until = until;
            if (offered <= Budget)
            {
                Budget = offered;
                _wins = 0;
                return;
            }

            _lowest = _wins == 0 ? offered : Math.Min(_lowest, offered);
            if (++_wins < options.RecoveryWindows) return;
            Budget = _lowest;
            _wins = 0;
        }
    }
}
