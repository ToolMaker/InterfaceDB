// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Reflection;
using InterfaceDB.Engine.Storage.Files.Segments;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;
using InterfaceDB.Engine.Storage.SegmentCore.Sessions;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Development.Tests.Storage.SegmentCore;

[TestClass]
public sealed class SegmentCoreStoreTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task InitializedParticipantStore_RequiresItsOriginalJournal(bool checkpoint, bool wholeDirectory)
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 2) with { TransactionProtocol = SegmentCoreTransactionProtocol.ParticipantCommit };
        var expected = Payload(1, 96);
        await using (var db = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await using var batch = await db.BeginTransactionAsync();
            await batch.SaveAsync("confirmed", expected);
            await batch.CommitAsync();
            if (checkpoint) await db.CheckpointAsync();
        }
        var path = Path.Combine(root.Path, "transactions");
        if (!wholeDirectory) path = Path.Combine(path, "commit-journal.idbtxn");
        var saved = Path.Combine(root.Path, "withheld");
        if (wholeDirectory) Directory.Move(path, saved);
        else File.Move(path, saved);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await Assert.ThrowsExactlyAsync<ObjectLogCorruptionException>(async () =>
            {
                await using var unexpected = await SegmentCoreStore.OpenAsync(root.Path, options);
            });
            Assert.IsFalse(Path.Exists(path));
        }
        if (wholeDirectory) Directory.Move(saved, path);
        else File.Move(saved, path);
        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        CollectionAssert.AreEqual(expected, await reopened.GetAsync("confirmed"));
    }

    [TestMethod]
    public void LatePutPublicationCannotResurrectANewerDeletion()
    {
        using var map = new PrimaryIndexMap();
        var put = typeof(SegmentCoreStore).GetMethod("PublishIfNewer", BindingFlags.Static | BindingFlags.NonPublic)!;
        var delete = typeof(SegmentCoreStore).GetMethod("RemoveIfNotNewer", BindingFlags.Static | BindingFlags.NonPublic)!;
        StripedObjectLogRecordAddress Address(long lsn) => new(0, new(1, 64, 96, lsn));
        put.Invoke(null, [map, "key", Address(1)]);
        // Simulate continuation scheduling: the newer delete publishes before an
        // older put that has already completed its append on the same stripe.
        delete.Invoke(null, [map, "key", Address(3)]);
        put.Invoke(null, [map, "key", Address(2)]);
        Assert.IsFalse(map.ContainsKey("key"));
        Assert.AreEqual(0, map.Count);
        put.Invoke(null, [map, "key", Address(4)]);
        Assert.AreEqual(Address(4), map["key"], "A genuinely newer insert must still succeed.");
    }

    [TestMethod]
    public async Task PagedIndexRemainsEnumerableAndPagedAfterItsOriginalCheckpointIsPruned()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 1) with
        {
            CheckpointGenerationsToKeep = 1,
            PrimaryIndexOptions = new() { Mode = SegmentCorePrimaryIndexMode.Paged }
        };
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await store.SaveAsync("key", new byte[] { 1 });
            await store.CheckpointAsync();
        }
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            for (var generation = 2; generation <= 5; generation++)
            {
                await store.SaveAsync("key", new byte[] { (byte)generation });
                await store.SaveAsync("new-" + generation, new byte[] { (byte)generation });
                await store.CheckpointAsync();
                Assert.HasCount(generation, store.GetKeysSnapshot());
                Assert.IsTrue(store.Statistics.PrimaryIndexIsPaged);
                var checkpoint = (PrimaryIndexCheckpointState)typeof(SegmentCoreStore).GetField("_latestCheckpoint", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
                Assert.IsTrue(checkpoint.Entries is IPagedPrimaryIndexView { IsPaged: true }, "A full checkpoint must not retain the resident capture dictionary in paged mode.");
            }
        }
        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.AreEqual(5, reopened.Count);
        CollectionAssert.AreEqual(new byte[] { 5 }, await reopened.GetAsync("key"));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    public async Task OverlappingBulkReadsInOneSegmentRemainInsideCombinedHandleBound(int limit)
    {
        using var root = new TemporaryDirectory();
        var options = Options(stripes: 1, segmentBytes: 1024 * 1024) with
        {
            ReadOptions = new()
            {
                MaximumReadWindowBytes = 32 * 1024,
                MaximumReadGapBytes = 0,
                MaximumOpenReadHandles = limit,
                MaximumParallelReads = 8
            }
        };
        await using var store = await SegmentCoreStore.OpenAsync(root.Path, options);
        var keys = Enumerable.Range(0, 256).Select(i => $"k{i}").ToArray();
        var payloads = keys.Select((key, i) => (key, data: Payload(i, 480))).ToDictionary(x => x.key, x => x.data);
        await using (var transaction = await store.BeginTransactionAsync())
        {
            foreach (var key in keys) await transaction.SaveAsync(key, payloads[key]);
            await transaction.CommitAsync();
        }

        var reader = (ObjectLogRecordReader)typeof(SegmentCoreStore)
            .GetField("_reader", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            var records = await store.ReadManyAsync(keys);
            Assert.HasCount(keys.Length, records);
            Assert.HasCount(keys.Length, records.Select(r => r.Key).Distinct().ToArray());
            foreach (var row in records) CollectionAssert.AreEqual(payloads[row.Key], row.Payload);
            CollectionAssert.AreEqual(payloads[keys[i]], await store.GetAsync(keys[i]));
            Assert.IsTrue(reader.OpenHandleCount <= limit);
        })).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.IsTrue(reader.OpenHandleCount <= limit);
    }

    [TestMethod]
    public async Task MixedConcurrentReadsEvictIdleHandlesAndRespectCombinedBound()
    {
        using var root = new TemporaryDirectory();
        var options = Options(stripes: 4, segmentBytes: 1024 * 1024) with
        {
            ReadOptions = new() { MaximumOpenReadHandles = 2, SynchronousPointReadMaximumBytes = 4096 }
        };
        await using var store = await SegmentCoreStore.OpenAsync(root.Path, options);
        var rows = Enumerable.Range(0, 32).Select(i => Payload(i, i % 2 == 0 ? 2048 : 150000)).ToArray();
        for (var i = 0; i < rows.Length; i++) await store.SaveAsync("k" + i, rows[i]);
        var reader = (ObjectLogRecordReader)typeof(SegmentCoreStore)
            .GetField("_reader", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
        await Parallel.ForEachAsync(Enumerable.Range(0, 96), async (i, token) =>
        {
            var index = i % rows.Length;
            CollectionAssert.AreEqual(rows[index], await store.GetAsync("k" + index, token));
            Assert.IsTrue(reader.OpenHandleCount <= 2);
        });
        Assert.AreEqual(2, reader.OpenHandleCount);
    }

    [TestMethod]
    public async Task SaveAndGet_MaterializesPayloadByDirectLocator()
    {
        using var root = new TemporaryDirectory();
        await using var store = await OpenAsync(root.Path);
        var payload = Payload(1, 2048);

        await store.SaveAsync("alpha", payload);

        CollectionAssert.AreEqual(payload, await store.GetAsync("alpha"));
        Assert.IsNull(await store.GetAsync("missing"));
        Assert.AreEqual(1, store.Count);
    }

    [TestMethod]
    public async Task SaveAndGet_WhenSynchronousPointReadsAreDisabled_UsesAsyncReadPath()
    {
        using var root = new TemporaryDirectory();
        var options = Options(stripes: 8, segmentBytes: 1024 * 1024) with
        {
            ReadOptions = new SegmentCoreReadOptions
            {
                SynchronousPointReadMaximumBytes = 0
            }
        };
        await using var store = await SegmentCoreStore.OpenAsync(root.Path, options);
        var payload = Payload(17, 128 * 1024);

        await store.SaveAsync("large-async", payload);

        CollectionAssert.AreEqual(payload, await store.GetAsync("large-async"));
    }

    [TestMethod]
    public async Task CheckpointReopen_PagedPointReadMatchesUnicodeKeyWithoutChangingKeySemantics()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4) with
        {
            PrimaryIndexOptions = new SegmentCorePrimaryIndexOptions
            {
                Mode = SegmentCorePrimaryIndexMode.Paged
            }
        };
        const string key = "café-東京-😀";
        var payload = Payload(23, 512);
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await store.SaveAsync(key, payload);
            _ = await store.CheckpointAsync();
        }

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        CollectionAssert.AreEqual(payload, await reopened.GetAsync(key));
        Assert.IsNull(await reopened.GetAsync("cafe-東京-😀"));
    }

    [TestMethod]
    public async Task SaveExistingKey_PublishesNewestDurableAddress()
    {
        using var root = new TemporaryDirectory();
        await using var store = await OpenAsync(root.Path);

        await store.SaveAsync("alpha", Payload(1, 128));
        await store.SaveAsync("alpha", Payload(2, 256));

        CollectionAssert.AreEqual(Payload(2, 256), await store.GetAsync("alpha"));
        Assert.AreEqual(1, store.Count);
    }

    [TestMethod]
    public async Task ReadAll_UsesPhysicalOrderAndMaterializesEveryLivePayload()
    {
        using var root = new TemporaryDirectory();
        await using var store = await OpenAsync(root.Path);
        for (var index = 0; index < 500; index++)
        {
            await store.SaveAsync($"key-{index:D4}", Payload(index, 192));
        }

        await store.SaveAsync("key-0042", Payload(9001, 256));
        Assert.IsTrue(await store.DeleteAsync("key-0043"));

        var records = await store.ReadAllAsync();
        Assert.HasCount(499, records);
        var byKey = records.ToDictionary(static record => record.Key, StringComparer.Ordinal);
        CollectionAssert.AreEqual(Payload(9001, 256), byKey["key-0042"].Payload);
        Assert.IsFalse(byKey.ContainsKey("key-0043"));
    }

    [TestMethod]
    public async Task ConcurrentSameKeySaves_NeverPublishAnOlderLsnOverANewerOne()
    {
        using var root = new TemporaryDirectory();
        await using var store = await OpenAsync(root.Path);
        var writes = Enumerable.Range(1, 128)
            .Select(version => store.SaveAsync("shared", BitConverter.GetBytes(version)).AsTask())
            .ToArray();

        await Task.WhenAll(writes);

        var payload = await store.GetAsync("shared");
        Assert.IsNotNull(payload);
        Assert.AreEqual(128, BitConverter.ToInt32(payload));
    }

    [TestMethod]
    public async Task Delete_WritesTombstoneAndRemovesPrimaryLocator()
    {
        using var root = new TemporaryDirectory();
        await using var store = await OpenAsync(root.Path);
        await store.SaveAsync("alpha", Payload(1, 64));

        Assert.IsTrue(await store.DeleteAsync("alpha"));
        Assert.IsFalse(await store.DeleteAsync("alpha"));
        Assert.IsNull(await store.GetAsync("alpha"));
        Assert.AreEqual(0, store.Count);
    }

    [TestMethod]
    public async Task CheckpointReopen_ReplaysOnlyNewerPutUpdateAndDeleteFrames()
    {
        using var root = new TemporaryDirectory();
        await using (var store = await OpenAsync(root.Path))
        {
            await store.SaveAsync("alpha", Payload(1, 100));
            await store.SaveAsync("beta", Payload(2, 100));
            var checkpoint = await store.CheckpointAsync();
            Assert.AreEqual(2, checkpoint.Entries);

            await store.SaveAsync("alpha", Payload(3, 200));
            Assert.IsTrue(await store.DeleteAsync("beta"));
            await store.SaveAsync("gamma", Payload(4, 300));
        }

        await using var reopened = await OpenAsync(root.Path);
        Assert.AreEqual(2, reopened.Count);
        Assert.AreEqual(3, reopened.Statistics.TailRecordsReplayed);
        CollectionAssert.AreEqual(Payload(3, 200), await reopened.GetAsync("alpha"));
        Assert.IsNull(await reopened.GetAsync("beta"));
        CollectionAssert.AreEqual(Payload(4, 300), await reopened.GetAsync("gamma"));
    }

    [TestMethod]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog, SegmentCorePrimaryIndexMode.Resident, false)]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog, SegmentCorePrimaryIndexMode.Resident, true)]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog, SegmentCorePrimaryIndexMode.Paged, false)]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog, SegmentCorePrimaryIndexMode.Paged, true)]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit, SegmentCorePrimaryIndexMode.Resident, false)]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit, SegmentCorePrimaryIndexMode.Resident, true)]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit, SegmentCorePrimaryIndexMode.Paged, false)]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit, SegmentCorePrimaryIndexMode.Paged, true)]
    public async Task IncrementalCheckpointAfterReopen_PreservesReplayedMutations(
        SegmentCoreTransactionProtocol protocol, SegmentCorePrimaryIndexMode indexMode, bool editAgain)
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 2) with
        {
            TransactionProtocol = protocol,
            PrimaryIndexOptions = new SegmentCorePrimaryIndexOptions { Mode = indexMode },
            CheckpointGenerationsToKeep = 2
        };

        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await store.SaveAsync("updated", Payload(1, 96));
            await store.SaveAsync("deleted", Payload(2, 96));
            await store.CheckpointAsync();
            await store.SaveAsync("stable", Payload(3, 96));
            await store.CheckpointAsync();

            await using var transaction = await store.BeginTransactionAsync();
            await transaction.SaveAsync("updated", Payload(4, 96));
            Assert.IsTrue(await transaction.DeleteAsync("deleted"));
            await transaction.SaveAsync("inserted", Payload(5, 96));
            await transaction.CommitAsync();
        }

        await using (var first = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            Assert.AreEqual(3, first.Statistics.TailRecordsReplayed);
            CollectionAssert.AreEqual(Payload(4, 96), await first.GetAsync("updated"));
            Assert.IsNull(await first.GetAsync("deleted"));
            CollectionAssert.AreEqual(Payload(5, 96), await first.GetAsync("inserted"));
            if (editAgain)
            {
                await first.SaveAsync("updated", Payload(6, 96));
            }

            var result = await first.CheckpointAsync();
            var path = Path.Combine(root.Path, "checkpoints", $"checkpoint-{result.Generation:D20}.idbdlt");
            Assert.IsTrue(File.Exists(path), "The test must exercise an incremental checkpoint.");
        }

        await using var second = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.AreEqual(3, second.Count);
        CollectionAssert.AreEqual(Payload(5, 96), await second.GetAsync("inserted"));
        Assert.IsNull(await second.GetAsync("deleted"));
        CollectionAssert.AreEqual(Payload(editAgain ? 6 : 4, 96), await second.GetAsync("updated"));
        CollectionAssert.AreEqual(Payload(3, 96), await second.GetAsync("stable"));
    }

    [TestMethod]
    [DataRow(false, -1)]
    [DataRow(false, 0)]
    [DataRow(false, 7)]
    [DataRow(false, 63)]
    [DataRow(true, -1)]
    [DataRow(true, 0)]
    [DataRow(true, 7)]
    [DataRow(true, 63)]
    public async Task InitializedStore_RefusesMissingOrShortWalWithoutReplacingIt(bool checkpoint, int length)
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 2);
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await using var transaction = await store.BeginTransactionAsync();
            await transaction.SaveAsync("confirmed", Payload(1, 96));
            await transaction.CommitAsync();
            if (checkpoint) await store.CheckpointAsync();
        }

        var path = WalPath(root.Path);
        var saved = await File.ReadAllBytesAsync(path);
        if (length < 0) File.Delete(path);
        else await File.WriteAllBytesAsync(path, saved[..length]);
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsExactlyAsync<ObjectLogCorruptionException>(async () =>
            {
                await using var unexpected = await SegmentCoreStore.OpenAsync(root.Path, options);
            });
            if (length < 0) Assert.IsFalse(File.Exists(path));
            else CollectionAssert.AreEqual(saved[..length], await File.ReadAllBytesAsync(path));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InitializedStore_RefusesMissingWalDirectoryWithoutCreatingIt(bool checkpoint)
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 2);
        var value = Payload(1, 96);
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await store.SaveAsync("confirmed", value);
            if (checkpoint) await store.CheckpointAsync();
        }

        var directory = Path.GetDirectoryName(WalPath(root.Path))!;
        var saved = Path.Combine(root.Path, "withheld-transactions");
        Directory.Move(directory, saved);
        await Assert.ThrowsExactlyAsync<ObjectLogCorruptionException>(async () =>
        {
            await using var unexpected = await SegmentCoreStore.OpenAsync(root.Path, options);
        });
        Assert.IsFalse(Directory.Exists(directory));

        Directory.Move(saved, directory);
        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        CollectionAssert.AreEqual(value, await reopened.GetAsync("confirmed"));
    }

    [TestMethod]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog)]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit)]
    public async Task InterruptedLogInitialization_WithNoStripesOrCheckpoints_RemainsRetryable(
        SegmentCoreTransactionProtocol protocol)
    {
        using var template = new TemporaryDirectory();
        using var interrupted = new TemporaryDirectory();
        var options = WalOptions(stripes: 2) with { TransactionProtocol = protocol };
        await using (var empty = await SegmentCoreStore.OpenAsync(template.Path, options))
        {
            Assert.AreEqual(0, empty.Count);
        }
        foreach (var manifest in new[] { "storage-format.manifest", "transaction-protocol.manifest" })
        {
            File.Copy(Path.Combine(template.Path, manifest), Path.Combine(interrupted.Path, manifest));
        }
        Directory.CreateDirectory(Path.Combine(interrupted.Path, "transactions"));
        await using (var store = await SegmentCoreStore.OpenAsync(interrupted.Path, options))
        {
            await using var transaction = await store.BeginTransactionAsync();
            await transaction.SaveAsync("first", Payload(1, 96));
            await transaction.CommitAsync();
        }
        await using var reopened = await SegmentCoreStore.OpenAsync(interrupted.Path, options);
        CollectionAssert.AreEqual(Payload(1, 96), await reopened.GetAsync("first"));
    }

    [TestMethod]
    public async Task ReopenWithoutCheckpoint_FallsBackToFullRecovery()
    {
        using var root = new TemporaryDirectory();
        await using (var store = await OpenAsync(root.Path))
        {
            await store.SaveAsync("alpha", Payload(1, 128));
            await store.SaveAsync("beta", Payload(2, 128));
        }

        await using var reopened = await OpenAsync(root.Path);
        Assert.AreEqual(2, reopened.Count);
        Assert.AreEqual(2L, reopened.Statistics.FullRecoveryFramesScanned);
        CollectionAssert.AreEqual(Payload(1, 128), await reopened.GetAsync("alpha"));
        CollectionAssert.AreEqual(Payload(2, 128), await reopened.GetAsync("beta"));
    }

    [TestMethod]
    public async Task MultipleCheckpoints_AdvanceGenerationAndBoundTailReplay()
    {
        using var root = new TemporaryDirectory();
        await using (var store = await OpenAsync(root.Path))
        {
            await store.SaveAsync("alpha", Payload(1, 128));
            var first = await store.CheckpointAsync();
            await store.SaveAsync("beta", Payload(2, 128));
            var second = await store.CheckpointAsync();
            Assert.AreEqual(first.Generation + 1, second.Generation);
        }

        await using var reopened = await OpenAsync(root.Path);
        Assert.AreEqual(2, reopened.Count);
        Assert.AreEqual(0, reopened.Statistics.TailRecordsReplayed);
        Assert.AreEqual(2L, reopened.Statistics.CheckpointGeneration);
    }

    [TestMethod]
    public async Task CheckpointWithoutNewDurableState_ReusesPublishedGeneration()
    {
        using var root = new TemporaryDirectory();
        await using var store = await SegmentCoreStore.OpenAsync(root.Path, WalOptions(stripes: 4));
        await store.SaveAsync("alpha", Payload(1, 128));
        var first = await store.CheckpointAsync();
        var checkpointDirectory = Path.Combine(root.Path, "checkpoints");
        var filesBefore = Directory.EnumerateFiles(checkpointDirectory, "checkpoint-*.*").ToArray();
        var walBytesBefore = new FileInfo(WalPath(root.Path)).Length;

        var second = await store.CheckpointAsync();

        Assert.AreEqual(first.Generation, second.Generation);
        Assert.AreEqual(first.Entries, second.Entries);
        Assert.AreEqual(first.Bytes, second.Bytes);
        Assert.AreEqual(walBytesBefore, new FileInfo(WalPath(root.Path)).Length);
        CollectionAssert.AreEquivalent(
            filesBefore,
            Directory.EnumerateFiles(checkpointDirectory, "checkpoint-*.*").ToArray());
    }

    [TestMethod]
    public async Task CheckpointRetention_KeepsOnlyConfiguredPublishedGenerations()
    {
        using var root = new TemporaryDirectory();
        var options = Options(stripes: 4, segmentBytes: 1024 * 1024) with
        {
            CheckpointGenerationsToKeep = 2
        };
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            for (var generation = 1; generation <= 4; generation++)
            {
                await store.SaveAsync($"key-{generation}", Payload(generation, 128));
                Assert.AreEqual(generation, (await store.CheckpointAsync()).Generation);
            }
        }

        var checkpoints = Directory.EnumerateFiles(
                Path.Combine(root.Path, "checkpoints"),
                "checkpoint-*.*")
            .Where(static path => path.EndsWith(".idbidx", StringComparison.Ordinal)
                                  || path.EndsWith(".idbdlt", StringComparison.Ordinal))
            .OrderBy(static path => path, StringComparer.Ordinal)
            .ToArray();
        Assert.HasCount(3, checkpoints);
        StringAssert.Contains(Path.GetFileName(checkpoints[0]), "00000000000000000002");
        StringAssert.Contains(Path.GetFileName(checkpoints[1]), "00000000000000000003");
        StringAssert.Contains(Path.GetFileName(checkpoints[2]), "00000000000000000004");
        StringAssert.EndsWith(Path.GetFileName(checkpoints[1]), ".idbdlt");

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.AreEqual(4, reopened.Count);
        Assert.AreEqual(4L, reopened.Statistics.CheckpointGeneration);
        Assert.AreEqual(0, reopened.Statistics.TailRecordsReplayed);
    }

    [TestMethod]
    public async Task CancelledCheckpoint_RemovesTemporaryFileAndAllowsRetry()
    {
        using var root = new TemporaryDirectory();
        await using var store = await OpenAsync(root.Path);
        await store.SaveAsync("alpha", Payload(1, 128));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => store.CheckpointAsync(cancellation.Token).AsTask());

        var checkpointDirectory = Path.Combine(root.Path, "checkpoints");
        Assert.IsTrue(
            !Directory.Exists(checkpointDirectory)
            || !Directory.EnumerateFiles(
                checkpointDirectory,
                "*.creating-*",
                SearchOption.TopDirectoryOnly).Any());
        var retry = await store.CheckpointAsync();
        Assert.AreEqual(1L, retry.Generation);
    }

    [TestMethod]
    public async Task CorruptNewestCheckpoint_FallsBackToPriorGenerationAndReplaysTail()
    {
        using var root = new TemporaryDirectory();
        await using (var store = await OpenAsync(root.Path))
        {
            await store.SaveAsync("alpha", Payload(1, 128));
            _ = await store.CheckpointAsync();
            await store.SaveAsync("beta", Payload(2, 128));
            _ = await store.CheckpointAsync();
        }

        var newest = Directory.EnumerateFiles(
                Path.Combine(root.Path, "checkpoints"),
                "checkpoint-*.idbidx")
            .OrderByDescending(static path => path, StringComparer.Ordinal)
            .First();
        using (var stream = new FileStream(newest, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            stream.Position = stream.Length - 1;
            var lastByte = stream.ReadByte();
            stream.Position = stream.Length - 1;
            stream.WriteByte((byte)(lastByte ^ 0xFF));
            stream.Flush(flushToDisk: true);
        }

        await using var reopened = await OpenAsync(root.Path);
        Assert.AreEqual(2, reopened.Count);
        Assert.IsTrue(reopened.Statistics.TailRecordsReplayed >= 1);
        CollectionAssert.AreEqual(Payload(2, 128), await reopened.GetAsync("beta"));
        var replacement = await reopened.CheckpointAsync();
        Assert.AreEqual(3L, replacement.Generation);
    }

    [TestMethod]
    public async Task SegmentRotation_DirectReadsOldAndActiveSegmentsAfterCheckpointReopen()
    {
        using var root = new TemporaryDirectory();
        var options = Options(stripes: 4, segmentBytes: 4 * 1024);
        var expected = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            for (var index = 0; index < 80; index++)
            {
                var key = $"key-{index:D4}";
                var payload = Payload(index, 512);
                expected.Add(key, payload);
                await store.SaveAsync(key, payload);
            }

            _ = await store.CheckpointAsync();
        }

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        foreach (var pair in expected)
        {
            CollectionAssert.AreEqual(pair.Value, await reopened.GetAsync(pair.Key));
        }

        Assert.IsTrue(Directory.EnumerateFiles(root.Path, "*.idbseg", SearchOption.AllDirectories).Count() > 4);
    }

    [TestMethod]
    public async Task ConcurrentUniqueSavesAndReads_RemainConsistent()
    {
        using var root = new TemporaryDirectory();
        await using var store = await OpenAsync(root.Path);
        var expected = Enumerable.Range(0, 512)
            .ToDictionary(index => $"key-{index:D5}", index => Payload(index, 1024), StringComparer.Ordinal);

        await Task.WhenAll(expected.Select(pair => store.SaveAsync(pair.Key, pair.Value).AsTask()));
        var reads = await Task.WhenAll(expected.Select(async pair =>
            (pair.Key, Payload: await store.GetAsync(pair.Key))));

        Assert.AreEqual(expected.Count, store.Count);
        foreach (var read in reads)
        {
            CollectionAssert.AreEqual(expected[read.Key], read.Payload);
        }
    }

    [TestMethod]
    public async Task CheckpointDuringConcurrentSaves_ReopenContainsEveryAcknowledgedMutation()
    {
        using var root = new TemporaryDirectory();
        var expected = Enumerable.Range(0, 512)
            .ToDictionary(index => $"key-{index:D5}", index => Payload(index, 256), StringComparer.Ordinal);
        await using (var store = await OpenAsync(root.Path))
        {
            var writes = expected.Select(async pair =>
            {
                await Task.Yield();
                await store.SaveAsync(pair.Key, pair.Value);
            }).ToArray();
            var checkpoint = store.CheckpointAsync().AsTask();
            await Task.WhenAll(writes.Append(checkpoint));
        }

        await using var reopened = await OpenAsync(root.Path);
        Assert.AreEqual(expected.Count, reopened.Count);
        foreach (var pair in expected)
        {
            CollectionAssert.AreEqual(pair.Value, await reopened.GetAsync(pair.Key));
        }
    }

    [TestMethod]
    public async Task ExplicitTransaction_IsInvisibleUntilCommit_AndReadsItsOwnWrites()
    {
        using var root = new TemporaryDirectory();
        await using var store = await OpenAsync(root.Path);
        await using var transaction = await store.BeginTransactionAsync();
        await transaction.SaveAsync("alpha", Payload(1, 128));
        await transaction.SaveAsync("beta", Payload(2, 128));

        Assert.IsNull(await store.GetAsync("alpha"));
        CollectionAssert.AreEqual(Payload(1, 128), await transaction.GetAsync("alpha"));

        await transaction.CommitAsync();

        CollectionAssert.AreEqual(Payload(1, 128), await store.GetAsync("alpha"));
        CollectionAssert.AreEqual(Payload(2, 128), await store.GetAsync("beta"));
        Assert.AreEqual(SegmentCoreTransactionState.Committed, transaction.State);
        Assert.AreEqual(1L, store.Statistics.CommittedTransactions);
    }

    [TestMethod]
    public async Task ExplicitTransaction_RollbackAndDisposePublishNothing()
    {
        using var root = new TemporaryDirectory();
        await using var store = await OpenAsync(root.Path);
        await using (var transaction = await store.BeginTransactionAsync())
        {
            await transaction.SaveAsync("rolled-back", Payload(1, 64));
            await transaction.RollbackAsync();
            Assert.AreEqual(SegmentCoreTransactionState.RolledBack, transaction.State);
        }

        await using (var transaction = await store.BeginTransactionAsync())
        {
            await transaction.SaveAsync("disposed", Payload(2, 64));
        }

        Assert.IsNull(await store.GetAsync("rolled-back"));
        Assert.IsNull(await store.GetAsync("disposed"));
        Assert.AreEqual(2L, store.Statistics.RolledBackTransactions);
    }

    [TestMethod]
    public async Task ExplicitTransaction_ReopenRecoversWholeCommittedMutationSet()
    {
        using var root = new TemporaryDirectory();
        await using (var store = await OpenAsync(root.Path))
        {
            await store.SaveAsync("delete-me", Payload(9, 64));
            await using var transaction = await store.BeginTransactionAsync();
            await transaction.SaveAsync("alpha", Payload(1, 128));
            await transaction.SaveAsync("beta", Payload(2, 256));
            Assert.IsTrue(await transaction.DeleteAsync("delete-me"));
            await transaction.CommitAsync();
        }

        await using var reopened = await OpenAsync(root.Path);
        CollectionAssert.AreEqual(Payload(1, 128), await reopened.GetAsync("alpha"));
        CollectionAssert.AreEqual(Payload(2, 256), await reopened.GetAsync("beta"));
        Assert.IsNull(await reopened.GetAsync("delete-me"));
        Assert.AreEqual(2, reopened.Count);
    }

    [TestMethod]
    public async Task ExplicitTransaction_AfterCheckpointReplaysAsOneValidatedTailCommit()
    {
        using var root = new TemporaryDirectory();
        await using (var store = await OpenAsync(root.Path))
        {
            await store.SaveAsync("before", Payload(0, 64));
            _ = await store.CheckpointAsync();
            await using var transaction = await store.BeginTransactionAsync();
            for (var index = 0; index < 24; index++)
            {
                await transaction.SaveAsync($"tx-{index:D2}", Payload(index, 96));
            }

            await transaction.CommitAsync();
        }

        await using var reopened = await OpenAsync(root.Path);
        Assert.AreEqual(25, reopened.Count);
        Assert.AreEqual(24, reopened.Statistics.TailRecordsReplayed);
        for (var index = 0; index < 24; index++)
        {
            CollectionAssert.AreEqual(Payload(index, 96), await reopened.GetAsync($"tx-{index:D2}"));
        }
    }

    [TestMethod]
    public async Task PreparedFramesWithoutCommitRecord_AreIgnoredOnRecovery()
    {
        using var root = new TemporaryDirectory();
        var options = Options(stripes: 4, segmentBytes: 1024 * 1024);
        // Seed the current manifests before injecting a prepared frame without a commit.
        await using (var created = await SegmentCoreStore.OpenAsync(root.Path, options)) { }
        await using (var writer = await StripedObjectLogProbeWriter.OpenAsync(root.Path, options.LogOptions))
        {
            _ = await writer.AppendTransactionalAsync(
                ObjectLogRecordKind.Put,
                "abandoned",
                Payload(1, 128),
                transactionId: 42);
        }

        await using var store = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.IsNull(await store.GetAsync("abandoned"));
        Assert.AreEqual(0, store.Count);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(4)]
    public async Task CommitJournalFlushFailure_FaultsScopeAndRequiresReopenForOutcome(int stripes)
    {
        using var root = new TemporaryDirectory();
        var fileSystem = new FailingDurableFileSystem();
        var options = Options(stripes: stripes, segmentBytes: 1024 * 1024) with
        {
            DurableFileSystem = fileSystem,
            LogOptions = Options(stripes: stripes, segmentBytes: 1024 * 1024).LogOptions with
            {
                DurabilityStrategy = ObjectLogDurabilityStrategy.ExplicitFlush
            }
        };
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await using var transaction = await store.BeginTransactionAsync();
            await transaction.SaveAsync("uncertain-a", Payload(1, 128));
            await transaction.SaveAsync("uncertain-b", Payload(2, 128));
            fileSystem.FailNextCommitJournalFlush();

            var failure = await Assert.ThrowsExactlyAsync<IOException>(
                () => transaction.CommitAsync().AsTask());
            Assert.AreEqual("Injected commit-journal durability failure.", failure.Message);
            Assert.AreEqual(1, fileSystem.CommitJournalFlushFailures);
            Assert.AreEqual(SegmentCoreTransactionState.Faulted, transaction.State);
            _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => store.GetAsync("uncertain-a").AsTask());
        }

        await using var reopened = await SegmentCoreStore.OpenAsync(
            root.Path,
            options with { DurableFileSystem = PlatformDurableFileSystem.Instance });
        var recoveredA = await reopened.GetAsync("uncertain-a");
        var recoveredB = await reopened.GetAsync("uncertain-b");
        Assert.AreEqual(recoveredA is null, recoveredB is null);
        if (recoveredA is not null)
        {
            CollectionAssert.AreEqual(Payload(1, 128), recoveredA);
            CollectionAssert.AreEqual(Payload(2, 128), recoveredB);
        }
    }

    [TestMethod]
    public async Task JournalBatch_FailedCommitKeepsPayloadAndHistoryAtomicAfterReopen()
    {
        using var root = new TemporaryDirectory();
        var fileSystem = new FailingDurableFileSystem();
        var options = Options(4, 1024 * 1024);
        options = options with
        {
            DurableFileSystem = fileSystem,
            LogOptions = options.LogOptions with { DurabilityStrategy = ObjectLogDurabilityStrategy.ExplicitFlush }
        };
        IStorageSessionFactory<SegmentCoreOptions, IWindowedJournalSession> factory = SegmentCoreSessionFactory.Instance;
        byte[] snapshot = "new history"u8.ToArray();
        await using (var session = await factory.OpenAsync(root.Path, options))
        {
            await using (var initial = await session.BeginBatchAsync())
            {
                await initial.SaveAsync("record", "old record"u8.ToArray());
                await initial.SaveAsync("history", "old history"u8.ToArray());
                await initial.CommitAsync();
            }

            using var pinned = session.OpenReadSnapshot();
            await using var batch = await session.BeginBatchAsync();
            await batch.SaveAsync("record", "new record"u8.ToArray());
            await ((IImmutableJournalBatch)batch).SaveJournalAsync("history", snapshot, default);
            fileSystem.FailNextCommitJournalFlush();
            await Assert.ThrowsExactlyAsync<IOException>(() => batch.CommitAsync().AsTask());
            Assert.AreEqual(1, fileSystem.CommitJournalFlushFailures);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                ((IVerifiedJournalReader)session).ReadVerifiedAsync("history", snapshot, default).AsTask());
            Assert.ThrowsExactly<InvalidOperationException>(() => session.OpenReadSnapshot());
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await pinned.GetAsync("record"));
        }

        CollectionAssert.AreEqual("new history"u8.ToArray(), snapshot);
        await using var reopened = await factory.OpenAsync(root.Path,
            options with { DurableFileSystem = PlatformDurableFileSystem.Instance });
        var data = await reopened.GetAsync("record");
        var history = await reopened.GetAsync("history");
        Assert.IsTrue(data.AsSpan().SequenceEqual("old record"u8) && history.AsSpan().SequenceEqual("old history"u8)
            || data.AsSpan().SequenceEqual("new record"u8) && history.AsSpan().SequenceEqual("new history"u8));
    }

    [TestMethod]
    public async Task MutationWal_TransactionIsAtomicAndSurvivesReopen()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 8);
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await store.SaveAsync("delete-me", Payload(9, 64));
            await using var transaction = await store.BeginTransactionAsync();
            await transaction.SaveAsync("alpha", Payload(1, 128));
            await transaction.SaveAsync("beta", Payload(2, 256));
            Assert.IsTrue(await transaction.DeleteAsync("delete-me"));
            Assert.IsNull(await store.GetAsync("alpha"));

            await transaction.CommitAsync();
            CollectionAssert.AreEqual(Payload(1, 128), await store.GetAsync("alpha"));
            Assert.IsNull(await store.GetAsync("delete-me"));
        }

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        CollectionAssert.AreEqual(Payload(1, 128), await reopened.GetAsync("alpha"));
        CollectionAssert.AreEqual(Payload(2, 256), await reopened.GetAsync("beta"));
        Assert.IsNull(await reopened.GetAsync("delete-me"));
        Assert.AreEqual(2, reopened.Count);
    }

    [TestMethod]
    public async Task MutationWal_RebuildsMissingDerivedFramesFromDurablePayload()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4);
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await using var transaction = await store.BeginTransactionAsync();
            for (var index = 0; index < 32; index++)
            {
                await transaction.SaveAsync($"rebuild-{index:D2}", Payload(index, 96));
            }

            await transaction.CommitAsync();
        }

        foreach (var segmentPath in Directory.EnumerateFiles(
                     Path.Combine(root.Path, "stripes"),
                     "segment-*.idbseg",
                     SearchOption.AllDirectories))
        {
            using var stream = new FileStream(segmentPath, FileMode.Open, FileAccess.Write, FileShare.Read);
            stream.SetLength(ObjectLogFormat.SegmentHeaderSize);
            stream.Flush(flushToDisk: true);
        }

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.AreEqual(32, reopened.Count);
        for (var index = 0; index < 32; index++)
        {
            CollectionAssert.AreEqual(Payload(index, 96), await reopened.GetAsync($"rebuild-{index:D2}"));
        }
    }

    [TestMethod]
    public async Task MutationWal_CheckpointFlushesDerivedFramesAndReplaysLaterTransactions()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4);
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await using (var first = await store.BeginTransactionAsync())
            {
                await first.SaveAsync("before-checkpoint", Payload(1, 64));
                await first.CommitAsync();
            }

            _ = await store.CheckpointAsync();
            await using var second = await store.BeginTransactionAsync();
            await second.SaveAsync("after-checkpoint", Payload(2, 64));
            await second.CommitAsync();
        }

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        CollectionAssert.AreEqual(Payload(1, 64), await reopened.GetAsync("before-checkpoint"));
        CollectionAssert.AreEqual(Payload(2, 64), await reopened.GetAsync("after-checkpoint"));
        Assert.AreEqual(1, reopened.Statistics.TailRecordsReplayed);
    }

    [TestMethod]
    public async Task MutationWal_CheckpointWithoutTailReopensWithoutReplayAndRemainsWritable()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4);
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await store.SaveAsync("checkpointed", Payload(1, 64));
            _ = await store.CheckpointAsync();
        }

        await using (var reopened = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            Assert.AreEqual(1L, reopened.Statistics.CheckpointGeneration);
            Assert.AreEqual(0, reopened.Statistics.TailRecordsReplayed);
            CollectionAssert.AreEqual(Payload(1, 64), await reopened.GetAsync("checkpointed"));
            await reopened.SaveAsync("after-reopen", Payload(2, 64));
        }

        await using var final = await SegmentCoreStore.OpenAsync(root.Path, options);
        CollectionAssert.AreEqual(Payload(1, 64), await final.GetAsync("checkpointed"));
        CollectionAssert.AreEqual(Payload(2, 64), await final.GetAsync("after-reopen"));
    }

    [TestMethod]
    public async Task MutationWal_OwnerLeaseRejectsConcurrentOpenBeforeAndAfterCheckpoint()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4);
        var owner = await SegmentCoreStore.OpenAsync(root.Path, options);
        try
        {
            _ = await Assert.ThrowsExactlyAsync<IOException>(
                () => SegmentCoreStore.OpenAsync(root.Path, options).AsTask());

            await owner.SaveAsync("owned", Payload(1, 64));
            _ = await owner.CheckpointAsync();
            _ = await Assert.ThrowsExactlyAsync<IOException>(
                () => SegmentCoreStore.OpenAsync(root.Path, options).AsTask());
            CollectionAssert.AreEqual(Payload(1, 64), await owner.GetAsync("owned"));
        }
        finally
        {
            await owner.DisposeAsync();
        }

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        CollectionAssert.AreEqual(Payload(1, 64), await reopened.GetAsync("owned"));
    }

    [TestMethod]
    public async Task CommitJournal_OwnerLeaseRejectsConcurrentOpenAndReleasesOnDispose()
    {
        using var root = new TemporaryDirectory();
        var options = Options(stripes: 4, segmentBytes: 1024 * 1024);
        var owner = await SegmentCoreStore.OpenAsync(root.Path, options);
        try
        {
            await owner.SaveAsync("owned", Payload(1, 64));
            _ = await Assert.ThrowsExactlyAsync<IOException>(
                () => SegmentCoreStore.OpenAsync(root.Path, options).AsTask());
            CollectionAssert.AreEqual(Payload(1, 64), await owner.GetAsync("owned"));
        }
        finally
        {
            await owner.DisposeAsync();
        }

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        CollectionAssert.AreEqual(Payload(1, 64), await reopened.GetAsync("owned"));
    }

    [TestMethod]
    public async Task OwnerLeaseRejectsSymlinkAliasAndReopensThroughAliasAfterDispose()
    {
        using var root = new TemporaryDirectory();
        var alias = root.Path + "-alias";
        try
        {
            try
            {
                _ = Directory.CreateSymbolicLink(alias, root.Path);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException
                                              or IOException
                                              or PlatformNotSupportedException
                                              or NotSupportedException)
            {
                Assert.Inconclusive($"Directory symlinks are unavailable: {exception.Message}");
                return;
            }

            var options = WalOptions(stripes: 4);
            var owner = await SegmentCoreStore.OpenAsync(root.Path, options);
            try
            {
                await owner.SaveAsync("aliased", Payload(1, 64));
                _ = await Assert.ThrowsExactlyAsync<IOException>(
                    () => SegmentCoreStore.OpenAsync(alias, options).AsTask());
                CollectionAssert.AreEqual(Payload(1, 64), await owner.GetAsync("aliased"));
            }
            finally
            {
                await owner.DisposeAsync();
            }

            await using var reopened = await SegmentCoreStore.OpenAsync(alias, options);
            CollectionAssert.AreEqual(Payload(1, 64), await reopened.GetAsync("aliased"));
        }
        finally
        {
            try
            {
                Directory.Delete(alias);
            }
            catch
            {
                // Symlink cleanup should not hide the ownership assertion.
            }
        }
    }

    [TestMethod]
    public async Task ConcurrentDisposeCallersWaitForOwnerLeaseRelease()
    {
        using var root = new TemporaryDirectory();
        var fileSystem = new FailingDurableFileSystem();
        var options = WalOptions(stripes: 4) with { DurableFileSystem = fileSystem };
        var store = await SegmentCoreStore.OpenAsync(root.Path, options);
        await store.SaveAsync("durable", Payload(1, 64));

        fileSystem.BlockFileFlushes();
        var firstDispose = store.DisposeAsync().AsTask();
        await fileSystem.WaitForBlockedFileFlushAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var secondDispose = store.DisposeAsync().AsTask();
        try
        {
            Assert.IsFalse(secondDispose.IsCompleted);
        }
        finally
        {
            fileSystem.ReleaseFileFlushes();
        }

        await Task.WhenAll(firstDispose, secondDispose);
        await using var reopened = await SegmentCoreStore.OpenAsync(
            root.Path,
            options with { DurableFileSystem = PlatformDurableFileSystem.Instance });
        CollectionAssert.AreEqual(Payload(1, 64), await reopened.GetAsync("durable"));
    }

    [TestMethod]
    public async Task DisposeDrainsCheckpointCallerAlreadyEnteringGate()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4);
        var store = await SegmentCoreStore.OpenAsync(root.Path, options);
        var checkpointGate = GetPrivateField<SemaphoreSlim>(store, "_checkpointGate");
        await checkpointGate.WaitAsync();

        Task<SegmentCoreCheckpointResult>? checkpoint = null;
        Task? disposal = null;
        try
        {
            checkpoint = store.CheckpointAsync().AsTask();
            await WaitForPositivePrivateCounterAsync(store, "_gateAdmissions");
            disposal = store.DisposeAsync().AsTask();
            await Task.Delay(25);
            Assert.IsFalse(disposal.IsCompleted, "Disposal did not drain the entering checkpoint caller.");
        }
        finally
        {
            checkpointGate.Release();
        }

        _ = await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            () => checkpoint!.WaitAsync(TimeSpan.FromSeconds(5)));
        await disposal!.WaitAsync(TimeSpan.FromSeconds(5));

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.AreEqual(0, reopened.Count);
    }

    [TestMethod]
    public async Task DisposeDrainsExclusiveCallerAlreadyEnteringGate()
    {
        using var root = new TemporaryDirectory();
        var options = Options(stripes: 4, segmentBytes: 1024 * 1024);
        var store = await SegmentCoreStore.OpenAsync(root.Path, options);
        var exclusiveGate = GetPrivateField<SemaphoreSlim>(store, "_exclusiveGate");
        await exclusiveGate.WaitAsync();
        await using var transaction = await store.BeginTransactionAsync();
        await transaction.SaveAsync("racing-save", Payload(1, 64));

        Task? commit = null;
        Task? disposal = null;
        try
        {
            commit = transaction.CommitAsync().AsTask();
            await WaitForPositivePrivateCounterAsync(store, "_gateAdmissions");
            disposal = store.DisposeAsync().AsTask();
            await Task.Delay(25);
            Assert.IsFalse(disposal.IsCompleted, "Disposal did not drain the entering exclusive caller.");
        }
        finally
        {
            exclusiveGate.Release();
        }

        _ = await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            () => commit!.WaitAsync(TimeSpan.FromSeconds(5)));
        await disposal!.WaitAsync(TimeSpan.FromSeconds(5));

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.IsNull(await reopened.GetAsync("racing-save"));
    }

    [TestMethod]
    public async Task MutationWal_ConcurrentOpenWalFailureReleasesObjectLogWriter()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4);
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await store.SaveAsync("durable", Payload(1, 64));
            _ = await store.CheckpointAsync();
        }

        var walPath = WalPath(root.Path);
        var validWal = File.ReadAllBytes(walPath);
        CorruptByte(walPath, offset: 0);
        _ = await Assert.ThrowsExactlyAsync<ObjectLogCorruptionException>(
            () => SegmentCoreStore.OpenAsync(root.Path, options).AsTask());

        File.WriteAllBytes(walPath, validWal);
        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        CollectionAssert.AreEqual(Payload(1, 64), await reopened.GetAsync("durable"));
    }

    [TestMethod]
    public async Task MutationWal_ConcurrentObjectLogFailureReleasesWalWriter()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4);
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await store.SaveAsync("durable", Payload(1, 64));
            _ = await store.CheckpointAsync();
        }

        var segmentPath = Directory.EnumerateFiles(
                Path.Combine(root.Path, "stripes"),
                "segment-*.idbseg",
                SearchOption.AllDirectories)
            .First();
        using (var exclusive = new FileStream(
                   segmentPath,
                   FileMode.Open,
                   FileAccess.ReadWrite,
                   FileShare.None))
        {
            _ = await Assert.ThrowsExactlyAsync<IOException>(
                () => SegmentCoreStore.OpenAsync(root.Path, options).AsTask());
        }

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        CollectionAssert.AreEqual(Payload(1, 64), await reopened.GetAsync("durable"));
    }

    [TestMethod]
    public async Task MutationWal_CheckpointPublication_DoesNotBlockNewWrites()
    {
        using var root = new TemporaryDirectory();
        var fileSystem = new FailingDurableFileSystem();
        var options = WalOptions(stripes: 4) with { DurableFileSystem = fileSystem };
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await using (var transaction = await store.BeginTransactionAsync())
            {
                await transaction.SaveAsync("before", Payload(1, 128));
                await transaction.CommitAsync();
            }

            fileSystem.BlockCheckpointPublication();
            var checkpoint = store.CheckpointAsync().AsTask();
            await fileSystem.WaitForCheckpointPublicationAsync().WaitAsync(TimeSpan.FromSeconds(5));

            var concurrentWrite = store.SaveAsync("during", Payload(2, 128)).AsTask();
            var completed = await Task.WhenAny(concurrentWrite, Task.Delay(TimeSpan.FromSeconds(2)));
            Assert.AreSame(concurrentWrite, completed, "Checkpoint file publication held the mutation gate.");
            await concurrentWrite;

            fileSystem.ReleaseCheckpointPublication();
            _ = await checkpoint;
        }

        await using var reopened = await SegmentCoreStore.OpenAsync(
            root.Path,
            options with { DurableFileSystem = PlatformDurableFileSystem.Instance });
        CollectionAssert.AreEqual(Payload(1, 128), await reopened.GetAsync("before"));
        CollectionAssert.AreEqual(Payload(2, 128), await reopened.GetAsync("during"));
    }

    [TestMethod]
    public async Task MutationWal_CheckpointRecyclesCommittedPayloadAndRemainsWritable()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4) with
        {
            CheckpointGenerationsToKeep = 1,
            WalRecycleMinimumReclaimBytes = 0
        };
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            for (var cycle = 0; cycle < 3; cycle++)
            {
                await using var transaction = await store.BeginTransactionAsync();
                for (var index = 0; index < 40; index++)
                {
                    await transaction.SaveAsync(
                        $"cycle-{cycle}-item-{index:D2}",
                        Payload((cycle * 100) + index, 96));
                }

                await transaction.CommitAsync();
                Assert.IsGreaterThan(
                    TransactionWriteAheadLog.FileHeaderSize,
                    new FileInfo(WalPath(root.Path)).Length);
                _ = await store.CheckpointAsync();
                Assert.AreEqual(
                    TransactionWriteAheadLog.FileHeaderSize,
                    new FileInfo(WalPath(root.Path)).Length);
            }
        }

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.AreEqual(120, reopened.Count);
        CollectionAssert.AreEqual(Payload(239, 96), await reopened.GetAsync("cycle-2-item-39"));
    }

    [TestMethod]
    public async Task MutationWal_RetainedPrefixUsesChecksummedRecoveryBoundary()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4) with
        {
            CheckpointGenerationsToKeep = 2,
            WalRecycleMinimumReclaimBytes = 16L * 1024 * 1024,
            WalMaximumBytesBeforeForcedRecycle = 32L * 1024 * 1024
        };
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            for (var index = 0; index < 100; index++)
            {
                await using var transaction = await store.BeginTransactionAsync();
                await transaction.SaveAsync($"seek-{index:D3}", Payload(index, 96));
                await transaction.CommitAsync();
            }

            _ = await store.CheckpointAsync();
        }

        var boundary = Directory.EnumerateFiles(
                Path.Combine(root.Path, "transactions"),
                "wal-boundary-*.idbwbd")
            .Single();
        Assert.IsGreaterThan(0L, new FileInfo(boundary).Length);

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.IsGreaterThan(0L, reopened.Statistics.WalRecoveryPrefixBytesSkipped);
        Assert.AreEqual(100, reopened.Count);
        CollectionAssert.AreEqual(Payload(99, 96), await reopened.GetAsync("seek-099"));
    }

    [TestMethod]
    public async Task MutationWal_CorruptRecoveryBoundaryFallsBackToCompleteWalValidation()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4) with
        {
            CheckpointGenerationsToKeep = 2,
            WalRecycleMinimumReclaimBytes = 16L * 1024 * 1024,
            WalMaximumBytesBeforeForcedRecycle = 32L * 1024 * 1024
        };
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            for (var index = 0; index < 32; index++)
            {
                await using var transaction = await store.BeginTransactionAsync();
                await transaction.SaveAsync($"fallback-{index:D2}", Payload(index, 64));
                await transaction.CommitAsync();
            }

            _ = await store.CheckpointAsync();
        }

        var boundary = Directory.EnumerateFiles(
                Path.Combine(root.Path, "transactions"),
                "wal-boundary-*.idbwbd")
            .Single();
        CorruptLastByte(boundary);

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.AreEqual(0L, reopened.Statistics.WalRecoveryPrefixBytesSkipped);
        Assert.AreEqual(32, reopened.Count);
        CollectionAssert.AreEqual(Payload(31, 64), await reopened.GetAsync("fallback-31"));
    }

    [TestMethod]
    public async Task PagedPrimaryIndex_ReopensWithoutMaterializingCheckpointKeysAndSupportsMutations()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4) with
        {
            PrimaryIndexOptions = new SegmentCorePrimaryIndexOptions
            {
                Mode = SegmentCorePrimaryIndexMode.Paged
            }
        };
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            for (var index = 0; index < 500; index++)
            {
                await store.SaveAsync($"paged-{index:D4}", Payload(index, 80));
            }

            _ = await store.CheckpointAsync();
        }

        Assert.HasCount(
            1,
            Directory.EnumerateFiles(Path.Combine(root.Path, "checkpoints"), "checkpoint-*.idbmap"));
        await using (var reopened = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            Assert.IsTrue(reopened.Statistics.PrimaryIndexIsPaged);
            Assert.AreEqual(500, reopened.Count);
            CollectionAssert.AreEqual(Payload(499, 80), await reopened.GetAsync("paged-0499"));
            await reopened.SaveAsync("paged-0499", Payload(999, 80));
            Assert.IsTrue(await reopened.DeleteAsync("paged-0001"));
            _ = await reopened.CheckpointAsync();
        }

        await using var final = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.IsTrue(final.Statistics.PrimaryIndexIsPaged);
        Assert.AreEqual(499, final.Count);
        Assert.IsNull(await final.GetAsync("paged-0001"));
        CollectionAssert.AreEqual(Payload(999, 80), await final.GetAsync("paged-0499"));
    }

    [TestMethod]
    public async Task PagedBatchMatchesPointReadsAcrossCheckpointsUpdatesDeletesAndMissingKeys()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 2) with
        {
            PrimaryIndexOptions = new() { Mode = SegmentCorePrimaryIndexMode.Paged },
            ReadOptions = new() { MaximumReadWindowBytes = 4096, MaximumReadGapBytes = 512, MaximumOpenReadHandles = 2 }
        };
        var keys = Enumerable.Range(0, 280).Select(i => $"δοκιμή-🍂-{i:D4}").Append(new string('é', 400)).ToArray();
        await using (var writer = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            for (var i = 0; i < keys.Length; i++) await writer.SaveAsync(keys[i], Payload(i, 90));
            await writer.CheckpointAsync();
            await writer.SaveAsync(keys[5], Payload(991, 60));
            await writer.DeleteAsync(keys[6]);
            await writer.SaveAsync("delta", Payload(992, 70));
            await writer.CheckpointAsync();
        }

        await using var store = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.IsTrue(store.Statistics.PrimaryIndexIsPaged);
        await store.DeleteAsync(keys[7]);
        await store.SaveAsync(keys[8], Payload(993, 80));
        await store.SaveAsync("latest", Payload(994, 90));
        var requested = keys.Reverse().Concat(["absent", "latest", "delta", keys[5], keys[7], keys[12]]).ToArray();
        var matches = await store.ReadManyAsync(requested);
        var results = matches.GroupBy(x => x.Key).ToDictionary(x => x.Key, x => x.ToArray());
        foreach (var group in requested.GroupBy(key => key))
        {
            var expected = await store.GetAsync(group.Key);
            if (expected is null)
            {
                Assert.IsFalse(results.ContainsKey(group.Key));
                continue;
            }
            Assert.HasCount(group.Count(), results[group.Key]);
            foreach (var row in results[group.Key]) CollectionAssert.AreEqual(expected, row.Payload);
        }
        Assert.HasCount(requested.Length - 4, matches);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.ReadManyAsync(requested, cancellation.Token).AsTask());
    }

    [TestMethod]
    public void PagedBatchVerifiesExactKeysChecksumsAndHashCollisionsOnEveryRead()
    {
        using var root = new TemporaryDirectory();
        var file = Path.Combine(root.Path, "fixture");
        static byte[] CreateEntry(string key, long lsn)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            var bytes = System.Text.Encoding.UTF8.GetBytes(key);
            writer.Write(bytes.Length);
            writer.Write(bytes);
            writer.Write(0);
            writer.Write(1L);
            writer.Write(128L);
            writer.Write(128);
            writer.Write(lsn);
            return stream.ToArray();
        }

        var first = CreateEntry("first", 1);
        var second = CreateEntry("later", 2);
        File.WriteAllBytes(file, [.. first, .. second]);
        var hash = PrimaryIndexKeyHash.Compute("later"u8);
        using var collision = new PagedPrimaryIndex(file, 0, 1, [hash, hash], [0, first.Length],
            [first.Length, second.Length], [Crc32C.Compute(first), Crc32C.Compute(second)]);
        var output = new PhysicalRead[2];
        Assert.AreEqual(1, collision.ResolveMany(["later"], output, CancellationToken.None));
        Assert.AreEqual(2L, output[0].Locator.Address.Lsn);

        // A matching reference hash is insufficient, even with a correct checksum.
        using var wrongKey = new PagedPrimaryIndex(file, 0, 1, [hash], [0], [first.Length], [Crc32C.Compute(first)]);
        Assert.AreEqual(0, wrongKey.ResolveMany(["later"], output, CancellationToken.None));

        using var index = new PagedPrimaryIndex(file, 0, 1, [hash], [first.Length], [second.Length], [Crc32C.Compute(second)]);
        Assert.AreEqual(2, index.ResolveMany(["later", "later"], output, CancellationToken.None));
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            stream.Position = first.Length + 4;
            stream.WriteByte(0);
        }
        Assert.ThrowsExactly<ObjectLogCorruptionException>(() => index.ResolveMany(["later"], output, CancellationToken.None));
        Assert.ThrowsExactly<ObjectLogCorruptionException>(() => index.ContainsKey("later"));
    }

    [TestMethod]
    public async Task PagedPrimaryIndex_CorruptMapFallsBackToValidatedResidentCheckpoint()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4) with
        {
            PrimaryIndexOptions = new SegmentCorePrimaryIndexOptions
            {
                Mode = SegmentCorePrimaryIndexMode.Paged
            }
        };
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await store.SaveAsync("mapped", Payload(7, 64));
            _ = await store.CheckpointAsync();
        }

        var map = Directory.EnumerateFiles(
                Path.Combine(root.Path, "checkpoints"),
                "checkpoint-*.idbmap")
            .Single();
        CorruptLastByte(map);

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.IsFalse(reopened.Statistics.PrimaryIndexIsPaged);
        CollectionAssert.AreEqual(Payload(7, 64), await reopened.GetAsync("mapped"));
    }

    [TestMethod]
    public async Task OnlineBackup_RestoresOneConsistentWalCheckpointAndSourceRemainsWritable()
    {
        using var root = new TemporaryDirectory();
        var source = Path.Combine(root.Path, "source");
        var backup = Path.Combine(root.Path, "backup");
        var restored = Path.Combine(root.Path, "restored");
        var options = WalOptions(stripes: 4) with
        {
            PrimaryIndexOptions = new SegmentCorePrimaryIndexOptions
            {
                Mode = SegmentCorePrimaryIndexMode.Paged
            }
        };
        SegmentCoreBackupResult backupResult;
        await using (var store = await SegmentCoreStore.OpenAsync(source, options))
        {
            for (var index = 0; index < 200; index++)
            {
                await store.SaveAsync($"backup-{index:D3}", Payload(index, 128));
            }

            await store.SaveAsync("backup-199", Payload(999, 128));
            Assert.IsTrue(await store.DeleteAsync("backup-001"));
            backupResult = await store.BackupAsync(backup);
            await store.SaveAsync("after-backup", Payload(2_000, 64));
        }

        Assert.AreEqual(199, backupResult.Entries);
        Assert.IsGreaterThan(0, backupResult.Files);
        var restoreResult = await SegmentCoreStore.RestoreBackupAsync(
            backup,
            restored,
            options);
        Assert.AreEqual(199, restoreResult.Entries);

        await using var reopened = await SegmentCoreStore.OpenAsync(restored, options);
        Assert.AreEqual(199, reopened.Count);
        Assert.IsTrue(reopened.Statistics.PrimaryIndexIsPaged);
        Assert.IsNull(await reopened.GetAsync("backup-001"));
        Assert.IsNull(await reopened.GetAsync("after-backup"));
        CollectionAssert.AreEqual(Payload(999, 128), await reopened.GetAsync("backup-199"));
        var integrity = await reopened.VerifyIntegrityAsync();
        Assert.IsTrue(integrity.IsValid, string.Join(Environment.NewLine, integrity.Failures));
    }

    [TestMethod]
    public async Task OnlineBackup_RestoresParticipantCommitJournalPrefix()
    {
        using var root = new TemporaryDirectory();
        var source = Path.Combine(root.Path, "participant-source");
        var backup = Path.Combine(root.Path, "participant-backup");
        var restored = Path.Combine(root.Path, "participant-restored");
        var options = Options(stripes: 2, segmentBytes: 64 * 1024) with
        {
            TransactionProtocol = SegmentCoreTransactionProtocol.ParticipantCommit
        };
        await using (var store = await SegmentCoreStore.OpenAsync(source, options))
        {
            await using var transaction = await store.BeginTransactionAsync();
            await transaction.SaveAsync("left", Payload(1, 96));
            await transaction.SaveAsync("right", Payload(2, 96));
            await transaction.CommitAsync();
            _ = await store.BackupAsync(backup);
        }

        _ = await SegmentCoreStore.RestoreBackupAsync(backup, restored, options);
        await using var reopened = await SegmentCoreStore.OpenAsync(restored, options);
        Assert.AreEqual(2, reopened.Count);
        CollectionAssert.AreEqual(Payload(1, 96), await reopened.GetAsync("left"));
        CollectionAssert.AreEqual(Payload(2, 96), await reopened.GetAsync("right"));
    }

    [TestMethod]
    public async Task OnlineBackup_CancellationWhileWaitingForCheckpointCleansStagingAndReleasesCompactionGate()
    {
        using var root = new TemporaryDirectory();
        var source = Path.Combine(root.Path, "source");
        var cancelledBackup = Path.Combine(root.Path, "cancelled-backup");
        var successfulBackup = Path.Combine(root.Path, "successful-backup");
        var fileSystem = new FailingDurableFileSystem();
        var options = WalOptions(stripes: 2) with { DurableFileSystem = fileSystem };
        await using var store = await SegmentCoreStore.OpenAsync(source, options);
        await store.SaveAsync("durable", Payload(1, 128));

        fileSystem.BlockCheckpointPublication();
        var checkpoint = store.CheckpointAsync().AsTask();
        await fileSystem.WaitForCheckpointPublicationAsync();
        using var cancellation = new CancellationTokenSource();
        var interruptedBackup = store.BackupAsync(
            cancelledBackup,
            cancellationToken: cancellation.Token).AsTask();
        cancellation.Cancel();
        try
        {
            _ = await interruptedBackup;
            Assert.Fail("The blocked online backup should observe cancellation.");
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            fileSystem.ReleaseCheckpointPublication();
        }

        _ = await checkpoint;
        Assert.IsFalse(Directory.Exists(cancelledBackup));
        Assert.IsFalse(Directory.EnumerateDirectories(
            root.Path,
            ".cancelled-backup.backup-*",
            SearchOption.TopDirectoryOnly).Any());

        var completed = await store.BackupAsync(successfulBackup).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(1, completed.Entries);
        Assert.IsTrue(Directory.Exists(successfulBackup));
    }

    [TestMethod]
    public async Task RestoreBackup_RejectsChangedBackupFileWithoutPublishingDestination()
    {
        using var root = new TemporaryDirectory();
        var source = Path.Combine(root.Path, "source");
        var backup = Path.Combine(root.Path, "backup");
        var restored = Path.Combine(root.Path, "restored");
        var options = WalOptions(stripes: 2);
        await using (var store = await SegmentCoreStore.OpenAsync(source, options))
        {
            await store.SaveAsync("protected", Payload(5, 64));
            _ = await store.BackupAsync(backup);
        }

        var segment = Directory.EnumerateFiles(backup, "segment-*.idbseg", SearchOption.AllDirectories).First();
        CorruptLastByte(segment);
        _ = await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => SegmentCoreStore.RestoreBackupAsync(backup, restored, options).AsTask());
        Assert.IsFalse(Directory.Exists(restored));
    }

    [TestMethod]
    public async Task RestoreBackup_RejectsUnsupportedRouterBeforePublishingDestination()
    {
        using var root = new TemporaryDirectory();
        var source = Path.Combine(root.Path, "source");
        var backup = Path.Combine(root.Path, "backup");
        var restored = Path.Combine(root.Path, "restored");
        var options = WalOptions(stripes: 2);
        await using (var store = await SegmentCoreStore.OpenAsync(source, options))
        {
            await store.SaveAsync("protected", Payload(6, 64));
            _ = await store.BackupAsync(backup);
        }

        var manifest = Path.Combine(backup, "segment-core-backup.json");
        var json = File.ReadAllText(manifest);
        var changed = json.Replace(
            SegmentCoreStorageFormat.RouterId,
            "unsupported-router-v9",
            StringComparison.Ordinal);
        Assert.AreNotEqual(json, changed);
        File.WriteAllText(manifest, changed);

        _ = await Assert.ThrowsExactlyAsync<SegmentCoreCompatibilityException>(
            () => SegmentCoreStore.RestoreBackupAsync(backup, restored, options).AsTask());
        Assert.IsFalse(Directory.Exists(restored));
    }

    [TestMethod]
    public async Task OnlineBackup_RejectsReparseSourceWithoutPublishingDestination()
    {
        using var root = new TemporaryDirectory();
        var source = Path.Combine(root.Path, "source");
        var backup = Path.Combine(root.Path, "backup");
        var sourceManifest = Path.Combine(source, "storage-format.manifest");
        var originalManifest = Path.Combine(root.Path, "original-storage-format.manifest");
        var linkTarget = Path.Combine(root.Path, "outside-link-target");
        var options = WalOptions(stripes: 2);
        await using var store = await SegmentCoreStore.OpenAsync(source, options);
        await store.SaveAsync("protected", Payload(7, 64));
        File.Move(sourceManifest, originalManifest);
        Directory.CreateDirectory(linkTarget);

        try
        {
            if (!TryCreateDirectoryLink(sourceManifest, linkTarget, out var failure))
            {
                Assert.Inconclusive($"Directory links are unavailable: {failure}");
                return;
            }

            _ = await Assert.ThrowsExactlyAsync<InvalidDataException>(
                () => store.BackupAsync(backup).AsTask());
            Assert.IsFalse(Directory.Exists(backup));
        }
        finally
        {
            try
            {
                Directory.Delete(sourceManifest);
            }
            catch
            {
                // Link cleanup should not hide the security assertion.
            }

            if (!File.Exists(sourceManifest) && File.Exists(originalManifest))
            {
                File.Move(originalManifest, sourceManifest);
            }
        }
    }

    [TestMethod]
    public async Task OnlineBackup_RejectsReparseDestinationParentWithoutWritingOutside()
    {
        using var root = new TemporaryDirectory();
        var source = Path.Combine(root.Path, "source-destination-link");
        var outside = Path.Combine(root.Path, "outside-backup-parent");
        var alias = Path.Combine(root.Path, "backup-parent-link");
        var backup = Path.Combine(alias, "backup");
        Directory.CreateDirectory(outside);
        await using var store = await SegmentCoreStore.OpenAsync(source, WalOptions(stripes: 2));
        await store.SaveAsync("protected", Payload(8, 64));

        try
        {
            if (!TryCreateDirectoryLink(alias, outside, out var failure))
            {
                Assert.Inconclusive($"Directory links are unavailable: {failure}");
                return;
            }

            _ = await Assert.ThrowsExactlyAsync<InvalidDataException>(
                () => store.BackupAsync(backup).AsTask());
            Assert.IsFalse(Directory.Exists(Path.Combine(outside, "backup")));
            Assert.IsFalse(Directory.EnumerateFileSystemEntries(outside).Any());
        }
        finally
        {
            try
            {
                Directory.Delete(alias);
            }
            catch
            {
                // Link cleanup should not hide the security assertion.
            }
        }
    }

    [TestMethod]
    public async Task RestoreBackup_RejectsDirectoryLinkBeforeHashingOrPublishing()
    {
        using var root = new TemporaryDirectory();
        var backup = await CreateBackupForRestoreSecurityTestsAsync(root.Path);
        var restored = Path.Combine(root.Path, "restored-link");
        var options = WalOptions(stripes: 2);
        var segments = Path.Combine(backup, "stripes", "00", "segments");
        var outsideSegments = Path.Combine(root.Path, "outside-segments");
        Directory.Move(segments, outsideSegments);

        try
        {
            if (!TryCreateDirectoryLink(segments, outsideSegments, out var failure))
            {
                Assert.Inconclusive($"Directory links are unavailable: {failure}");
                return;
            }

            _ = await Assert.ThrowsExactlyAsync<InvalidDataException>(
                () => SegmentCoreStore.RestoreBackupAsync(backup, restored, options).AsTask());
            Assert.IsFalse(Directory.Exists(restored));
        }
        finally
        {
            try
            {
                Directory.Delete(segments);
            }
            catch
            {
                // Link cleanup should not hide the security assertion.
            }
        }
    }

    [TestMethod]
    public async Task RestoreBackup_RejectsHardLinkedSourceWithoutChangingOtherName()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            Assert.Inconclusive("This test requires a native transfer adapter.");

        using var root = new TemporaryDirectory();
        var backup = await CreateBackupForRestoreSecurityTestsAsync(root.Path);
        var destination = Path.Combine(root.Path, "restore");
        var source = Path.Combine(backup, "storage-format.manifest");
        var alias = Path.Combine(root.Path, "alias");
        var original = await File.ReadAllBytesAsync(source);
        var linked = OperatingSystem.IsWindows() ? LinkWindows(alias, source, 0) : LinkUnix(source, alias) == 0;
        Assert.IsTrue(linked, $"Unable to create test link ({System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}).");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SegmentCoreStore.RestoreBackupAsync(backup, destination, WalOptions(2)).AsTask());
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(alias));
        Assert.IsFalse(Directory.Exists(destination));
        Assert.IsFalse(Directory.EnumerateDirectories(root.Path, ".restore.restore-*").Any());
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW",
        ExactSpelling = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool LinkWindows(string name, string file, nint security);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int LinkUnix(string file, string name);

    [TestMethod]
    public async Task RestoreBackup_RejectsMissingTransactionFileBeforeOpeningStore()
    {
        using var root = new TemporaryDirectory();
        var backup = await CreateBackupForRestoreSecurityTestsAsync(root.Path);
        var destination = Path.Combine(root.Path, "restore");
        var manifest = Path.Combine(backup, "segment-core-backup.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllBytesAsync(manifest))!;
        var files = node["Files"]!.AsArray();
        var transaction = files.Single(n => n!["RelativePath"]!.GetValue<string>().StartsWith("transactions/", StringComparison.Ordinal));
        Assert.IsTrue(files.Remove(transaction));
        File.Delete(Path.Combine(backup, transaction!["RelativePath"]!.GetValue<string>()));
        await File.WriteAllTextAsync(manifest, node.ToJsonString());

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SegmentCoreStore.RestoreBackupAsync(backup, destination, WalOptions(2)).AsTask());
        StringAssert.Contains(error.Message, "missing required metadata");
        Assert.IsFalse(Directory.Exists(destination));
        Assert.IsFalse(Directory.EnumerateDirectories(root.Path, ".restore.restore-*").Any());
    }

    [TestMethod]
    public async Task RestoreBackup_RejectsUnknownManifestPathBeforeHashingOrPublishing()
    {
        using var root = new TemporaryDirectory();
        var backup = await CreateBackupForRestoreSecurityTestsAsync(root.Path);
        var restored = Path.Combine(root.Path, "restored-unknown");
        var manifestPath = Path.Combine(backup, "segment-core-backup.json");
        const string originalPath = "storage-format.manifest";
        const string changedPath = "unknown-extra.bin";
        File.Copy(Path.Combine(backup, originalPath), Path.Combine(backup, changedPath));
        var json = await File.ReadAllTextAsync(manifestPath);
        var changed = json.Replace(
            $"\"RelativePath\": \"{originalPath}\"",
            $"\"RelativePath\": \"{changedPath}\"",
            StringComparison.Ordinal);
        Assert.AreNotEqual(json, changed);
        await File.WriteAllTextAsync(manifestPath, changed);

        _ = await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => SegmentCoreStore.RestoreBackupAsync(
                backup,
                restored,
                WalOptions(stripes: 2)).AsTask());
        Assert.IsFalse(Directory.Exists(restored));
    }

    [TestMethod]
    public async Task RestoreBackup_AdmissionRejectsManifestBeforeDeserialization()
    {
        using var root = new TemporaryDirectory();
        var backup = await CreateBackupForRestoreSecurityTestsAsync(root.Path);
        var restored = Path.Combine(root.Path, "restored-manifest-limit");
        var manifestLength = new FileInfo(Path.Combine(backup, "segment-core-backup.json")).Length;
        Assert.IsGreaterThan(1, manifestLength);

        _ = await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => SegmentCoreStore.RestoreBackupAsync(
                backup,
                restored,
                WalOptions(stripes: 2),
                new SegmentCoreRestoreOptions
                {
                    MaximumManifestBytes = manifestLength - 1
                },
                CancellationToken.None).AsTask());
        Assert.IsFalse(Directory.Exists(restored));
    }

    [TestMethod]
    public async Task RestoreBackup_AdmissionEnforcesMaximumDurationBeforePublishing()
    {
        using var root = new TemporaryDirectory();
        var backup = await CreateBackupForRestoreSecurityTestsAsync(root.Path);
        var restored = Path.Combine(root.Path, "restored-duration-limit");

        _ = await Assert.ThrowsExactlyAsync<TimeoutException>(
            () => SegmentCoreStore.RestoreBackupAsync(
                backup,
                restored,
                WalOptions(stripes: 2),
                new SegmentCoreRestoreOptions
                {
                    MaximumDuration = TimeSpan.FromTicks(1)
                },
                CancellationToken.None).AsTask());
        Assert.IsFalse(Directory.Exists(restored));
    }

    [TestMethod]
    public async Task RestoreBackup_CallerCancellationStaysDistinctFromDeadline()
    {
        using var root = new TemporaryDirectory();
        var restored = Path.Combine(root.Path, "restored-cancelled");
        var cancelled = new CancellationToken(canceled: true);
        var error = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            SegmentCoreStore.RestoreBackupAsync(Path.Combine(root.Path, "backup"), restored, WalOptions(stripes: 2),
                new SegmentCoreRestoreOptions { MaximumDuration = TimeSpan.FromTicks(1) }, cancelled).AsTask());
        Assert.AreEqual(cancelled, error.CancellationToken);
        Assert.IsFalse(Directory.Exists(restored));
    }

    [TestMethod]
    public async Task RestoreBackup_AdmissionRejectsFileCountTotalAndPerFileLimits()
    {
        using var root = new TemporaryDirectory();
        var backup = await CreateBackupForRestoreSecurityTestsAsync(root.Path);
        var storeOptions = WalOptions(stripes: 2);
        var payloadFiles = SegmentCoreBackupFiles.ReadAndValidateManifest(backup).Files
            .Select(file => file.Length)
            .ToArray();
        Assert.IsGreaterThan(1, payloadFiles.Length);
        var totalBytes = payloadFiles.Sum();
        var largestFile = payloadFiles.Max();
        Assert.IsGreaterThan(1, largestFile);
        Assert.IsGreaterThan(largestFile, totalBytes);

        var fileCountDestination = Path.Combine(root.Path, "restored-file-count-limit");
        _ = await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => SegmentCoreStore.RestoreBackupAsync(
                backup,
                fileCountDestination,
                storeOptions,
                new SegmentCoreRestoreOptions
                {
                    MaximumFiles = payloadFiles.Length - 1
                },
                CancellationToken.None).AsTask());
        Assert.IsFalse(Directory.Exists(fileCountDestination));

        var perFileDestination = Path.Combine(root.Path, "restored-per-file-limit");
        _ = await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => SegmentCoreStore.RestoreBackupAsync(
                backup,
                perFileDestination,
                storeOptions,
                new SegmentCoreRestoreOptions
                {
                    MaximumFileBytes = largestFile - 1
                },
                CancellationToken.None).AsTask());
        Assert.IsFalse(Directory.Exists(perFileDestination));

        var totalDestination = Path.Combine(root.Path, "restored-total-limit");
        _ = await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => SegmentCoreStore.RestoreBackupAsync(
                backup,
                totalDestination,
                storeOptions,
                new SegmentCoreRestoreOptions
                {
                    MaximumTotalBytes = totalBytes - 1,
                    MaximumFileBytes = largestFile
                },
                CancellationToken.None).AsTask());
        Assert.IsFalse(Directory.Exists(totalDestination));
    }

    [TestMethod]
    public async Task RestoreBackup_AdmissionRejectsInsufficientFreeSpaceBeforeStaging()
    {
        using var root = new TemporaryDirectory();
        var backup = await CreateBackupForRestoreSecurityTestsAsync(root.Path);
        var restored = Path.Combine(root.Path, "restored-free-space-limit");

        _ = await Assert.ThrowsExactlyAsync<IOException>(
            () => SegmentCoreStore.RestoreBackupAsync(
                backup,
                restored,
                WalOptions(stripes: 2),
                new SegmentCoreRestoreOptions
                {
                    RequireFreeSpaceAdmission = true,
                    MinimumFreeSpaceReserveBytes = long.MaxValue
                },
                CancellationToken.None).AsTask());
        Assert.IsFalse(Directory.Exists(restored));
    }

    [TestMethod]
    public async Task MutationWal_RecyclingPreservesPriorCheckpointFallback()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4) with
        {
            CheckpointGenerationsToKeep = 2,
            WalRecycleMinimumReclaimBytes = 0
        };
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await using (var first = await store.BeginTransactionAsync())
            {
                await first.SaveAsync("first", Payload(1, 64));
                await first.CommitAsync();
            }

            _ = await store.CheckpointAsync();
            await using (var second = await store.BeginTransactionAsync())
            {
                await second.SaveAsync("second", Payload(2, 64));
                await second.CommitAsync();
            }

            _ = await store.CheckpointAsync();
            Assert.IsGreaterThan(
                TransactionWriteAheadLog.FileHeaderSize,
                new FileInfo(WalPath(root.Path)).Length);
        }

        var newest = Directory.EnumerateFiles(
                Path.Combine(root.Path, "checkpoints"),
                "checkpoint-*.idbidx")
            .OrderByDescending(static path => path, StringComparer.Ordinal)
            .First();
        CorruptLastByte(newest);

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.AreEqual(2, reopened.Count);
        Assert.AreEqual(1L, reopened.Statistics.CheckpointGeneration);
        CollectionAssert.AreEqual(Payload(2, 64), await reopened.GetAsync("second"));
    }

    [TestMethod]
    public async Task MutationWal_CorruptIncrementalCheckpointFallsBackAndReplaysItsTransaction()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4) with { CheckpointGenerationsToKeep = 2 };
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            for (var generation = 1; generation <= 3; generation++)
            {
                await using var transaction = await store.BeginTransactionAsync();
                await transaction.SaveAsync($"delta-{generation}", Payload(generation, 96));
                await transaction.CommitAsync();
                _ = await store.CheckpointAsync();
            }
        }

        var delta = Directory.EnumerateFiles(
                Path.Combine(root.Path, "checkpoints"),
                "checkpoint-*.idbdlt")
            .Single();
        CorruptLastByte(delta);

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.AreEqual(3, reopened.Count);
        Assert.AreEqual(2L, reopened.Statistics.CheckpointGeneration);
        CollectionAssert.AreEqual(Payload(3, 96), await reopened.GetAsync("delta-3"));
    }

    [TestMethod]
    public async Task MutationWal_IndependentIncrementalFallbackBoundsWalToTwoCheckpointIntervals()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4) with
        {
            CheckpointGenerationsToKeep = 2,
            WalRecycleMinimumReclaimBytes = 0
        };
        var retainedIntervalBytes = 0L;
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            for (var cycle = 0; cycle < 4; cycle++)
            {
                await using var transaction = await store.BeginTransactionAsync();
                await transaction.SaveAsync($"bounded-{cycle}", Payload(cycle, 128));
                await transaction.CommitAsync();
                _ = await store.CheckpointAsync();
                var walBytes = new FileInfo(WalPath(root.Path)).Length;
                if (cycle == 0)
                {
                    Assert.AreEqual(TransactionWriteAheadLog.FileHeaderSize, walBytes);
                }
                else if (cycle == 1)
                {
                    retainedIntervalBytes = walBytes;
                    Assert.IsGreaterThan(TransactionWriteAheadLog.FileHeaderSize, walBytes);
                }
                else
                {
                    var maximum = TransactionWriteAheadLog.FileHeaderSize
                        + (2 * (retainedIntervalBytes - TransactionWriteAheadLog.FileHeaderSize));
                    Assert.IsLessThanOrEqualTo(maximum, walBytes);
                }
            }
        }

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.AreEqual(4, reopened.Count);
    }

    [TestMethod]
    public async Task Compact_RewritesLiveFramesReclaimsOldSegmentsAndReopens()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4) with
        {
            CheckpointGenerationsToKeep = 2,
            LogOptions = WalOptions(stripes: 4).LogOptions with { MaxSegmentBytes = 16 * 1024 }
        };
        SegmentCoreCompactionResult result;
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            for (var index = 0; index < 300; index++)
            {
                await store.SaveAsync($"compact-{index:D4}", Payload(index, 256));
            }

            for (var index = 0; index < 300; index++)
            {
                await store.SaveAsync($"compact-{index:D4}", Payload(index + 1000, 256));
            }

            _ = await store.CheckpointAsync();
            result = await store.CompactAsync();
            Assert.AreEqual(300, result.LiveEntries);
            Assert.AreEqual(300L, result.FramesCopied);
            Assert.IsGreaterThan(0L, result.BytesReclaimed);
        }

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.AreEqual(300, reopened.Count);
        CollectionAssert.AreEqual(Payload(1299, 256), await reopened.GetAsync("compact-0299"));
        Assert.HasCount(300, await reopened.ReadAllAsync());
    }

    [TestMethod]
    public async Task MutationWal_RecycleReplacementFailureFaultsStoreAndReopensSafely()
    {
        foreach (var failAfterReplace in new[] { false, true })
        {
            using var root = new TemporaryDirectory();
            var fileSystem = new FailingDurableFileSystem
            {
                FailOnReplace = 1,
                FailAfterReplace = failAfterReplace
            };
            var options = WalOptions(stripes: 4) with
            {
                CheckpointGenerationsToKeep = 1,
                WalRecycleMinimumReclaimBytes = 0,
                DurableFileSystem = fileSystem
            };
            await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
            {
                await using var transaction = await store.BeginTransactionAsync();
                await transaction.SaveAsync("durable", Payload(1, 64));
                await transaction.CommitAsync();

                _ = await Assert.ThrowsExactlyAsync<IOException>(() => store.CheckpointAsync().AsTask());
                _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                    () => store.GetAsync("durable").AsTask());
            }

            await using var reopened = await SegmentCoreStore.OpenAsync(
                root.Path,
                options with { DurableFileSystem = PlatformDurableFileSystem.Instance });
            CollectionAssert.AreEqual(Payload(1, 64), await reopened.GetAsync("durable"));
        }
    }

    [TestMethod]
    public async Task MutationWal_MissingRecycledCoordinatorIsRejected()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4) with { CheckpointGenerationsToKeep = 1 };
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await using var transaction = await store.BeginTransactionAsync();
            await transaction.SaveAsync("durable", Payload(1, 64));
            await transaction.CommitAsync();
            _ = await store.CheckpointAsync();
        }

        File.Delete(WalPath(root.Path));
        _ = await Assert.ThrowsExactlyAsync<ObjectLogCorruptionException>(
            () => SegmentCoreStore.OpenAsync(root.Path, options).AsTask());
    }

    [TestMethod]
    public async Task MutationWal_RecoveryPreservesExplicitAndImplicitSameKeyOrder()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4);
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await store.SaveAsync("ordered", Payload(0, 64));
            await using (var first = await store.BeginTransactionAsync())
            {
                await first.SaveAsync("ordered", Payload(1, 64));
                await first.CommitAsync();
            }

            await store.SaveAsync("ordered", Payload(2, 64));
            await using (var deletion = await store.BeginTransactionAsync())
            {
                Assert.IsTrue(await deletion.DeleteAsync("ordered"));
                await deletion.CommitAsync();
            }

            await store.SaveAsync("ordered", Payload(3, 64));
        }

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        CollectionAssert.AreEqual(Payload(3, 64), await reopened.GetAsync("ordered"));
    }

    [TestMethod]
    public async Task MutationWal_IgnoresAbandonedPrepareAndDoesNotCheckpointItsTransactionId()
    {
        using var root = new TemporaryDirectory();
        var options = WalOptions(stripes: 4);
        await using (var empty = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
        }

        await using (var writer = await StripedObjectLogProbeWriter.OpenAsync(
                         root.Path,
                         options.LogOptions))
        {
            _ = await writer.AppendTransactionalAsync(
                ObjectLogRecordKind.Put,
                "abandoned",
                Payload(1, 64),
                transactionId: 42);
        }

        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            Assert.IsNull(await store.GetAsync("abandoned"));
            _ = await store.CheckpointAsync();
            await using var committed = await store.BeginTransactionAsync();
            await committed.SaveAsync("committed", Payload(2, 64));
            await committed.CommitAsync();
        }

        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.IsNull(await reopened.GetAsync("abandoned"));
        CollectionAssert.AreEqual(Payload(2, 64), await reopened.GetAsync("committed"));
    }

    [TestMethod]
    public async Task TransactionProtocol_CannotChangeForAnExistingStore()
    {
        using var root = new TemporaryDirectory();
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, WalOptions(stripes: 4)))
        {
            await store.SaveAsync("value", Payload(1, 32));
        }

        _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => SegmentCoreStore.OpenAsync(
                root.Path,
                Options(stripes: 4, segmentBytes: 1024 * 1024)).AsTask());
    }

    [TestMethod]
    public async Task MutationWal_ExplicitCommitUsesOneDurabilityFlush()
    {
        using var root = new TemporaryDirectory();
        var fileSystem = new FailingDurableFileSystem();
        var options = WalOptions(stripes: 8) with { DurableFileSystem = fileSystem };
        await using var store = await SegmentCoreStore.OpenAsync(root.Path, options);
        var before = fileSystem.FileFlushCount;
        await using var transaction = await store.BeginTransactionAsync();
        for (var index = 0; index < 64; index++)
        {
            await transaction.SaveAsync($"flush-{index:D2}", Payload(index, 64));
        }

        await transaction.CommitAsync();

        Assert.AreEqual(1, fileSystem.FileFlushCount - before);
    }

    [TestMethod]
    public async Task MutationWal_ConcurrentTransactionsShareDurabilityFlushes()
    {
        using var root = new TemporaryDirectory();
        var fileSystem = new FailingDurableFileSystem();
        var baseOptions = WalOptions(stripes: 8);
        var options = baseOptions with
        {
            DurableFileSystem = fileSystem,
            LogOptions = baseOptions.LogOptions with
            {
                GroupCommitDelay = TimeSpan.FromMilliseconds(10),
                MaximumBatchRecords = 64
            }
        };
        await using var store = await SegmentCoreStore.OpenAsync(root.Path, options);
        var transactions = new ISegmentCoreTransaction[16];
        for (var index = 0; index < transactions.Length; index++)
        {
            transactions[index] = await store.BeginTransactionAsync();
            await transactions[index].SaveAsync($"group-{index:D2}", Payload(index, 64));
        }

        var before = fileSystem.FileFlushCount;
        try
        {
            await Task.WhenAll(transactions.Select(transaction => transaction.CommitAsync().AsTask()));
        }
        finally
        {
            await Task.WhenAll(transactions.Select(transaction => transaction.DisposeAsync().AsTask()));
        }

        var flushes = fileSystem.FileFlushCount - before;
        Assert.IsGreaterThan(0, flushes);
        Assert.IsLessThan(transactions.Length, flushes);
        Assert.AreEqual(transactions.Length, store.Count);
    }

    [TestMethod]
    public async Task MutationWal_FlushFailureFaultsStoreAndRecoveryIsAllOrNothing()
    {
        using var root = new TemporaryDirectory();
        var fileSystem = new FailingDurableFileSystem();
        var options = WalOptions(stripes: 4) with { DurableFileSystem = fileSystem };
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await using var transaction = await store.BeginTransactionAsync();
            await transaction.SaveAsync("uncertain-a", Payload(1, 128));
            await transaction.SaveAsync("uncertain-b", Payload(2, 128));
            fileSystem.FailOnFileFlush = fileSystem.FileFlushCount + 1;

            _ = await Assert.ThrowsExactlyAsync<IOException>(() => transaction.CommitAsync().AsTask());
            Assert.AreEqual(SegmentCoreTransactionState.Faulted, transaction.State);
            _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => store.GetAsync("uncertain-a").AsTask());
        }

        await using var reopened = await SegmentCoreStore.OpenAsync(
            root.Path,
            options with { DurableFileSystem = PlatformDurableFileSystem.Instance });
        var recoveredA = await reopened.GetAsync("uncertain-a");
        var recoveredB = await reopened.GetAsync("uncertain-b");
        Assert.AreEqual(recoveredA is null, recoveredB is null);
    }

    [TestMethod]
    public async Task StorageOverloads_AcceptOwnedHandleAndRejectForeignHandle()
    {
        using var firstRoot = new TemporaryDirectory();
        using var secondRoot = new TemporaryDirectory();
        await using var first = await OpenAsync(firstRoot.Path);
        await using var second = await OpenAsync(secondRoot.Path);
        await using var owned = await first.BeginTransactionAsync();
        await using var foreign = await second.BeginTransactionAsync();

        await first.SaveAsync("owned", Payload(1, 64), owned);
        _ = await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => first.SaveAsync("foreign", Payload(2, 64), foreign).AsTask());
        await owned.CommitAsync();

        CollectionAssert.AreEqual(Payload(1, 64), await first.GetAsync("owned"));
        Assert.IsNull(await first.GetAsync("foreign"));
    }

    [TestMethod]
    public async Task TransactionEvents_ArePostTransitionObserversAndCannotChangeOutcome()
    {
        using var root = new TemporaryDirectory();
        await using var store = await OpenAsync(root.Path);
        var states = new List<SegmentCoreTransactionState>();
        store.TransactionStateChanged += (_, arguments) =>
        {
            states.Add(arguments.State);
            throw new InvalidOperationException("Observer failures must be isolated.");
        };

        await using var transaction = await store.BeginTransactionAsync();
        await transaction.SaveAsync("alpha", Payload(1, 64));
        await transaction.CommitAsync();

        CollectionAssert.AreEqual(
            new[]
            {
                SegmentCoreTransactionState.Active,
                SegmentCoreTransactionState.Committing,
                SegmentCoreTransactionState.Committed
            },
            states);
        CollectionAssert.AreEqual(Payload(1, 64), await store.GetAsync("alpha"));
    }

    private static ValueTask<SegmentCoreStore> OpenAsync(string root) =>
        SegmentCoreStore.OpenAsync(root, Options(stripes: 8, segmentBytes: 1024 * 1024));

    private static SegmentCoreOptions Options(int stripes, long segmentBytes) => new()
    {
        LogOptions = new StripedObjectLogProbeOptions
        {
            StripeCount = stripes,
            MaximumBatchRecords = 64,
            MaxSegmentBytes = segmentBytes,
            DurabilityStrategy = ObjectLogDurabilityStrategy.WriteThrough
        }
    };

    private static SegmentCoreOptions WalOptions(int stripes) =>
        Options(stripes, 1024 * 1024) with
        {
            TransactionProtocol = SegmentCoreTransactionProtocol.MutationWriteAheadLog,
            LogOptions = Options(stripes, 1024 * 1024).LogOptions with
            {
                DurabilityStrategy = ObjectLogDurabilityStrategy.ExplicitFlush
            }
        };

    private static byte[] Payload(int seed, int length)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static T GetPrivateField<T>(SegmentCoreStore store, string name)
        where T : class
        => typeof(SegmentCoreStore)
               .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?
               .GetValue(store) as T
           ?? throw new InvalidOperationException($"SegmentCoreStore field '{name}' was not found.");

    private static async Task WaitForPositivePrivateCounterAsync(
        SegmentCoreStore store,
        string name)
    {
        var field = typeof(SegmentCoreStore).GetField(
            name,
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"SegmentCoreStore field '{name}' was not found.");
        var deadline = Stopwatch.StartNew();
        while ((int)field.GetValue(store)! <= 0)
        {
            if (deadline.Elapsed >= TimeSpan.FromSeconds(5))
            {
                Assert.Fail($"SegmentCoreStore field '{name}' did not become positive.");
            }

            await Task.Delay(1);
        }
    }

    private static async Task<string> CreateBackupForRestoreSecurityTestsAsync(string root)
    {
        var source = Path.Combine(root, "security-source");
        var backup = Path.Combine(root, "security-backup");
        await using (var store = await SegmentCoreStore.OpenAsync(source, WalOptions(stripes: 2)))
        {
            await store.SaveAsync("first", Payload(31, 256));
            await store.SaveAsync("second", Payload(32, 512));
            _ = await store.BackupAsync(backup);
        }

        return backup;
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath, out string failure)
    {
        try
        {
            _ = Directory.CreateSymbolicLink(linkPath, targetPath);
            failure = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
                                          or IOException
                                          or PlatformNotSupportedException
                                          or NotSupportedException)
        {
            failure = exception.Message;
        }

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var startInfo = new ProcessStartInfo("cmd.exe")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add("mklink");
            startInfo.ArgumentList.Add("/J");
            startInfo.ArgumentList.Add(linkPath);
            startInfo.ArgumentList.Add(targetPath);
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start the junction helper.");
            process.WaitForExit();
            if (process.ExitCode == 0 && Directory.Exists(linkPath))
            {
                failure = string.Empty;
                return true;
            }

            failure = process.StandardError.ReadToEnd();
            if (string.IsNullOrWhiteSpace(failure))
            {
                failure = process.StandardOutput.ReadToEnd();
            }
        }
        catch (Exception exception)
        {
            failure = exception.Message;
        }

        return false;
    }

    private static string WalPath(string root) => Path.Combine(
        root,
        "transactions",
        "mutation-wal.idbwal");

    private static void CorruptLastByte(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        stream.Position = stream.Length - 1;
        var value = stream.ReadByte();
        Assert.AreNotEqual(-1, value);
        stream.Position = stream.Length - 1;
        stream.WriteByte((byte)(value ^ 0xFF));
        stream.Flush(flushToDisk: true);
    }

    private static void CorruptByte(string path, long offset)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.IsTrue(offset >= 0 && offset < stream.Length);
        stream.Position = offset;
        var value = stream.ReadByte();
        Assert.AreNotEqual(-1, value);
        stream.Position = offset;
        stream.WriteByte((byte)(value ^ 0xFF));
        stream.Flush(flushToDisk: true);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "InterfaceDbSegmentCoreTests",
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
                // Test cleanup should not hide the assertion result.
            }
        }
    }

    [TestMethod]
    public async Task RestoreBackup_RefusesForeignContentInStagingAndLeavesItForReview()
    {
        using var root = new TemporaryDirectory();
        var backup = await CreateBackupForRestoreSecurityTestsAsync(root.Path);
        var destination = Path.Combine(root.Path, "restore");
        string? foreign = null;
        var fs = new TransferHook(() =>
        {
            var stage = Directory.EnumerateDirectories(root.Path, ".restore.restore-*").Single();
            // Find the actual copy directory even if the implementation uses a private container.
            var payload = Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).First();
            foreign = Path.Combine(Path.GetDirectoryName(payload)!, "unrelated.txt");
            File.WriteAllText(foreign, "belongs to another writer");
        });
        _ = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            SegmentCoreStore.RestoreBackupAsync(backup, destination,
                WalOptions(2) with { DurableFileSystem = fs }).AsTask());
        Assert.IsFalse(Directory.Exists(destination));
        Assert.IsNotNull(foreign);
        Assert.AreEqual("belongs to another writer", File.ReadAllText(foreign));
    }

    [TestMethod]
    public async Task RestoreBackup_AbortedFlushDoesNotDeleteAnUnrelatedStagingEntry()
    {
        using var root = new TemporaryDirectory();
        var backup = await CreateBackupForRestoreSecurityTestsAsync(root.Path);
        var destination = Path.Combine(root.Path, "restore");
        string? foreign = null;
        var fs = new TransferHook(() =>
        {
            var stage = Directory.EnumerateDirectories(root.Path, ".restore.restore-*").Single();
            foreign = Path.Combine(stage, "other-operation.txt");
            File.WriteAllText(foreign, "keep");
            throw new IOException("Interrupted transfer");
        });
        _ = await Assert.ThrowsExactlyAsync<IOException>(() =>
            SegmentCoreStore.RestoreBackupAsync(backup, destination,
                WalOptions(2) with { DurableFileSystem = fs }).AsTask());
        Assert.IsFalse(Directory.Exists(destination));
        Assert.IsNotNull(foreign);
        Assert.IsTrue(File.Exists(foreign));
        Assert.AreEqual("keep", File.ReadAllText(foreign));
    }

    [TestMethod]
    public async Task RestoreBackup_ReplacingParentCannotRedirectPublication()
    {
        using var root = new TemporaryDirectory();
        var backup = await CreateBackupForRestoreSecurityTestsAsync(root.Path);
        var parent = Directory.CreateDirectory(Path.Combine(root.Path, "parent")).FullName;
        var original = Path.Combine(root.Path, "original");
        var outside = Directory.CreateDirectory(Path.Combine(root.Path, "outside")).FullName;
        var destination = Path.Combine(parent, "restore");
        var moved = false;
        var attempted = false;
        var fs = new TransferHook(() =>
        {
            attempted = true;
            try { Directory.Move(parent, original); }
            catch (IOException) when (OperatingSystem.IsWindows()) { return; }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return; }
            moved = true;
            if (!TryCreateDirectoryLink(parent, outside, out var failure)) Assert.Fail(failure);
        });
        try
        {
            try
            {
                await SegmentCoreStore.RestoreBackupAsync(backup, destination,
                    WalOptions(2) with { DurableFileSystem = fs });
                Assert.IsFalse(moved);
                Assert.IsTrue(Directory.Exists(destination));
            }
            catch (Exception exception) when (moved && exception is InvalidDataException or IOException)
            {
                Assert.IsFalse(Directory.Exists(Path.Combine(original, "restore")));
                Assert.IsFalse(Directory.EnumerateFileSystemEntries(original).Any());
            }
            Assert.IsTrue(attempted);
            Assert.IsFalse(Directory.EnumerateFileSystemEntries(outside).Any());
        }
        finally
        {
            if (moved && Directory.Exists(parent)) Directory.Delete(parent);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RestoreBackup_RejectsSourceDirectorySwapAfterValidation(bool useLink)
    {
        using var root = new TemporaryDirectory();
        var backup = await CreateBackupForRestoreSecurityTestsAsync(root.Path);
        var original = Path.Combine(backup, "stripes", "00", "segments");
        var moved = Path.Combine(root.Path, "was-original");
        var destination = Path.Combine(root.Path, "dest");
        var redirected = false;
        var fs = new TransferHook(() =>
        {
            Directory.Move(original, moved);
            if (useLink)
            {
                if (!TryCreateDirectoryLink(original, moved, out var reason)) Assert.Fail(reason);
                redirected = true;
            }
            else
            {
                Directory.CreateDirectory(original);
                // Even identical bytes are not proof that the source is the directory we approved.
                foreach (var file in Directory.EnumerateFiles(moved))
                    File.Copy(file, Path.Combine(original, Path.GetFileName(file)));
            }
        });
        try
        {
            _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
                SegmentCoreStore.RestoreBackupAsync(backup, destination,
                    WalOptions(2) with { DurableFileSystem = fs }).AsTask());
            Assert.IsTrue(Directory.Exists(moved));
            Assert.IsFalse(Directory.Exists(destination));
            Assert.IsFalse(Directory.EnumerateDirectories(root.Path, ".dest.restore-*").Any());
        }
        finally
        {
            if (redirected) Directory.Delete(original);
        }
    }

    [TestMethod]
    public async Task RestoreBackup_ConcurrentDestinationCreationCannotBeOverwritten()
    {
        using var root = new TemporaryDirectory();
        var backup = await CreateBackupForRestoreSecurityTestsAsync(root.Path);
        var destination = Path.Combine(root.Path, "restore");
        var fs = new TransferHook(() => Directory.CreateDirectory(destination));
        _ = await Assert.ThrowsAsync<IOException>(() => SegmentCoreStore.RestoreBackupAsync(
            backup, destination, WalOptions(2) with { DurableFileSystem = fs }).AsTask());
        Assert.IsTrue(Directory.Exists(destination));
        Assert.IsFalse(Directory.EnumerateFileSystemEntries(destination).Any());
        Assert.IsFalse(Directory.EnumerateDirectories(root.Path, ".restore.restore-*").Any());
    }

    [TestMethod]
    public async Task RestoreBackup_AbortedTransferAndLateQuotaFailureCleanOwnedEntries()
    {
        using var root = new TemporaryDirectory();
        var backup = await CreateBackupForRestoreSecurityTestsAsync(root.Path);
        var destination = Path.Combine(root.Path, "restore");
        using var cancelled = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(() => SegmentCoreStore.RestoreBackupAsync(backup, destination,
            WalOptions(2) with { DurableFileSystem = new TransferHook(cancelled.Cancel) }, cancelled.Token).AsTask());
        Assert.IsFalse(Directory.Exists(destination));
        Assert.IsFalse(Directory.EnumerateDirectories(root.Path, ".restore.restore-*").Any());

        var code = OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28;
        var exhausted = new TransferHook(() => throw new IOException("Quota exhausted on flush.", code));
        var error = await Assert.ThrowsAsync<IOException>(() => SegmentCoreStore.RestoreBackupAsync(
            backup, destination, WalOptions(2) with { DurableFileSystem = exhausted }).AsTask());
        Assert.AreEqual(code, error.HResult);
        Assert.IsFalse(Directory.Exists(destination));
        Assert.IsFalse(Directory.EnumerateDirectories(root.Path, ".restore.restore-*").Any());
        await SegmentCoreStore.RestoreBackupAsync(backup, destination, WalOptions(2));
        await using var restored = await SegmentCoreStore.OpenAsync(destination, WalOptions(2));
        Assert.AreEqual(2, restored.Count);
    }

    [TestMethod]
    public async Task RestoreBackup_ForeignSourceFilesRemainOutsideThePublishedStore()
    {
        using var root = new TemporaryDirectory();
        var backup = await CreateBackupForRestoreSecurityTestsAsync(root.Path);
        var extra = Path.Combine(backup, "unrelated.txt");
        await File.WriteAllTextAsync(extra, "untouched");
        var destination = Path.Combine(root.Path, "restore");
        await SegmentCoreStore.RestoreBackupAsync(backup, destination, WalOptions(2));
        Assert.IsFalse(File.Exists(Path.Combine(destination, "unrelated.txt")));
        Assert.AreEqual("untouched", await File.ReadAllTextAsync(extra));
    }

    [TestMethod]
    public async Task RestoreBackup_RejectsInPlaceContentChangeAtPublication()
    {
        using var root = new TemporaryDirectory();
        var backup = await CreateBackupForRestoreSecurityTestsAsync(root.Path);
        var destination = Path.Combine(root.Path, "restore");
        var changed = false;
        var fs = new TransferHook(() => { }, dir =>
        {
            if (changed || !File.Exists(Path.Combine(dir, "storage-format.manifest"))) return;
            var path = Path.Combine(dir, "storage-format.manifest");
            var bytes = File.ReadAllBytes(path);
            bytes[^1] ^= 1;
            File.WriteAllBytes(path, bytes);
            changed = true;
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => SegmentCoreStore.RestoreBackupAsync(
            backup, destination, WalOptions(2) with { DurableFileSystem = fs }).AsTask());
        Assert.IsTrue(changed);
        Assert.IsFalse(Directory.Exists(destination));
        Assert.IsFalse(Directory.EnumerateDirectories(root.Path, ".restore.restore-*").Any());
    }

    private sealed class TransferHook(Action onFirstFlush, Action<string>? onDirectory = null) : IDurableFileSystem
    {
        private int _invoked;
        private static IDurableFileSystem Inner => PlatformDurableFileSystem.Instance;
        public string DirectoryFlushStrategy => Inner.DirectoryFlushStrategy;
        public void FlushFile(SafeFileHandle handle)
        {
            Inner.FlushFile(handle);
            if (Interlocked.Exchange(ref _invoked, 1) == 0) onFirstFlush();
        }
        public void PublishFile(string temporaryPath, string finalPath) => Inner.PublishFile(temporaryPath, finalPath);
        public void ReplaceFile(string temporaryPath, string finalPath) => Inner.ReplaceFile(temporaryPath, finalPath);
        public void FlushDirectory(string directoryPath)
        {
            Inner.FlushDirectory(directoryPath);
            onDirectory?.Invoke(directoryPath);
        }
    }

    private sealed class FailingDurableFileSystem : IDurableFileSystem
    {
        private int _fileFlushCount;
        private int _replaceCount;
        private TaskCompletionSource _checkpointPublication = NewSignal();
        private readonly ManualResetEventSlim _checkpointPublicationRelease = new(initialState: true);
        private TaskCompletionSource _blockedFileFlush = NewSignal();
        private readonly ManualResetEventSlim _fileFlushRelease = new(initialState: true);
        private int _blockCheckpointPublication;
        private int _blockFileFlushes;
        private int _failNextCommitJournalFlush;
        private int _commitJournalFlushFailures;

        public int FileFlushCount => Volatile.Read(ref _fileFlushCount);
        public int CommitJournalFlushFailures => Volatile.Read(ref _commitJournalFlushFailures);

        public void FailNextCommitJournalFlush() => Volatile.Write(ref _failNextCommitJournalFlush, 1);

        public int? FailOnFileFlush { get; set; }

        public int? FailOnReplace { get; set; }

        public bool FailAfterReplace { get; set; }

        public string DirectoryFlushStrategy => "fault-injection wrapper";

        public void BlockCheckpointPublication()
        {
            _checkpointPublication = NewSignal();
            _checkpointPublicationRelease.Reset();
            Volatile.Write(ref _blockCheckpointPublication, 1);
        }

        public Task WaitForCheckpointPublicationAsync() => _checkpointPublication.Task;

        public void ReleaseCheckpointPublication()
        {
            Volatile.Write(ref _blockCheckpointPublication, 0);
            _checkpointPublicationRelease.Set();
        }

        public void BlockFileFlushes()
        {
            _blockedFileFlush = NewSignal();
            _fileFlushRelease.Reset();
            Volatile.Write(ref _blockFileFlushes, 1);
        }

        public Task WaitForBlockedFileFlushAsync() => _blockedFileFlush.Task;

        public void ReleaseFileFlushes()
        {
            Volatile.Write(ref _blockFileFlushes, 0);
            _fileFlushRelease.Set();
        }

        public void FlushFile(SafeFileHandle handle)
        {
            if (Volatile.Read(ref _failNextCommitJournalFlush) != 0)
            {
                // The journal and log handles are readable. Match the journal's on-disk
                // signature so background log flushes cannot consume this injection.
                Span<byte> signature = stackalloc byte[8];
                if (RandomAccess.Read(handle, signature, 0) == signature.Length
                    && signature.SequenceEqual("IDBTXN01"u8)
                    && Interlocked.Exchange(ref _failNextCommitJournalFlush, 0) != 0)
                {
                    Interlocked.Increment(ref _commitJournalFlushFailures);
                    throw new IOException("Injected commit-journal durability failure.");
                }
            }

            var count = Interlocked.Increment(ref _fileFlushCount);
            if (count == FailOnFileFlush)
            {
                throw new IOException("Injected transaction durability failure.");
            }

            if (Volatile.Read(ref _blockFileFlushes) != 0)
            {
                _blockedFileFlush.TrySetResult();
                if (!_fileFlushRelease.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("File-flush test gate timed out.");
                }
            }

            PlatformDurableFileSystem.Instance.FlushFile(handle);
        }

        public void FlushDirectory(string directoryPath) =>
            PlatformDurableFileSystem.Instance.FlushDirectory(directoryPath);

        public void PublishFile(string temporaryPath, string finalPath)
        {
            if (Volatile.Read(ref _blockCheckpointPublication) != 0
                && Path.GetExtension(finalPath) is ".idbidx" or ".idbdlt")
            {
                _checkpointPublication.TrySetResult();
                if (!_checkpointPublicationRelease.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("Checkpoint publication test gate timed out.");
                }
            }

            PlatformDurableFileSystem.Instance.PublishFile(temporaryPath, finalPath);
        }

        public void ReplaceFile(string temporaryPath, string finalPath)
        {
            var count = Interlocked.Increment(ref _replaceCount);
            if (count == FailOnReplace && !FailAfterReplace)
            {
                throw new IOException("Injected WAL replacement failure before publication.");
            }

            PlatformDurableFileSystem.Instance.ReplaceFile(temporaryPath, finalPath);
            if (count == FailOnReplace && FailAfterReplace)
            {
                throw new IOException("Injected WAL replacement failure after publication.");
            }
        }

        private static TaskCompletionSource NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
