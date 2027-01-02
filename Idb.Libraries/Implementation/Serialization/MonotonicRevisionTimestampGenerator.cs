// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Revisions;

/// <summary>Monotonic within this generator, including wall-clock rollback. Independent clocks are not globally unique.</summary>
public sealed class MonotonicRevisionTimestampGenerator(TimeProvider? timeProvider = null) : IRevisionTimestampGenerator
{
    private readonly MonotonicRevisionClock _clock = new(timeProvider);

    public long Next(long observedRevisionTimestampUtcMicroseconds)
        => _clock.Next(observedRevisionTimestampUtcMicroseconds);
}
