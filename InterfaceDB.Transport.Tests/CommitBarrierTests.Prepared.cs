// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class CommitBarrierTests
{
    private const int SmallExtent = 64 * 1024;

    private static string JournalPath(string store, string provider) => Path.Combine(store, provider switch
    {
        "Titan" => "records.idbblocks",
        "Orion" => "records.idbtree",
        "Atlas" or "AtlasParticipant" => "transactions/commits.idbatx",
        "Segment" => "transactions/mutation-wal.idbwal",
        "SegmentParticipant" => "transactions/commit-journal.idbtxn",
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    });

    private static AtlasCoreOptions AtlasOptions(string provider) => new()
    {
        TransactionProtocol = provider == "Atlas" ? AtlasCoreTransactionProtocol.MutationWriteAheadLog
            : AtlasCoreTransactionProtocol.ParticipantCommitJournal
    };

    private static SegmentCoreOptions SegmentOptions(string provider) => new()
    {
        TransactionProtocol = provider == "Segment" ? SegmentCoreTransactionProtocol.MutationWriteAheadLog
            : SegmentCoreTransactionProtocol.ParticipantCommit
    };

    private static async ValueTask<IEncodedEnvelopeStore> Journal(string provider, string path, TraceFiles files,
        StorageWriteOptions writes = default)
        => provider switch
        {
            "Titan" => await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(
                new BlockStoreFactory(files).Journal, path, new BlockStoreOptions { Writes = writes }),
            "Orion" => await JournaledEncodedEnvelopeStore<OrderedTreeRecord, long>.OpenAsync(
                new OrderedTreeStoreFactory(files).Journal, path, new OrderedTreeStoreOptions { Writes = writes }),
            "Atlas" or "AtlasParticipant" => await JournaledEncodedEnvelopeStore<AtlasCoreRecord, AtlasCoreCheckpointResult>.OpenAsync(
                new AtlasCoreJournalFactory(), path, AtlasOptions(provider) with { DurableFileSystem = files, Writes = writes }),
            _ => await SegmentCoreEncodedEnvelopeStore.OpenWithWriteOptionsAsync(path, writes,
                files: files, transactionProtocol: SegmentOptions(provider).TransactionProtocol)
        };

    [TestMethod]
    [DataRow("Titan")]
    [DataRow("Orion")]
    [DataRow("Atlas")]
    [DataRow("AtlasParticipant")]
    [DataRow("Segment")]
    [DataRow("SegmentParticipant")]
    public async Task PreparedJournal_ReopensWithFullBarriersAndNeverConvertsAnExistingStore(string engine)
    {
        string lab = Path.Combine(_root, "new"), old = Path.Combine(_root, "old");
        var original = new TraceFiles();
        var create = new TraceFiles { ExtentBytes = SmallExtent };
        await using (var writer = await Journal(engine, old, original)) await writer.PutAsync("keep", [1]);
        string oldFile = JournalPath(old, engine);
        var originalHeader = ReadHeader(oldFile);
        await using (var writer = await Journal(engine, old, create)) await writer.PutAsync("next", [2]);
        CollectionAssert.AreEqual(originalHeader, ReadHeader(oldFile));

        await using (var writer = await Journal(engine, lab, create))
        {
            await writer.PutAsync("keep", [11]);
            await writer.PutAsync("remove", [12]);
            await writer.DeleteAsync("remove");
        }

        string file = JournalPath(lab, engine);
        var header = ReadHeader(file);
        Assert.IsNotNull(PreparedJournal.Decode(header.ToArray()));
        Assert.AreEqual(0L, new FileInfo(file).Length % SmallExtent);
        // Reopening through a different host requires no experimental creation policy.
        await using (var writer = await Journal(engine, lab, original))
        {
            Assert.AreEqual(CommitBarrier.FullFlush, ((IStorageCommitDiagnostics)writer).CommitInfo!.Barrier);
            CollectionAssert.AreEqual(new byte[] { 11 }, await writer.GetAsync("keep"));
            Assert.IsNull(await writer.GetAsync("remove"));
            for (int i = 0; i < 8; i++) await writer.PutAsync("changing", new byte[9137 + i]);
            await writer.PutAsync("large", new byte[SmallExtent * 2]);
            await writer.PutAsync("last", [13]);
        }
        await using (var reader = await Journal(engine, lab, original))
        {
            Assert.AreEqual(SmallExtent * 2, (await reader.GetAsync("large"))!.Length);
            Assert.AreEqual(9144, (await reader.GetAsync("changing"))!.Length);
            CollectionAssert.AreEqual(new byte[] { 13 }, await reader.GetAsync("last"));
        }
        Assert.AreEqual(0, original.FastFlushes + create.FastFlushes);

        using (var corrupt = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            corrupt.Seek(-1, SeekOrigin.End);
            corrupt.WriteByte(0);
        }
        long failedLength = new FileInfo(file).Length;
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await using var rejected = await Journal(engine, lab, original);
        });
        Assert.AreEqual(failedLength, new FileInfo(file).Length);
    }

    [TestMethod]
    [DataRow("Titan")]
    [DataRow("Orion")]
    [DataRow("Atlas")]
    [DataRow("AtlasParticipant")]
    [DataRow("Segment")]
    [DataRow("SegmentParticipant")]
    public async Task PreparedJournal_BackupReopensAfterMaintenanceAndAllowsAnotherCommit(string engine)
    {
        string live = Path.Combine(_root, "live"), backup = Path.Combine(_root, "backup"),
            restored = Path.Combine(_root, "restore");
        var create = new TraceFiles { ExtentBytes = SmallExtent };
        await using (var writer = await Journal(engine, live, create))
        {
            for (int i = 0; i < 12; i++) await writer.PutAsync("changing", new byte[8063 + i]);
            await writer.PutAsync("keep", [21]);
        }

        if (engine.StartsWith("Atlas", StringComparison.Ordinal))
        {
            var options = AtlasOptions(engine);
            await using (var db = await AtlasCoreStore.OpenAsync(live, options))
            {
                await db.CompactAsync();
                await db.BackupAsync(backup);
            }
            await AtlasCoreStore.RestoreAsync(backup, restored, options);
        }
        else if (engine.StartsWith("Segment", StringComparison.Ordinal))
        {
            var options = SegmentOptions(engine);
            await using (var db = await SegmentCoreStore.OpenAsync(live, options))
            {
                if (engine == "Segment") await db.CompactAsync();
                await db.BackupAsync(backup);
            }
            await SegmentCoreStore.RestoreBackupAsync(backup, restored, options);
        }
        else
        {
            if (engine == "Titan") await new BlockStoreFactory().CompactAsync(live, new());
            else await new OrderedTreeStoreFactory().CompactAsync(live, new());
            Directory.CreateDirectory(backup);
            Directory.CreateDirectory(restored);
            File.Copy(JournalPath(live, engine), JournalPath(backup, engine));
            File.Copy(JournalPath(backup, engine), JournalPath(restored, engine));
        }

        foreach (string location in new[] { live, restored })
        {
            Assert.IsNotNull(PreparedJournal.Decode(ReadHeader(JournalPath(location, engine))));
            await using (var db = await Journal(engine, location, new TraceFiles()))
            {
                Assert.AreEqual(8074, (await db.GetAsync("changing"))!.Length);
                CollectionAssert.AreEqual(new byte[] { 21 }, await db.GetAsync("keep"));
                await db.PutAsync("new", [22]);
            }
            await using var reader = await Journal(engine, location, new TraceFiles());
            CollectionAssert.AreEqual(new byte[] { 22 }, await reader.GetAsync("new"));
        }
    }

    [TestMethod]
    [DataRow("Atlas")]
    [DataRow("AtlasParticipant")]
    [DataRow("Segment")]
    [DataRow("SegmentParticipant")]
    public async Task PreparedJournal_BackupDuringReservationWaitsForTheCommit(string engine)
    {
        var files = new TraceFiles { ExtentBytes = SmallExtent };
        string live = Path.Combine(_root, "live"), backup = Path.Combine(_root, "copy"),
            restored = Path.Combine(_root, "restored");
        byte[] expected = [42, 99, 120];

        async Task Exercise(Func<ValueTask> save, Func<Task> copy)
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            files.BeforeFlush = handle =>
            {
                if (RandomAccess.GetLength(handle) == SmallExtent && reached.TrySetResult() &&
                    !release.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("Backup did not reach the pending reservation.");
            };
            var writing = Task.Run(async () => await save());
            Task copying;
            try
            {
                await Task.WhenAny(reached.Task, writing).WaitAsync(TimeSpan.FromSeconds(20));
                if (writing.IsCompleted) await writing;
                Assert.IsTrue(reached.Task.IsCompletedSuccessfully);
                Assert.IsFalse(writing.IsCompleted);
                copying = copy();
                Assert.IsFalse(copying.IsCompleted, "A pending reservation must not be copied.");
            }
            finally { release.Set(); }
            await Task.WhenAll(writing, copying).WaitAsync(TimeSpan.FromSeconds(30));
            files.BeforeFlush = null;
        }

        if (engine.StartsWith("Atlas", StringComparison.Ordinal))
        {
            var options = AtlasOptions(engine);
            await using (var db = await AtlasCoreStore.OpenAsync(live, options with { DurableFileSystem = files }))
                await Exercise(async () =>
                {
                    await using var batch = await db.BeginTransactionAsync();
                    await batch.SaveAsync("saved", expected);
                    await batch.SaveAsync("second", new byte[] { 22 });
                    await batch.CommitAsync();
                }, () => db.BackupAsync(backup).AsTask());
            await AtlasCoreStore.RestoreAsync(backup, restored, options);
            await using var reader = await AtlasCoreStore.OpenAsync(restored, options);
            CollectionAssert.AreEqual(expected, await reader.GetAsync("saved"));
            CollectionAssert.AreEqual(new byte[] { 22 }, await reader.GetAsync("second"));
        }
        else
        {
            var options = SegmentOptions(engine);
            await using (var db = await SegmentCoreStore.OpenAsync(live, options with { DurableFileSystem = files }))
                await Exercise(async () =>
                {
                    await using var batch = await db.BeginTransactionAsync();
                    await batch.SaveAsync("saved", expected);
                    await batch.SaveAsync("second", new byte[] { 22 });
                    await batch.CommitAsync();
                }, () => db.BackupAsync(backup).AsTask());
            await SegmentCoreStore.RestoreBackupAsync(backup, restored, options);
            await using var reader = await SegmentCoreStore.OpenAsync(restored, options);
            CollectionAssert.AreEqual(expected, await reader.GetAsync("saved"));
            CollectionAssert.AreEqual(new byte[] { 22 }, await reader.GetAsync("second"));
        }
        Assert.AreEqual(0, files.FastFlushes);
    }

    private static byte[] ReadHeader(string file)
    {
        var header = new byte[64];
        using var reader = File.OpenRead(file);
        reader.ReadExactly(header);
        return header;
    }

    [TestMethod]
    public void PreparedJournal_FailedExtensionRestoresOnlyTheUnusedSuffixAndCannotPublish()
    {
        Directory.CreateDirectory(_root);
        var files = new TraceFiles { ExtentBytes = SmallExtent };
        var layout = PreparedJournal.ForNew(files, StorageLog.Titan)!;
        var header = new byte[64];
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), 1);
        using var handle = File.OpenHandle(Path.Combine(_root, "disk"), FileMode.CreateNew, FileAccess.ReadWrite);
        RandomAccess.Write(handle, layout.Stamp(header), 0);
        layout.EnsureSpace(handle, files, 64, 17);
        Assert.AreEqual(1, files.Events.Count);
        RandomAccess.Write(handle, [1, 2, 3], 64);
        layout.EnsureSpace(handle, files, 67, 73);
        Assert.AreEqual(1, files.Events.Count);
        files.FailNextFlush = true;
        Assert.ThrowsExactly<IOException>(() => layout.EnsureSpace(handle, files, 67, SmallExtent - 100));
        Assert.AreEqual((long)SmallExtent, RandomAccess.GetLength(handle));
        layout.ValidateTail(handle, 67, SmallExtent);
        var other = PreparedJournal.ForNew(files, StorageLog.Titan)!;
        Assert.ThrowsExactly<InvalidDataException>(() => other.ValidateTail(handle, 67, SmallExtent));
        Assert.ThrowsExactly<InvalidDataException>(() => layout.ValidateTail(handle, 67, SmallExtent - 1));
        byte[] saved = new byte[3];
        Assert.AreEqual(3, RandomAccess.Read(handle, saved, 64));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, saved);
        layout.EnsureSpace(handle, files, 67, SmallExtent - 100);
        Assert.AreEqual(2L * SmallExtent, RandomAccess.GetLength(handle));
        layout.ValidateTail(handle, 67, SmallExtent * 2);
        Assert.AreEqual(0, files.FastFlushes);
        header[49] ^= 1;
        Assert.ThrowsExactly<InvalidDataException>(() => PreparedJournal.Decode(header));
    }
}
