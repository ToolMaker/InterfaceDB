using Idb.Core.Revisions;
using Idb.Libraries.Abstractions.Services.Serialization;

namespace Idb.Libraries.Implementation.Serialization;

/// <summary>Monotonic within this generator, including wall-clock rollback. Independent clocks are not globally unique.</summary>
public sealed class MonotonicRevisionTimestampGenerator(TimeProvider? timeProvider = null) : IRevisionTimestampGenerator
{
    private readonly MonotonicRevisionClock _clock = new(timeProvider);

    public long Next(long observedRevisionTimestampUtcMicroseconds)
        => _clock.Next(observedRevisionTimestampUtcMicroseconds);
}
