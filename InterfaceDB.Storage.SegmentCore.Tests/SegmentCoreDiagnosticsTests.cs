// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;

namespace InterfaceDB.Development.Tests.Storage.SegmentCore;

[TestClass]
public sealed class SegmentCoreDiagnosticsTests
{
    [TestMethod]
    public async Task OpenCheckpointAndIntegrity_EmitStandardMeterMeasurements()
    {
        using var root = new DiagnosticsTemporaryDirectory();
        var measurements = new ConcurrentBag<Measurement>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (string.Equals(
                    instrument.Meter.Name,
                    "InterfaceDB.Storage.SegmentCore",
                    StringComparison.Ordinal))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            measurements.Add(new Measurement(instrument.Name, FindTag(tags, "stage"), value)));
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            measurements.Add(new Measurement(
                instrument.Name,
                FindTag(tags, "operation") ?? FindTag(tags, "component"),
                value)));
        listener.Start();

        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, Options()))
        {
            await store.SaveAsync("diagnostic", new byte[] { 1, 2, 3, 4 });
            _ = await store.CheckpointAsync();
            var integrity = await store.VerifyIntegrityAsync();
            Assert.IsTrue(integrity.IsValid, string.Join(Environment.NewLine, integrity.Failures));
        }

        Assert.IsTrue(measurements.Any(static item =>
            item.Instrument == "interfacedb.segmentcore.open.stage.duration"
            && item.Dimension == "storage_format_manifest"
            && item.Value >= 0));
        Assert.IsTrue(measurements.Any(static item =>
            item.Instrument == "interfacedb.segmentcore.open.stage.duration"
            && item.Dimension == "transaction_wal"
            && item.Value >= 0));
        Assert.IsTrue(measurements.Any(static item =>
            item.Instrument == "interfacedb.segmentcore.operation.count"
            && item.Dimension == "open"
            && item.Value == 1));
        Assert.IsTrue(measurements.Any(static item =>
            item.Instrument == "interfacedb.segmentcore.operation.count"
            && item.Dimension == "checkpoint"
            && item.Value == 1));
        Assert.IsTrue(measurements.Any(static item =>
            item.Instrument == "interfacedb.segmentcore.operation.count"
            && item.Dimension == "integrity_verify"
            && item.Value == 1));
        Assert.IsTrue(measurements.Any(static item =>
            item.Instrument == "interfacedb.segmentcore.storage.bytes"
            && item.Dimension == "checkpoint"
            && item.Value > 0));
    }

    [TestMethod]
    [DoNotParallelize] // EventSource listeners observe every store in the process.
    [DataRow(ObjectLogDurabilityStrategy.ExplicitFlush, 1L)]
    [DataRow(ObjectLogDurabilityStrategy.WriteThrough, 2L)]
    public async Task MutationLog_ReportsActualCommitGrowthAndBarrier(
        ObjectLogDurabilityStrategy strategy, long expectedBarrier)
    {
        using var root = new DiagnosticsTemporaryDirectory();
        var options = Options();
        await using var store = await SegmentCoreStore.OpenAsync(root.Path, options with
        {
            LogOptions = options.LogOptions with { DurabilityStrategy = strategy }
        });
        var path = Directory.GetFiles(root.Path, "mutation-wal.idbwal", SearchOption.AllDirectories).Single();
        var before = new FileInfo(path).Length;
        using var trace = new MutationLogTrace();
        await using var transaction = await store.BeginTransactionAsync();
        await transaction.SaveAsync("first", new byte[] { 1, 2 });
        await transaction.SaveAsync("second", new byte[] { 3, 4 });
        await transaction.CommitAsync();

        var growth = new FileInfo(path).Length - before;
        Assert.IsGreaterThan(0L, growth);
        var events = trace.Events.ToArray();
        Assert.AreEqual(2, events.Length);
        Assert.AreEqual(("GrowingWrite", growth), events[0]);
        Assert.AreEqual(("Barrier", expectedBarrier), events[1]);
        CollectionAssert.AreEqual(new byte[] { 3, 4 }, await store.GetAsync("second"));
    }

    private sealed class MutationLogTrace : EventListener
    {
        public ConcurrentQueue<(string Name, long Value)> Events { get; } = new();

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "InterfaceDB-Storage-Phases")
                EnableEvents(eventSource, EventLevel.Verbose);
        }

        protected override void OnEventWritten(EventWrittenEventArgs data)
        {
            // File code 8 is the mutation WAL. Exclude data stripes and the participant journal.
            if (data.EventName is "GrowingWrite" or "Barrier" && data.Payload is [8L, long value, long _])
                Events.Enqueue((data.EventName, value));
        }
    }

    [TestMethod]
    public async Task ThrowingMeterListenerCannotChangeStoreLifecycleOrLeakOwnerLease()
    {
        using var root = new DiagnosticsTemporaryDirectory();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (string.Equals(
                    instrument.Meter.Name,
                    "InterfaceDB.Storage.SegmentCore",
                    StringComparison.Ordinal))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>(static (_, _, _, _) =>
            throw new InvalidOperationException("Injected diagnostics listener failure."));
        listener.SetMeasurementEventCallback<long>(static (_, _, _, _) =>
            throw new InvalidOperationException("Injected diagnostics listener failure."));
        listener.Start();

        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, Options()))
        {
            await store.SaveAsync("diagnostic", new byte[] { 1, 2, 3, 4 });
            _ = await store.CheckpointAsync();
        }

        await using (var reopened = await SegmentCoreStore.OpenAsync(root.Path, Options()))
        {
            CollectionAssert.AreEqual(
                new byte[] { 1, 2, 3, 4 },
                await reopened.GetAsync("diagnostic"));
        }

        await using var final = await SegmentCoreStore.OpenAsync(root.Path, Options());
        CollectionAssert.AreEqual(
            new byte[] { 1, 2, 3, 4 },
            await final.GetAsync("diagnostic"));
    }

    private static string? FindTag(
        ReadOnlySpan<KeyValuePair<string, object?>> tags,
        string name)
    {
        foreach (var tag in tags)
        {
            if (string.Equals(tag.Key, name, StringComparison.Ordinal))
            {
                return tag.Value as string;
            }
        }

        return null;
    }

    private static SegmentCoreOptions Options() => new()
    {
        TransactionProtocol = SegmentCoreTransactionProtocol.MutationWriteAheadLog,
        LogOptions = new StripedObjectLogProbeOptions
        {
            StripeCount = 2,
            DurabilityStrategy = ObjectLogDurabilityStrategy.ExplicitFlush
        }
    };

    private readonly record struct Measurement(string Instrument, string? Dimension, double Value);

    private sealed class DiagnosticsTemporaryDirectory : IDisposable
    {
        public DiagnosticsTemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "InterfaceDbSegmentCoreDiagnosticsTests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // Test cleanup must not hide a diagnostic assertion failure.
            }
        }
    }
}
