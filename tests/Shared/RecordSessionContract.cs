using Idb.Storage.Abstractions.Files;
using Idb.Storage.Files.Segments;
using Microsoft.Win32.SafeHandles;
using Idb.Storage.Abstractions.Records;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Tests.Shared;

// Both provider suites exercise the same contract without referencing each other's internals.
internal static class RecordSessionContract
{
    public static async Task VerifyAsync<TRecord>(
        Func<ValueTask<IRecordSession<TRecord>>> open,
        Func<TRecord, string> key,
        Func<TRecord, byte[]> payload)
    {
        await using (var session = await open())
        {
            await session.SaveOwnedAsync("alpha", [1]);
            await using (var abandoned = await session.BeginBatchAsync())
            {
                await abandoned.DeleteAsync("alpha");
                await abandoned.SaveOwnedAsync("beta", [2]);
            }
            Assert.IsTrue(await session.ContainsKeyAsync("alpha"));
            Assert.IsFalse(await session.ContainsKeyAsync("beta"));

            await using var batch = await session.BeginBatchAsync();
            var borrowed = new byte[] { 3 };
            await batch.SaveAsync("alpha", borrowed);
            borrowed[0] = 9;
            await batch.SaveOwnedAsync("beta", [4]);
            await batch.CommitAsync();
        }

        await using var reopened = await open();
        Assert.AreEqual(2, await reopened.CountAsync());
        CollectionAssert.AreEquivalent(new[] { "alpha", "beta" }, (await reopened.GetKeyInventoryAsync()).Keys.ToArray());
        var hits = await reopened.ReadManyAsync(["beta", "missing", "alpha"]);
        Assert.AreEqual(2, hits.Count);
        var byKey = hits.ToDictionary(key, payload, StringComparer.Ordinal);
        CollectionAssert.AreEqual(new byte[] { 3 }, byKey["alpha"]);
        CollectionAssert.AreEqual(new byte[] { 4 }, byKey["beta"]);
        byKey["alpha"][0] = 50;
        CollectionAssert.AreEqual(new byte[] { 3 }, await reopened.GetAsync("alpha"));
        Assert.IsNull(await reopened.GetAsync("missing"));

        var readKeys = new List<string>();
        var observed = new List<string>();
        await foreach (var window in reopened.StreamBatchesAsync(CancellationToken.None, (keys, token) =>
        {
            readKeys.AddRange(keys);
            return reopened.ReadManyAsync(keys, token);
        }))
            observed.AddRange(window.Select(key));
        CollectionAssert.AreEquivalent(new[] { "alpha", "beta" }, readKeys);
        CollectionAssert.AreEquivalent(readKeys, observed);

        var cancelled = new CancellationToken(canceled: true);
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => reopened.BeginBatchAsync(cancelled).AsTask());
        Assert.AreEqual(2, await reopened.CountAsync());
    }
}

internal sealed class WindowProbe : ISegmentWindowReader
{
    public int Calls;
    public bool ShortRead { get; set; }

    public int Read(SafeFileHandle handle, Span<byte> destination, long offset, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Calls);
        return ShortRead ? 0 : SegmentWindowReader.Instance.Read(handle, destination, offset, cancellationToken);
    }

    public ValueTask<int> ReadAsync(SafeFileHandle handle, Memory<byte> destination, long offset,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Calls);
        return ShortRead ? ValueTask.FromResult(0)
            : SegmentWindowReader.Instance.ReadAsync(handle, destination, offset, cancellationToken);
    }
}
