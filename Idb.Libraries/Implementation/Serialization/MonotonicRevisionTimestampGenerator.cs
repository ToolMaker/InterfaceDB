namespace InterfaceDB.Engine.Revisions;

/// <summary>Monotonic within this generator, including wall-clock rollback. Independent clocks are not globally unique.</summary>
public sealed class MonotonicRevisionTimestampGenerator(TimeProvider? timeProvider = null) : IRevisionTimestampGenerator
{
    private readonly MonotonicRevisionClock _clock = new(timeProvider);

    public long Next(long observedRevisionTimestampUtcMicroseconds)
        => _clock.Next(observedRevisionTimestampUtcMicroseconds);
}
