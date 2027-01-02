// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using InterfaceDB.Engine.Diagnostics;

namespace InterfaceDB.Repositories.Adapters.Embedded;

internal interface ILogMaintenancePolicy
{
    TimeSpan CheckpointInterval { get; }
    TimeSpan CompactionInterval { get; }
    int MinimumMutationsPerCheckpoint { get; }
    int MinimumMutationsPerCompaction { get; }
    bool EnableBackgroundMaintenance { get; }
    bool CheckpointOnDispose { get; }
    bool UseScheduler { get; }
}

// Shared progress and background cadence. Each provider still owns the work
// and reports compaction only when the new generation is actually published.
internal sealed class LogMaintenance(ILogMaintenancePolicy policy, IDatabaseTelemetry? telemetry, DatabaseComponent component)
{
    private Exception? _error;
    private long _checkpoint;
    private long _compaction;
    private long _lastCheckpoint;
    private long _lastCompaction;

    internal Exception? Error => Volatile.Read(ref _error);
    internal long SinceCheckpoint(long total) => Math.Max(0, total - Volatile.Read(ref _checkpoint));
    internal long SinceCompaction(long total) => Math.Max(0, total - Volatile.Read(ref _compaction));
    internal DateTimeOffset? LastCheckpoint => ToTimestamp(Volatile.Read(ref _lastCheckpoint));
    internal DateTimeOffset? LastCompaction => ToTimestamp(Volatile.Read(ref _lastCompaction));
    internal bool Enabled => policy.EnableBackgroundMaintenance;
    internal bool ShouldCheckpoint(long total) => policy.CheckpointOnDispose && SinceCheckpoint(total) > 0;

    internal void Checkpointed(long watermark)
    {
        Volatile.Write(ref _checkpoint, watermark);
        Volatile.Write(ref _lastCheckpoint, DateTimeOffset.UtcNow.UtcTicks);
        Volatile.Write(ref _error, null);
    }

    internal void Compacted(long watermark, bool published = true)
    {
        if (published)
        {
            Volatile.Write(ref _compaction, watermark);
            Volatile.Write(ref _lastCompaction, DateTimeOffset.UtcNow.UtcTicks);
            Checkpointed(watermark);
        }
        else Volatile.Write(ref _error, null);
    }

    private static DateTimeOffset? ToTimestamp(long utcTicks) =>
        utcTicks == 0 ? null : new DateTimeOffset(utcTicks, TimeSpan.Zero);


    internal async Task RunAsync(ILogRepositoryState state, Func<CancellationToken, ValueTask> checkpoint,
        Func<bool, CancellationToken, ValueTask> compact, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(policy.CheckpointInterval);
        var lastCompaction = Stopwatch.GetTimestamp();
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                var total = state.TotalMutations;
                if (SinceCheckpoint(total) >= policy.MinimumMutationsPerCheckpoint)
                    await checkpoint(cancellationToken).ConfigureAwait(false);

                if (policy.UseScheduler)
                    await compact(true, cancellationToken).ConfigureAwait(false);
                else if (Stopwatch.GetElapsedTime(lastCompaction) >= policy.CompactionInterval
                    && SinceCompaction(total) >= policy.MinimumMutationsPerCompaction)
                {
                    await compact(false, cancellationToken).ConfigureAwait(false);
                    lastCompaction = Stopwatch.GetTimestamp();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                Volatile.Write(ref _error, exception);
                DatabaseTelemetryScope.Start(telemetry, component, DatabaseOperation.Execute, log: true).Fail(exception);
            }
        }
    }
}
