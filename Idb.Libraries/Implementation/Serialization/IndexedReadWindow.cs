// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Serialization;

namespace InterfaceDB.Engine.Reads;

// Only expand search windows for small, independent reads. Track a high-water mark
// from the opening index and every newly admitted write. A large record permanently
// restores conservative batches until reopen, including after a rejected write.
internal sealed class IndexedReadWindow : IIndexedReadWindow
{
    private const int SmallRecordBytes = 4096;
    private readonly int _smallBatch;
    private int _largeRecords;
    internal IReadExecutionPolicy? ExecutionPolicy { get; }

    internal IndexedReadWindow(IParallelEnvelopeDecoder? decoder, IParallelEnvelopeLifecycle? lifecycle,
        int maxKeys, int concurrency, IReadExecutionPolicy? executionPolicy = null)
    {
        ExecutionPolicy = executionPolicy;
        Degree = decoder is { SupportsParallelReads: true } && lifecycle is { SupportsParallelReads: true }
            ? Math.Clamp(concurrency, 1, Math.Min(Environment.ProcessorCount, 8)) : 1;
        // Even the largest window targets at most 8 MiB of small encoded bodies.
        // The storage provider and hardware profile can ask for a smaller limit.
        _smallBatch = Math.Clamp(maxKeys, 1, 256 * Degree);
    }

    internal int Degree { get; }

    public int MaximumKeys => Degree > 1 && Volatile.Read(ref _largeRecords) == 0
        ? _smallBatch : Math.Min(64, _smallBatch);

    internal void ObserveSize(int bytes)
    {
        if (bytes > SmallRecordBytes) Volatile.Write(ref _largeRecords, 1);
    }

    internal bool CanParallelize(int count) => count >= 192 && count <= MaximumKeys && Degree > 1;

    internal ValueTask RunAsync(int count, Func<int, int, CancellationToken, ValueTask> work, CancellationToken token)
    {
        if (!CanParallelize(count)) return work(0, count, token);
        var maximum = Math.Min(Degree, count / 96);
        if (ExecutionPolicy is null) return RunParallelAsync(count, maximum, work, token);
        return RunEligibleAsync(count, maximum, work, token);
    }

    private async ValueTask RunEligibleAsync(int count, int maximum, Func<int, int, CancellationToken, ValueTask> work,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var reservation = ReadWorkerBudget.Shared.Acquire(ReadWorkKind.EnvelopeMaterialization,
            count, maximum, ExecutionPolicy);
        var parts = reservation.Degree;
        if (parts == 1)
        {
            await work(0, count, token).ConfigureAwait(false);
            return;
        }
        await RunParallelAsync(count, parts, work, token).ConfigureAwait(false);
    }

    private static ValueTask RunParallelAsync(int count, int parts, Func<int, int, CancellationToken, ValueTask> work,
        CancellationToken token)
        => new(Parallel.ForAsync(0, parts, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = parts },
            (part, ct) => work(part * count / parts, (part + 1) * count / parts, ct)));
}
