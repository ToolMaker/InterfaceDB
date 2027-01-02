// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Diagnostics;
using Metric = InterfaceDB.Development.Benchmarks.Transactions.ProductionGate.RepositorySqlComparison.Metric;

namespace InterfaceDB.Development.Benchmarks.Transactions.ProductionGate;

public static partial class TypedTcpComparison
{
    // Two independently configured stores exercise the same calls. Only setup can
    // overlap. Every timed pair runs sequentially, reversing order on the next pair.
    private static async Task<object> RunPairAsync(string[] args)
    {
        using var stop = new CancellationTokenSource();
        var pair = new PairedMeasurements(stop.Token, UseJwt(args) ? "Subject" : "Shared");
        async Task<object> Run(bool projected)
        {
            try { return await RunCaseAsync(args, projected, pair); }
            catch { await stop.CancelAsync(); throw; }
        }
        var both = await Task.WhenAll(Run(false), Run(true));
        return new
        {
            Passed = true, Paired = true, WarmupPairs = PairedMeasurements.Warmups,
            Order = "Even zero-based pairs run opaque first. Odd pairs run protected first.",
            Opaque = both[0], Protected = both[1]
        };
    }

    private sealed class PairedMeasurements(CancellationToken stop, string scope)
    {
        internal const int Warmups = 32;
        private sealed class Slot
        {
            internal TaskCompletionSource<Func<Task>> Opaque { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource<Metric> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);

        public async Task<Metric> MeasureAsync(bool projected, string operation, int count, int records,
            int iterations, Func<Task> action)
        {
            var slot = _slots.GetOrAdd(operation, static _ => new Slot());
            if (!projected)
            {
                slot.Opaque.SetResult(action);
                return await slot.Result.Task.WaitAsync(stop);
            }

            var opaque = await slot.Opaque.Task.WaitAsync(stop);
            var left = new double[iterations];
            var right = new double[iterations];
            long leftBytes = 0, rightBytes = 0;
            for (var i = -Warmups; i < iterations; i++)
            {
                for (var offset = 0; offset < 2; offset++)
                {
                    var useProtected = ((i + offset) & 1) != 0;
                    var run = useProtected ? action : opaque;
                    if (i < 0) { await run(); continue; }
                    var before = GC.GetTotalAllocatedBytes(true);
                    long start = Stopwatch.GetTimestamp();
                    await run();
                    var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    var bytes = GC.GetTotalAllocatedBytes(true) - before;
                    if (useProtected) { right[i] = elapsed; rightBytes += bytes; }
                    else { left[i] = elapsed; leftBytes += bytes; }
                }
            }
            var a = Summarize(left, leftBytes);
            var b = Summarize(right, rightBytes);
            Console.WriteLine($"{operation} opaque {a.P50Ms:F3} ms, protected {b.P50Ms:F3} ms");
            slot.Result.SetResult(a);
            return b;

            Metric Summarize(double[] samples, long bytes)
            {
                var sorted = samples.Order().ToArray();
                double median = (sorted[(iterations - 1) / 2] + sorted[iterations / 2]) / 2;
                return new("TcpRepository", scope, operation, records, count, samples, bytes / (double)iterations,
                    median, sorted[(int)Math.Ceiling(iterations * .95) - 1], samples.Average());
            }
        }
    }
}
