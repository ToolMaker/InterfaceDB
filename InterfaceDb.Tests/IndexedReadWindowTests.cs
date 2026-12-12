using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Cache;
using Idb.Libraries.Implementation.Serialization;

namespace InterfaceDb.Tests;

[TestClass]
public sealed class IndexedReadWindowTests
{
    private sealed class Entry : IStoredContract<Entry>
    {
        public IObjectEnvelope<Entry>? Envelope => null;
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ScanReturnsRowsInOrderBeforeALaterDecodeFailureAndReleasesWorkers(bool allowParallel)
    {
        var cap = new Capability();
        var reads = 0;
        var pending = 0;
        var window = new IndexedReadWindow(cap, cap, 512, 4);
        var reader = new EnvelopeBatchReader<Entry, int>(window, new ObjectEnvelopeDictionary<Entry>(),
            (_, _) => throw new AssertFailedException("Scan must reuse the physical batch."),
            i => (i.ToString(), Array.Empty<byte>()),
            async (key, _, _, token) =>
            {
                Interlocked.Increment(ref reads);
                Interlocked.Increment(ref pending);
                try
                {
                    await Task.Yield();
                    token.ThrowIfCancellationRequested();
                    if (key == "400") throw new InvalidDataException(key);
                    return new FileObjectEnvelope<Entry> { EnvelopeCacheKey = key, VersionTag = "1" };
                }
                finally { Interlocked.Decrement(ref pending); }
            }, (_, _) => throw new AssertFailedException());
        static async IAsyncEnumerable<IReadOnlyList<int>> Physical()
        {
            await Task.Yield();
            yield return Enumerable.Range(0, 512).ToArray();
            throw new AssertFailedException("Should not request a second physical batch.");
        }

        await using var rows = reader.ScanAsync(Physical(), new Dictionary<string, IObjectEnvelope<Entry>>(),
            allowParallel, CancellationToken.None).GetAsyncEnumerator();
        for (var i = 0; i < 400; i++)
        {
            Assert.IsTrue(await rows.MoveNextAsync());
            Assert.AreEqual(i.ToString(), rows.Current.EnvelopeCacheKey);
            Assert.AreEqual(0, pending);
            if (i == 0 || !allowParallel) Assert.AreEqual(i + 1, reads);
        }
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await rows.MoveNextAsync());
        Assert.AreEqual("400", error.Message);
        Assert.AreEqual(0, pending);
    }

    [TestMethod]
    public void SparseWindowsOnlyNarrowLongIndependentReadsWithinConfiguredBounds()
    {
        const int maximum = 65536;
        Assert.AreEqual(4096, BulkReadWindow.WorkerSpan(4096));
        Assert.AreEqual(4 * 1024 * 1024, BulkReadWindow.WorkerSpan(16 * 1024 * 1024));
        Assert.AreEqual(maximum, BulkReadWindow.MaximumGap(maximum, false, 900000, 32));
        Assert.AreEqual(maximum, BulkReadWindow.MaximumGap(maximum, true, 900000, 31));
        Assert.AreEqual(maximum, BulkReadWindow.MaximumGap(maximum, true, 4096 * 32, 32));
        Assert.AreEqual(8192, BulkReadWindow.MaximumGap(maximum, true, 4096 * 32 + 1, 32));
        Assert.AreEqual(0, BulkReadWindow.MaximumGap(0, true, 900000, 32));
        Assert.AreEqual(2048, BulkReadWindow.MaximumGap(2048, true, 900000, 32));
    }

    private sealed class Capability(bool enabled = true) : IParallelEnvelopeLifecycle, IParallelEnvelopeDecoder
    {
        public bool SupportsParallelReads { get; } = enabled;
    }

    [TestMethod]
    public void BothCapabilitiesConcurrencyAndSizeMustPermitLargeWindows()
    {
        var enabled = new Capability();
        var disabled = new Capability(false);
        foreach (var window in new IndexedReadWindow[]
        {
            new(null, enabled, 1024, 8), new(enabled, null, 1024, 8),
            new(disabled, enabled, 1024, 8), new(enabled, disabled, 1024, 8),
            new(enabled, enabled, 1024, 1)
        })
        {
            Assert.AreEqual(64, window.MaximumKeys);
            Assert.IsFalse(window.CanParallelize(192));
        }
        var small = new IndexedReadWindow(enabled, enabled, 21, 2);
        Assert.AreEqual(21, small.MaximumKeys);
        var wide = new IndexedReadWindow(enabled, enabled, 8192, 16);
        Assert.AreEqual(Math.Min(Environment.ProcessorCount, 8), wide.Degree);
        wide.ObserveSize(4096);
        Assert.AreEqual(Environment.ProcessorCount > 1 ? 256 * wide.Degree : 64, wide.MaximumKeys);
        Assert.IsFalse(wide.CanParallelize(191));
        Assert.IsFalse(wide.CanParallelize(2049));
        wide.ObserveSize(4097);
        wide.ObserveSize(1);
        Assert.AreEqual(64, wide.MaximumKeys);
        Assert.IsFalse(wide.CanParallelize(192));
    }

    [TestMethod]
    public async Task EverySlotIsVisitedOnceAndACancelledBatchDoesNotPublishPartialResults()
    {
        var enabled = new Capability();
        var window = new IndexedReadWindow(enabled, enabled, 1024, 4);
        var slots = new int[997];
        await window.RunAsync(slots.Length, async (start, end, token) =>
        {
            await Task.Yield();
            for (var slot = start; slot < end; slot++)
                Interlocked.Increment(ref slots[slot]);
        }, default);
        Assert.IsTrue(slots.All(c => c == 1));
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await window.RunAsync(slots.Length, (_, _, token) =>
            {
                stop.Cancel();
                token.ThrowIfCancellationRequested();
                return ValueTask.CompletedTask;
            }, stop.Token));
    }
}
