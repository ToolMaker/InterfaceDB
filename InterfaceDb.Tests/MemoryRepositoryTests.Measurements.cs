// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class MemoryRepositoryTests
{
    [TestMethod]
    public async Task MeasureMemoryFootprintAndRecheckEveryLogicalKey()
    {
        bool measure = Environment.GetEnvironmentVariable("IDB_MEMORY_TIMINGS") == "1";
        int rows = measure ? 20_000 : 20;
        for (int run = 0; run < (measure ? 4 : 1); run++)
        {
            await using var provider = Build(new ServiceCollection().AddMemoryRepository<IEntry>("memory"));
            var db = Memory(provider);
            await db.InitializeAsync();
            await db.SaveAsync(new Entry { Code = "warm-up" });
            var baseline = measure ? GC.GetTotalMemory(true) : 0;
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < rows; i++)
                await db.SaveAsync(new Entry { Code = $"item-{i}", Amount = i, Tags = ["example", "value"] });
            var acknowledged = timer.Elapsed.TotalMilliseconds;
            var bytes = measure ? GC.GetTotalMemory(true) - baseline : 0;
            var status = Control(provider).Status;
            Assert.AreEqual(rows + 1, status.Records);
            int found = 0;
            await foreach (var item in db.QueryManyAsync(e => e.Code != "warm-up"))
            {
                var key = item.Envelope!.EnvelopeCacheKey;
                Assert.EndsWith("-0", key);
                var logical = await db.QueryFirstByStorageKeyAsync(key[..^2]);
                Assert.AreEqual(item.Amount, logical!.Amount);
                found++;
            }
            Assert.AreEqual(rows, found);
            if (measure)
                Console.WriteLine(FormattableString.Invariant(
                    $"MemoryFootprint {run} {rows} {bytes} {status.EncodedBytes} {acknowledged:F3}"));
        }
    }

    // The normal suite checks results. Opt in to longer comparative measurements on a quiet machine.
    // No speed threshold is used as a correctness assertion.
    [TestMethod]
    public async Task SaveAndReadWorkloadVerifiesAcknowledgementAndBackingData()
    {
        bool measure = Environment.GetEnvironmentVariable("IDB_MEMORY_TIMINGS") == "1";
        int writes = measure ? 200 : 5;
        int reads = measure ? 2_000 : 10;
        string[] modes = ["Direct", "MemoryOnly", "WriteThrough", "WriteBehind"];
        var policy = Notifying with { RaiseNotifications = false };
        // Two warm-up rounds followed by five measured rounds, rotating the run order.
        for (var run = 0; run < (measure ? 7 : 1); run++)
        {
            for (var attempt = 0; attempt < modes.Length; attempt++)
            {
                var label = modes[(attempt + run) % modes.Length];
                using var scratch = new Scratch();
                var services = label == "MemoryOnly"
                    ? new ServiceCollection().AddMemoryRepository<IEntry>("memory", storagePolicy: policy)
                    : Paired(scratch.Root, label == "Direct" ? MemoryWriteMode.WriteThrough : Enum.Parse<MemoryWriteMode>(label),
                        policy, stores: ["segment"]);
                await using var provider = Build(services);
                var direct = label == "Direct";
                var db = provider.GetInterfaceDbRepository<IEntry>(direct ? "segment" : "memory");
                var control = direct ? null : Control(provider);
                await db.InitializeAsync();
                await db.SaveAsync(new Entry { Code = "warm-up" });
                if (control is not null) await control.FlushAsync();
                Assert.IsNotNull(await db.SearchFirstAsync(e => e.Code == "warm-up"));
                var values = Enumerable.Range(0, writes).Select(i => new Entry
                    { Code = $"item-{i}", Amount = i, Tags = ["example", "value"] }).ToArray();
                var latency = new double[writes];
                var total = Stopwatch.StartNew();
                for (int i = 0; i < values.Length; i++)
                {
                    var start = Stopwatch.GetTimestamp();
                    await db.SaveAsync(values[i]);
                    latency[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                }
                var acknowledged = total.Elapsed.TotalMilliseconds;
                var backlog = control?.Status.PendingChanges ?? 0;
                if (control is not null) await control.FlushAsync();
                var drained = total.Elapsed.TotalMilliseconds;
                Array.Sort(latency);
                var found = 0L;
                total.Restart();
                for (int i = 0; i < reads; i++)
                {
                    var code = values[i % writes].Code;
                    var row = await db.SearchFirstAsync(item => item.Code == code);
                    found += row?.Amount ?? throw new AssertFailedException("Missing indexed record.");
                }
                var lookup = total.Elapsed.TotalMicroseconds / reads;
                Assert.AreEqual((long)reads * (writes - 1) / 2, found);
                if (label != "MemoryOnly")
                {
                    var rows = await provider.GetInterfaceDbRepository<IEntry>("segment").QueryManyAsync(e => e.Code != "warm-up").ToListAsync();
                    Assert.AreEqual(writes, rows.Count);
                    Assert.AreEqual(writes, rows.Select(row => row.Amount).Distinct().Count());
                    foreach (var row in rows)
                    {
                        Assert.AreEqual(values[row.Amount].Code, row.Code);
                        Assert.AreEqual(values[row.Amount].Envelope!.EnvelopeCacheKey, row.Envelope!.EnvelopeCacheKey);
                        Assert.AreEqual(values[row.Amount].Envelope!.RevisionTimestampUtcMicroseconds, row.Envelope!.RevisionTimestampUtcMicroseconds);
                        CollectionAssert.AreEqual(values[row.Amount].Tags, row.Tags);
                    }
                }
                if (measure)
                    Console.WriteLine(FormattableString.Invariant(
                        $"MemoryTiming {run} {label} {acknowledged:F3} {drained:F3} {backlog} {latency[writes / 2]:F2} {latency[(writes * 95 - 1) / 100]:F2} {lookup:F2}"));
            }
        }
    }
}
