// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Reads;

// Competing repositories can use the same cores. Reserve additional workers only,
// never queue an operation or hold a reservation across a yield to application code.
internal sealed class ReadWorkerBudget(int processors)
{
    internal static ReadWorkerBudget Shared { get; } = new(Environment.ProcessorCount);
    private int _reserved;

    internal readonly struct Reservation(ReadWorkerBudget? owner, int extra) : IDisposable
    {
        internal int Degree => extra + 1;
        public void Dispose()
        {
            if (owner is not null) Interlocked.Add(ref owner._reserved, -extra);
        }
    }

    internal Reservation Acquire(ReadWorkKind kind, int count, int maximum, IReadExecutionPolicy? policy)
    {
        maximum = Math.Min(maximum, processors);
        if (maximum < 2) return default;
        // Unconfigured readers retain their existing fan-out without collecting
        // runtime metrics or contending on the opt-in shared worker budget.
        if (policy is null) return new(null, maximum - 1);
        ThreadPool.GetMaxThreads(out var workers, out _);
        ThreadPool.GetAvailableThreads(out var idle, out _);
        // Count the current caller once. Blocked workers are a conservative signal,
        // not a measurement of the operating system's CPU usage.
        var others = Math.Max(0, workers - idle - (Thread.CurrentThread.IsThreadPoolThread ? 1 : 0));
        var memory = GC.GetGCMemoryInfo();
        var pressure = memory.HighMemoryLoadThresholdBytes > 0
            && memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes;
        return Reserve(kind, count, maximum, policy, others, pressure);
    }

    internal Reservation Reserve(ReadWorkKind kind, int count, int maximum, IReadExecutionPolicy policy,
        int otherWorkers, bool highMemoryLoad)
    {
        maximum = Math.Min(maximum, processors);
        if (maximum < 2) return default;
        var available = Math.Clamp(processors - Math.Max(otherWorkers, Volatile.Read(ref _reserved)), 1, maximum);
        var workload = new ReadWorkload(kind, count, maximum, available, highMemoryLoad);
        var desired = policy.SelectDegree(in workload);
        var requested = Math.Clamp(desired, 1, maximum) - 1;
        while (requested > 0)
        {
            var held = Volatile.Read(ref _reserved);
            var extra = Math.Min(requested, processors - 1 - held);
            if (extra <= 0) break;
            if (Interlocked.CompareExchange(ref _reserved, held + extra, held) == held)
                return new(this, extra);
        }
        return default;
    }
}
