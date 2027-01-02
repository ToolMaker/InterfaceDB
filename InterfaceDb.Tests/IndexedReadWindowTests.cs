// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Serialization;

namespace InterfaceDB.Development.Tests.Repositories;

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

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MixedCacheHitsAndUnorderedReadsRespectOriginalSlotsAndConcurrentReplacements(bool duplicate)
    {
        var keys = Enumerable.Range(0, 512).Select(i => $"k{i}").ToArray();
        if (duplicate) keys[511] = keys[0];
        var cache = new ObjectEnvelopeDictionary<Entry>();
        var entries = Enumerable.Range(0, 512).Select(i => new FileObjectEnvelope<Entry>
        {
            EnvelopeCacheKey = $"k{i}",
            VersionTag = "1",
            ObjectInstance = i % 4 == 0 ? new Entry() : null
        }).ToArray();
        for (var i = 0; i < entries.Length; i++)
        {
            if (i % 4 != 2) cache.Add(entries[i].EnvelopeCacheKey, entries[i]);
        }
        var replacement = new FileObjectEnvelope<Entry> { EnvelopeCacheKey = "k3", VersionTag = "2" };
        var decoded = new int[512];
        var caps = new Capability();
        var reader = new EnvelopeBatchReader<Entry, string>(new IndexedReadWindow(caps, caps, 512, 4), cache,
            (missing, _) =>
            {
                // Replacement arrives between the cache probe and a failed physical lookup.
                cache["k3"] = replacement;
                CollectionAssert.AreEqual(keys.Distinct().Where(k => int.Parse(k.AsSpan(1)) % 4 != 0)
                    .ToArray(), missing.ToArray());
                return ValueTask.FromResult<IReadOnlyList<string>>(missing.Where(k => k != "k3").Reverse().ToArray());
            }, k => (k, Array.Empty<byte>()),
            (key, _, observed, _) =>
            {
                var index = int.Parse(key.AsSpan(1));
                Assert.AreSame(index % 4 == 2 ? null : entries[index], observed);
                Interlocked.Increment(ref decoded[index]);
                return ValueTask.FromResult<IObjectEnvelope<Entry>>(entries[index]);
            },
            (key, observed) =>
            {
                Assert.AreEqual("k3", key);
                Assert.AreSame(entries[3], observed);
                if (ReferenceEquals(cache[key], observed)) cache.Remove(key);
            });

        var result = await reader.ReadAsync(keys, default);
        CollectionAssert.AreEqual(keys.Where(k => k != "k3").ToArray(), result.Select(r => r.EnvelopeCacheKey).ToArray());
        Assert.AreSame(replacement, cache["k3"]);
        for (var i = 0; i < decoded.Length; i++)
            Assert.AreEqual(i % 4 == 0 || i == 3 || (duplicate && i == 511) ? 0 : 1, decoded[i]);
    }

    [TestMethod]
    public async Task BatchCancellationAndOverlappingReadsReleaseWorkspaceWithoutLeakingHits()
    {
        var caps = new Capability();
        var cache = new ObjectEnvelopeDictionary<Entry>();
        var batch = new EnvelopeBatchReader<Entry, string>(new IndexedReadWindow(caps, caps, 512, 4), cache,
            async (keys, token) =>
            {
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                if (keys[0] == "bad-0") throw new InvalidDataException();
                return keys.Reverse().ToArray();
            }, k => (k, Array.Empty<byte>()),
            (key, _, expected, _) =>
            {
                Assert.IsNull(expected);
                return ValueTask.FromResult<IObjectEnvelope<Entry>>(
                    new FileObjectEnvelope<Entry> { EnvelopeCacheKey = key, VersionTag = "1" });
            }, (_, _) => throw new AssertFailedException());

        static string[] Keys(string name) => Enumerable.Range(0, 512).Select(i => $"{name}-{i}").ToArray();
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => batch.ReadAsync(Keys("bad"), default).AsTask());
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => batch.ReadAsync(Keys("stop"), stop.Token).AsTask());
        await Task.WhenAll(Enumerable.Range(0, 12).Select(async n =>
        {
            var keys = Keys($"caller-{n}");
            var result = await batch.ReadAsync(keys, default);
            CollectionAssert.AreEqual(keys, result.Select(e => e.EnvelopeCacheKey).ToArray());
        }));
    }
}
