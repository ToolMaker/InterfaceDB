// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text.Json;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Serialization;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class ReadExecutionPolicyTests
{
    private const ReadWorkKind Decode = ReadWorkKind.EnvelopeMaterialization;
    private static readonly IReadExecutionPolicy Adaptive = AdaptiveReadExecutionPolicy.Instance;

    private sealed class Strategy(int degree) : IReadExecutionPolicy
    {
        public ReadWorkload? Last { get; private set; }
        public int SelectDegree(in ReadWorkload workload)
        {
            Last = workload;
            return degree;
        }
    }

    [TestMethod]
    [DataRow(4, 0, false, 4)]
    [DataRow(4, 2, false, 2)]
    [DataRow(4, 8, false, 1)]
    [DataRow(4, 0, true, 1)]
    [DataRow(1, 0, false, 1)]
    public void AdaptiveStrategyRespectsWorkerAndMemoryPressure(int processors, int others, bool pressure, int expected)
    {
        var budget = new ReadWorkerBudget(processors);
        using var lease = budget.Reserve(Decode, 512, 8, Adaptive, others, pressure);
        Assert.AreEqual(expected, lease.Degree);
    }

    [TestMethod]
    public void UnconfiguredReadsKeepTheExistingDegreeEvenWhenTheOptInBudgetIsBusy()
    {
        Assert.IsNull(StoragePolicy.Default.ReadExecutionPolicy);
        var budget = new ReadWorkerBudget(4);
        using var held = budget.Reserve(Decode, 512, 4, Adaptive, 0, false);
        using var normal = budget.Acquire(Decode, 512, 8, null);
        using var other = budget.Reserve(Decode, 512, 4, Adaptive, 0, false);
        Assert.AreEqual(4, normal.Degree);
        Assert.AreEqual(1, other.Degree);
    }

    [TestMethod]
    public void StrategyCannotRaiseTheWindowLimitOrTakeWorkersFromAnotherRepository()
    {
        var budget = new ReadWorkerBudget(4);
        var high = new Strategy(int.MaxValue);
        using (var first = budget.Reserve(Decode, 192, 2, high, 0, false))
        {
            Assert.AreEqual(2, first.Degree);
            Assert.AreEqual(new ReadWorkload(Decode, 192, 2, 2, false), high.Last);
            using var other = budget.Reserve(ReadWorkKind.IndexedTextFilter, 32000, 8, high, 0, false);
            Assert.AreEqual(3, other.Degree);
            Assert.AreEqual(new ReadWorkload(ReadWorkKind.IndexedTextFilter, 32000, 4, 3, false), high.Last);
            using var nested = budget.Reserve(Decode, 512, 4, high, 0, false);
            Assert.AreEqual(1, nested.Degree);
        }
        using var single = budget.Reserve(Decode, 512, 4, new Strategy(int.MinValue), 0, false);
        Assert.AreEqual(1, single.Degree);
        using var fresh = budget.Reserve(Decode, 512, 4, Adaptive, 0, false);
        Assert.AreEqual(4, fresh.Degree);
    }

    [TestMethod]
    public async Task RacingReadersNeverBlockOrOversubscribeAndReleaseAfterFailure()
    {
        var budget = new ReadWorkerBudget(5);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var extra = 0;
        var remaining = 32;
        var readers = Enumerable.Range(0, remaining).Select(async i =>
        {
            await start.Task;
            try
            {
                using var reservation = budget.Reserve(Decode, 384, 3, Adaptive, 0, false);
                Interlocked.Add(ref extra, reservation.Degree - 1);
                if (Interlocked.Decrement(ref remaining) == 0) allStarted.SetResult();
                await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (i % 2 == 0) throw new IOException("Synthetic failure");
            }
            catch (IOException) { }
        }).ToArray();
        start.SetResult();
        await Task.WhenAll(readers);
        Assert.AreEqual(4, extra);
        using var fresh = budget.Reserve(Decode, 512, 5, Adaptive, 0, false);
        Assert.AreEqual(5, fresh.Degree);
    }

    [TestMethod]
    public void StorageSettingsDoNotSerializeAnApplicationStrategy()
    {
        var policy = StoragePolicy.Default with { ReadExecutionPolicy = new Strategy(1), MaxReadConcurrency = 3 };
        var json = JsonSerializer.Serialize(policy);
        Assert.IsFalse(json.Contains(nameof(StoragePolicy.ReadExecutionPolicy), StringComparison.Ordinal));
        var copy = JsonSerializer.Deserialize<StoragePolicy>(json)!;
        Assert.IsNull(copy.ReadExecutionPolicy);
        Assert.AreEqual(3, copy.MaxReadConcurrency);
    }

    private sealed class Capability : IParallelEnvelopeLifecycle, IParallelEnvelopeDecoder
    {
        public bool SupportsParallelReads => true;
    }

    [TestMethod]
    public async Task StrategyRunsOnlyForSafeWindowsAndCanSelectOneWorker()
    {
        var policy = new Strategy(1);
        var cap = new Capability();
        var window = new IndexedReadWindow(cap, cap, 1024, 4, policy);
        var calls = 0;
        ValueTask Visit(int start, int end, CancellationToken token)
        {
            Assert.AreEqual(0, start);
            Assert.IsTrue(end is 191 or 384);
            Interlocked.Increment(ref calls);
            return default;
        }
        await window.RunAsync(191, Visit, default);
        await new IndexedReadWindow(null, cap, 1024, 4, policy).RunAsync(384, Visit, default);
        Assert.IsNull(policy.Last);
        await window.RunAsync(384, Visit, default);
        Assert.AreEqual(3, calls);
        if (Environment.ProcessorCount > 1)
        {
            Assert.AreEqual(384, policy.Last?.ItemCount);
            Assert.AreEqual(Decode, policy.Last?.Kind);
        }
        var large = new Strategy(int.MaxValue);
        var limited = new IndexedReadWindow(cap, cap, 1024, 4, large);
        limited.ObserveSize(4097);
        await limited.RunAsync(384, Visit, default);
        Assert.IsNull(large.Last);
    }
}
