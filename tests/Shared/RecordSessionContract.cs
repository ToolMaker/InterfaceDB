// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Files.Segments;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Transactions;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Development.Tests.Shared;

// Each provider suite exercises the same contract without referencing the others' internals.
internal static class RecordSessionContract
{
    internal readonly record struct IndexChange(string DeleteKey, string RetainKey, string InsertKey, byte[] InsertBody);

    // Save three records with scores 0, 1, 2. Later swap a key outside the repository
    // while preserving the row count, so checking only the count cannot pass this test.
    internal static async Task VerifyRawIndexRecoveryAsync<T, TStore>(
        Func<ServiceProvider> build, Func<ValueTask<TStore>> openRaw,
        IEnumerable<T> records, Func<int, Expression<Func<T, bool>>> byScore,
        Func<TStore, string, ValueTask<byte[]?>> read, Func<TStore, IndexChange, Task> mutate,
        string? catalogDirectory = null)
        where T : class, IStoredContract<T>
        where TStore : IAsyncDisposable
    {
        string deleteKey, retainKey, insertKey;
        await using (var owner = build())
        {
            var repository = owner.GetRequiredService<IRepository<T>>();
            await repository.InitializeAsync();
            var saved = await repository.SaveManyAsync(records);
            deleteKey = saved[0].Envelope!.EnvelopeCacheKey;
            retainKey = saved[1].Envelope!.EnvelopeCacheKey;
            insertKey = saved[2].Envelope!.EnvelopeCacheKey;
            await Assert.ThrowsAsync<IOException>(async () =>
            {
                await using var second = await openRaw();
            });
            Assert.IsNotNull(await repository.SearchFirstAsync(byScore(0)));
        }

        // Use bytes from this provider and the same physical key, without depending
        // on serializer internals or generating a second representation of a record.
        byte[]? payload;
        await using (var source = await openRaw())
            payload = await read(source, insertKey);
        Assert.IsNotNull(payload);
        await using (var owner = build())
        {
            var repository = owner.GetRequiredService<IRepository<T>>();
            await repository.InitializeAsync();
            var removed = await repository.SearchFirstAsync(byScore(2));
            Assert.IsNotNull(removed);
            Assert.IsTrue(await repository.DeleteAsync(removed));
            Assert.IsNull(await repository.SearchFirstAsync(byScore(2)));
        }
        if (catalogDirectory is not null)
            Assert.IsTrue(Directory.EnumerateFiles(catalogDirectory, "*.idbsidx").Any());

        await using (var raw = await openRaw())
        {
            await mutate(raw, new(deleteKey, retainKey, insertKey, payload));
            Assert.IsNull(await read(raw, deleteKey));
            Assert.IsNotNull(await read(raw, retainKey));
            Assert.IsNotNull(await read(raw, insertKey));
        }

        await using var reopened = build();
        var reader = reopened.GetRequiredService<IRepository<T>>();
        await reader.InitializeAsync();
        Assert.IsNull(await reader.SearchFirstAsync(byScore(0)));
        Assert.AreEqual(retainKey, (await reader.SearchFirstAsync(byScore(1)))?.Envelope?.EnvelopeCacheKey);
        Assert.AreEqual(insertKey, (await reader.SearchFirstAsync(byScore(2)))?.Envelope?.EnvelopeCacheKey);
    }

    internal static async Task VerifyComparisonAsync<TRecord>(IRecordSession<TRecord> session)
    {
        var comparer = (IRecordPayloadComparer)session;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            comparer.MatchesPayloadAsync("missing", [1], default).AsTask());

        foreach (int count in new[] { 1, 317, 16384 + 7, 1024 * 1024 + 37 })
        {
            var candidate = new byte[count];
            new Random(count).NextBytes(candidate);
            var expected = candidate.ToArray();
            await session.SaveOwnedAsync("key", expected.ToArray());
            Assert.IsTrue(await comparer.MatchesPayloadAsync("key", candidate, default));
            CollectionAssert.AreEqual(expected, candidate);
            foreach (int i in new[] { 0, count / 2, count - 1 })
            {
                candidate[i] ^= 0xff;
                Assert.IsFalse(await comparer.MatchesPayloadAsync("key", candidate, default));
                candidate[i] ^= 0xff;
                CollectionAssert.AreEqual(expected, candidate);
            }
            Assert.IsFalse(await comparer.MatchesPayloadAsync("key", [.. candidate, 0], default));
            if (count > 1) Assert.IsFalse(await comparer.MatchesPayloadAsync("key", candidate[..^1], default));
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                comparer.MatchesPayloadAsync("key", candidate, new CancellationToken(true)).AsTask());
            CollectionAssert.AreEqual(expected, await session.GetAsync("key"));
            Assert.IsTrue(await session.DeleteAsync("key"));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                comparer.MatchesPayloadAsync("key", candidate, default).AsTask());
        }
    }

    public static async Task VerifyTransactionAsync<TTransaction>(
        Func<ValueTask<TTransaction>> begin,
        Func<TTransaction, byte[], ValueTask> save,
        Func<ValueTask<byte[]?>> read)
        where TTransaction : IStorageTransaction
    {
        Assert.AreSame(typeof(IRecordWriter).Assembly, typeof(IStorageTransaction).Assembly);
        await using (var tx = await begin())
        {
            Assert.AreNotEqual(Guid.Empty, tx.Id);
            await save(tx, [1]);
            Assert.IsNull(await read());
            await tx.CommitAsync();
        }
        CollectionAssert.AreEqual(new byte[] { 1 }, await read());

        await using (var tx = await begin())
        {
            await save(tx, [2]);
            await tx.RollbackAsync();
        }
        CollectionAssert.AreEqual(new byte[] { 1 }, await read());

        await using (var tx = await begin())
            await save(tx, [3]);
        CollectionAssert.AreEqual(new byte[] { 1 }, await read());
    }

    // The caller injects a real, paused file flush and an independently bounded
    // release. The read must finish while the commit is demonstrably still paused.
    public static async Task VerifyJournalDuringFlushAsync<TRecord, TCheckpoint>(
        IDurableWindowedJournal<TRecord, TCheckpoint> session, Action arm, Task flushing, ManualResetEventSlim resume)
    {
        var snapshots = (IJournalSnapshotSource<TRecord>)session;
        await using (var seed = await session.BeginBatchAsync())
        {
            await seed.SaveAsync("old", new byte[] { 1 });
            await seed.SaveAsync("removed", new byte[] { 2 });
            await seed.CommitAsync();
        }
        using var prior = snapshots.OpenReadSnapshot();
        var cancelled = new CancellationToken(canceled: true);
        await Assert.ThrowsAsync<OperationCanceledException>(() => prior.GetAsync("missing", cancelled).AsTask());
        await Assert.ThrowsAsync<OperationCanceledException>(() => prior.ReadManyAsync([], cancelled).AsTask());
        var ordered = (IOrderedJournalWindow<TRecord>)prior;
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            ordered.TryReadCompleteWindowAsync(new[] { "old" }, 1024, cancelled).AsTask());
        Assert.IsNull(await ordered.TryReadCompleteWindowAsync(new[] { "old" }, 0, default));
        Assert.IsNull(await ordered.TryReadCompleteWindowAsync(new[] { "old", "missing" }, 1024, default));
        CollectionAssert.AreEqual(new byte[] { 1 }, await prior.GetAsync("old"));
        await using var next = await session.BeginBatchAsync();
        await next.SaveAsync("old", new byte[65_537]);
        await next.DeleteAsync("removed");
        await next.SaveAsync("created", new byte[] { 3 });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        arm();
        var write = Task.Run(async () => await next.CommitAsync());
        IJournalReadSnapshot<TRecord>? during = null;
        try
        {
            try
            {
                await flushing.WaitAsync(token);
                during = snapshots.OpenReadSnapshot();
                CollectionAssert.AreEqual(new byte[] { 1 }, await during.GetAsync("old", token));
                Assert.IsTrue(await during.ContainsKeyAsync("removed", token));
                Assert.IsNull(await during.GetAsync("created", token));
                Assert.IsTrue(during.FitsReadWindow(["old", "created"], 1024, token));
                await CheckOrderedAsync(during, token);
                var rows = await during.ReadManyAsync(["old", "created", "removed"], token);
                CollectionAssert.AreEquivalent(new[] { "old", "removed" }, rows.Select(r => session.Unpack(r).Key).ToArray());
                Assert.IsFalse(write.IsCompleted);
            }
            finally
            {
                resume.Set();
                await write.WaitAsync(TimeSpan.FromSeconds(10));
            }

            using (var current = snapshots.OpenReadSnapshot())
            {
                prior.Dispose();
                await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                    ordered.TryReadCompleteWindowAsync(new[] { "old" }, 1024, default).AsTask());
                await CheckOrderedAsync(during, token);
                var latest = (IOrderedJournalWindow<TRecord>)current;
                Assert.IsNull(await latest.TryReadCompleteWindowAsync(new[] { "old" }, 1024, token));
                Assert.IsNull(await latest.TryReadCompleteWindowAsync(new[] { "removed" }, 1024, token));
                CollectionAssert.AreEquivalent(new[] { "old", "removed" }, during.GetKeysSnapshot().ToArray());
                CollectionAssert.AreEqual(new byte[] { 1 }, await during.GetAsync("old"));
                Assert.IsFalse(await during.ContainsKeyAsync("created"));
                Assert.IsTrue(during.FitsReadWindow(["old", "created"], 1024, default));
                Assert.IsFalse(current.FitsReadWindow(["old"], 1024, default));
                CollectionAssert.AreEquivalent(new[] { "old", "created" }, current.GetKeysSnapshot().ToArray());
                Assert.HasCount(65_537, (await current.GetAsync("old"))!);
                Assert.IsNull(await current.GetAsync("removed"));
                CollectionAssert.AreEqual(new byte[] { 3 }, await current.GetAsync("created"));
            }
        }
        finally { during?.Dispose(); }

        async Task CheckOrderedAsync(IJournalReadSnapshot<TRecord> snapshot, CancellationToken ct)
        {
            var window = (IOrderedJournalWindow<TRecord>)snapshot;
            string[] keys = ["outside", "removed", "old", "removed", "outside"];
            var selected = await window.TryReadCompleteWindowAsync(keys.AsMemory(1, 3), 1024, ct);
            Assert.IsNotNull(selected);
            var records = selected.Select(session.Unpack).ToArray();
            CollectionAssert.AreEqual(keys[1..4], records.Select(r => r.Key).ToArray());
            CollectionAssert.AreEqual(new byte[] { 2, 1, 2 }, records.Select(r => r.Payload[0]).ToArray());
            records[0].Payload[0] = 99;
            Assert.AreEqual((byte)2, records[2].Payload[0]);
            Assert.AreEqual((byte)2, (await snapshot.GetAsync("removed", ct))![0]);
        }
    }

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
