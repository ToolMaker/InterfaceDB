using Idb.Libraries.Abstractions.Services.Serialization;

namespace Idb.Libraries.Implementation.Serialization;

/// <summary>Opt-in strategy for competing read workloads. Reduces fan-out when the
/// thread pool is busy and runs sequentially under high memory load. Register
/// this stateless service once or use <see cref="Instance"/>.</summary>
public sealed class AdaptiveReadExecutionPolicy : IReadExecutionPolicy
{
    public static AdaptiveReadExecutionPolicy Instance { get; } = new();

    public int SelectDegree(in ReadWorkload workload)
        => workload.HighMemoryLoad ? 1 : workload.AvailableDegree;
}
