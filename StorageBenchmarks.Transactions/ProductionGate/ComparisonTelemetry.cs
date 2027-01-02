// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Diagnostics.Metrics;
using InterfaceDB.Engine.Diagnostics;

namespace InterfaceDB.Development.Benchmarks.Transactions.ProductionGate;

// Use real in-process .NET listeners. The measured path includes the bounded production
// dispatcher. No network exporter runs, and no object contents are recorded.
internal sealed class ComparisonTelemetry : IAsyncDisposable
{
    private readonly MeterListener? _metrics;
    private readonly ActivityListener? _traces;
    private long _measurements, _spans, _checkpoints, _compactions;
    internal DatabaseTelemetry Source { get; }

    internal ComparisonTelemetry(ComparisonFeatures features, bool tcp = false)
    {
        if (features.Metrics)
        {
            _metrics = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == DatabaseTelemetry.SourceName &&
                        instrument.Name == "interfacedb.operation.completed")
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            _metrics.SetMeasurementEventCallback<long>((_, count, tags, _) =>
            {
                Interlocked.Add(ref _measurements, count);
                foreach (var tag in tags)
                {
                    if (tag.Key != "operation") continue;
                    if (tag.Value is nameof(DatabaseOperation.Checkpoint)) Interlocked.Add(ref _checkpoints, count);
                    if (tag.Value is nameof(DatabaseOperation.Compact)) Interlocked.Add(ref _compactions, count);
                    break;
                }
            });
            _metrics.Start();
        }
        if (features.Traces)
        {
            _traces = new ActivityListener
            {
                ShouldListenTo = source => source.Name == DatabaseTelemetry.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = _ => Interlocked.Increment(ref _spans)
            };
            ActivitySource.AddActivityListener(_traces);
        }
        Source = new(new()
        {
            Metrics = features.Metrics, Traces = features.Traces, TcpTraces = tcp,
            TraceSampleRatio = features.Traces ? 1 : 0,
            QueueCapacity = 16384, ShutdownTimeout = TimeSpan.FromSeconds(15)
        });
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Source.DisposeAsync();
            await Source.Completion.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            _metrics?.Dispose();
            _traces?.Dispose();
        }
    }

    internal object Verify()
    {
        if (Source.DroppedRecords != 0 || Source.ExportFailures != 0 || !Source.Completion.IsCompletedSuccessfully ||
            (_metrics is not null && _measurements == 0) || (_traces is not null && _spans == 0))
            throw new InvalidDataException($"Telemetry incomplete. Metrics {_measurements}, traces {_spans}, drops {Source.DroppedRecords}, failures {Source.ExportFailures}.");
        return new { Operations = _measurements, Traces = _spans, Checkpoints = _checkpoints,
            Compactions = _compactions, Source.DroppedRecords, Source.ExportFailures };
    }
}
