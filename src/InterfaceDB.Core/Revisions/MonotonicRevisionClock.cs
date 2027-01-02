// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Revisions;

/// <summary>Monotonic within this generator, including wall-clock rollback. Independent clocks are not globally unique.</summary>
public sealed class MonotonicRevisionClock(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private long _last;

    public long Next(long observedRevisionTimestampUtcMicroseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(observedRevisionTimestampUtcMicroseconds);
        lock (_gate)
        {
            return _last = Math.Max((_clock.GetUtcNow().UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10,
                checked(Math.Max(_last, observedRevisionTimestampUtcMicroseconds) + 1));
        }
    }
}
