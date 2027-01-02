// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Security.Cryptography;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.SegmentCore;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Development.Tests.Storage.Atlas;

[TestClass]
public sealed class HybridRecoveryTests
{
    [TestMethod]
    [DataRow(AtlasCoreTransactionProtocol.MutationWriteAheadLog)]
    [DataRow(AtlasCoreTransactionProtocol.ParticipantCommitJournal)]
    public async Task JournalSession_HeldViewSurvivesAutomaticSplitAndChildReplacement(AtlasCoreTransactionProtocol protocol)
    {
        using var root = new HybridPartitionTests.Temp();
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = HybridPartitionTests.Options(automatic: true) with
        {
            TransactionProtocol = protocol,
            SplitTestHook = phase => { if (phase == "ownership-published") published.TrySetResult(); }
        };
        string[] keys = ["ABEF000", "ABEG000", "ABEF001", "ABEG001", "ABEF002", "ABEG002"];
        await using var journal = await new AtlasCoreJournalFactory().OpenAsync(root.Path, options);
        var snapshots = (IJournalSnapshotSource<AtlasCoreRecord>)journal;
        await using (var batch = await journal.BeginBatchAsync())
        {
            foreach (var key in keys[..2]) await batch.SaveAsync(key, new byte[] { 1 });
            await batch.CommitAsync();
        }
        using var before = snapshots.OpenReadSnapshot();
        await using (var batch = await journal.BeginBatchAsync())
        {
            foreach (var key in keys[2..]) await batch.SaveAsync(key, new byte[] { 2 });
            await batch.CommitAsync();
        }
        await published.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var split = snapshots.OpenReadSnapshot();
        await using (var batch = await journal.BeginBatchAsync())
        {
            await batch.DeleteAsync(keys[0]);
            await batch.SaveAsync(keys[1], new byte[] { 3 });
            await batch.CommitAsync();
        }
        CollectionAssert.AreEquivalent(keys[..2], before.GetKeysSnapshot().ToArray());
        var old = await before.ReadManyAsync(keys);
        Assert.HasCount(2, old);
        Assert.IsTrue(old.All(r => r.Payload.SequenceEqual(new byte[] { 1 })));
        CollectionAssert.AreEquivalent(keys, (await split.ReadManyAsync(keys)).Select(r => r.Key).ToArray());
        CollectionAssert.AreEqual(new byte[] { 1 }, await split.GetAsync(keys[0]));
        CollectionAssert.AreEqual(new byte[] { 1 }, await split.GetAsync(keys[1]));
        using var latest = snapshots.OpenReadSnapshot();
        Assert.IsNull(await latest.GetAsync(keys[0]));
        CollectionAssert.AreEqual(new byte[] { 3 }, await latest.GetAsync(keys[1]));
    }

    [TestMethod]
    [DataRow(AtlasCoreTransactionProtocol.MutationWriteAheadLog)]
    [DataRow(AtlasCoreTransactionProtocol.ParticipantCommitJournal)]
    public async Task JournalSession_AfterSplitUsesOnlyLiveOwnersForCountsAndWindows(AtlasCoreTransactionProtocol protocol)
    {
        using var root = new HybridPartitionTests.Temp();
        var options = HybridPartitionTests.Options() with { TransactionProtocol = protocol };
        string[] keys = ["ABEF000", "ABEF001", "ABEF002", "ABEG000", "ABEG001", "ABEG002"];
        var replacement = new byte[2049];
        replacement[^1] = 37;
        await using (var store = await AtlasCoreStore.OpenAsync(root.Path, options))
        {
            foreach (var key in keys) await store.SaveAsync(key, new byte[] { 3 });
            var split = await store.SplitBucketAsync(keys[0]);
            Assert.IsTrue(split.Published, split.Reason);
            // Copies in the original group are now stale. Counting both groups would
            // resurrect this deletion or size the replacement from its old payload.
            await store.DeleteAsync(keys[0]);
            await store.SaveAsync(keys[1], replacement);
        }

        await using var journal = await new AtlasCoreJournalFactory().OpenAsync(root.Path, options);
        Assert.AreEqual(keys.Length - 1, journal.Count);
        CollectionAssert.AreEquivalent(keys[1..], journal.GetKeysSnapshot().ToArray());
        Assert.IsNull(await journal.GetAsync(keys[0]));
        CollectionAssert.AreEqual(replacement, await journal.GetAsync(keys[1]));
        Assert.IsTrue(journal.FitsReadWindow([keys[0]], 0, default));
        Assert.IsFalse(journal.FitsReadWindow([keys[1]], replacement.Length - 1, default));
        Assert.IsTrue(journal.FitsReadWindow([keys[1]], replacement.Length + 128, default));
    }

    [TestMethod]
    [DataRow(AtlasCoreTransactionProtocol.MutationWriteAheadLog, false, false)]
    [DataRow(AtlasCoreTransactionProtocol.MutationWriteAheadLog, false, true)]
    [DataRow(AtlasCoreTransactionProtocol.MutationWriteAheadLog, true, false)]
    [DataRow(AtlasCoreTransactionProtocol.MutationWriteAheadLog, true, true)]
    [DataRow(AtlasCoreTransactionProtocol.ParticipantCommitJournal, false, false)]
    [DataRow(AtlasCoreTransactionProtocol.ParticipantCommitJournal, false, true)]
    [DataRow(AtlasCoreTransactionProtocol.ParticipantCommitJournal, true, false)]
    [DataRow(AtlasCoreTransactionProtocol.ParticipantCommitJournal, true, true)]
    public async Task InitializedAtlasStore_RequiresItsOriginalJournal(
        AtlasCoreTransactionProtocol protocol, bool checkpoint, bool wholeDirectory)
    {
        using var root = new HybridPartitionTests.Temp();
        var options = new AtlasCoreOptions { TransactionProtocol = protocol };
        byte[] expected = [9, 8, 7];
        await using (var db = await AtlasCoreStore.OpenAsync(root.Path, options))
        {
            await using var batch = await db.BeginTransactionAsync();
            await batch.SaveAsync("confirmed", expected);
            await batch.CommitAsync();
            if (checkpoint) await db.CheckpointAsync();
        }
        var path = Path.Combine(root.Path, "transactions");
        if (!wholeDirectory) path = Path.Combine(path, "commits.idbatx");
        var saved = Path.Combine(root.Path, "withheld");
        if (wholeDirectory) Directory.Move(path, saved);
        else File.Move(path, saved);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            {
                await using var unexpected = await AtlasCoreStore.OpenAsync(root.Path, options);
            });
            Assert.IsFalse(Path.Exists(path));
        }
        if (wholeDirectory) Directory.Move(saved, path);
        else File.Move(saved, path);
        await using var reopened = await AtlasCoreStore.OpenAsync(root.Path, options);
        CollectionAssert.AreEqual(expected, await reopened.GetAsync("confirmed"));
    }

    [TestMethod]
    [DataRow(AtlasCoreTransactionProtocol.ParticipantCommitJournal)]
    [DataRow(AtlasCoreTransactionProtocol.MutationWriteAheadLog)]
    public async Task InterruptedLogInitialization_BeforeGroupCreation_RemainsRetryable(
        AtlasCoreTransactionProtocol protocol)
    {
        using var template = new HybridPartitionTests.Temp();
        using var interrupted = new HybridPartitionTests.Temp();
        var options = new AtlasCoreOptions { TransactionProtocol = protocol };
        const string manifest = "storage-format.idbatlas";
        await using (var empty = await AtlasCoreStore.OpenAsync(template.Path, options))
        {
            File.Copy(Path.Combine(template.Path, manifest), Path.Combine(interrupted.Path, manifest));
        }
        Directory.CreateDirectory(Path.Combine(interrupted.Path, "transactions"));
        byte[] expected = [8, 7, 6];
        await using (var store = await AtlasCoreStore.OpenAsync(interrupted.Path, options))
        {
            await using var batch = await store.BeginTransactionAsync();
            await batch.SaveAsync("first", expected);
            await batch.CommitAsync();
        }
        await using var reopened = await AtlasCoreStore.OpenAsync(interrupted.Path, options);
        CollectionAssert.AreEqual(expected, await reopened.GetAsync("first"));
    }

    [TestMethod]
    [DataRow(AtlasCoreTransactionProtocol.ParticipantCommitJournal)]
    [DataRow(AtlasCoreTransactionProtocol.MutationWriteAheadLog)]
    public async Task JournalSession_FailedAcknowledgementRequiresReopenAndKeepsHistoryAtomic(
        AtlasCoreTransactionProtocol protocol)
    {
        using var root = new HybridPartitionTests.Temp();
        var fault = new LostJournalAcknowledgement();
        var options = new AtlasCoreOptions
        {
            TransactionProtocol = protocol, DurabilityStrategy = AtlasCoreDurabilityStrategy.ExplicitFlush,
            DurableFileSystem = fault
        };
        var factory = new AtlasCoreJournalFactory();
        await using (var journal = await factory.OpenAsync(root.Path, options))
        {
            await using (var initial = await journal.BeginBatchAsync())
            {
                await initial.SaveAsync("data", new byte[] { 1 });
                await initial.SaveAsync("history", new byte[] { 1 });
                await initial.CommitAsync();
            }
            var snapshots = (IJournalSnapshotSource<AtlasCoreRecord>)journal;
            using var pinned = snapshots.OpenReadSnapshot();
            await using var next = await journal.BeginBatchAsync();
            await next.SaveAsync("data", new byte[] { 2 });
            await next.SaveAsync("history", new byte[] { 2 });
            fault.Armed = true;
            var error = await Assert.ThrowsExactlyAsync<IOException>(() => next.CommitAsync().AsTask());
            Assert.IsFalse(fault.Armed);
            Assert.IsFalse(journal.IsCapacityRejection(error));
            Assert.ThrowsExactly<InvalidOperationException>(() => journal.GetKeysSnapshot());
            Assert.ThrowsExactly<InvalidOperationException>(() => snapshots.OpenReadSnapshot());
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await pinned.GetAsync("history"));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await journal.GetAsync("data"));
        }
        await using var recovered = await factory.OpenAsync(root.Path, options);
        Assert.AreEqual(2, recovered.Count);
        CollectionAssert.AreEqual(new byte[] { 2 }, await recovered.GetAsync("data"));
        CollectionAssert.AreEqual(new byte[] { 2 }, await recovered.GetAsync("history"));
    }

    private sealed class LostJournalAcknowledgement : IDurableFileSystem
    {
        private readonly IDurableFileSystem _inner = InterfaceDB.Engine.Storage.Files.DurableFileSystem.Instance;
        public bool Armed;
        public string DirectoryFlushStrategy => _inner.DirectoryFlushStrategy;
        public void FlushFile(SafeFileHandle handle)
        {
            _inner.FlushFile(handle);
            if (!Armed) return;
            Span<byte> header = stackalloc byte[8];
            if (RandomAccess.Read(handle, header, 0) != header.Length ||
                !(header.SequenceEqual("IDBATX01"u8) || header.SequenceEqual("IDBATW02"u8))) return;
            Armed = false;
            throw new IOException("The journal reached disk before acknowledgement failed.");
        }
        public void FlushDirectory(string path) => _inner.FlushDirectory(path);
        public void ReplaceFile(string temporary, string final) => _inner.ReplaceFile(temporary, final);
        public void PublishFile(string temporary, string final) => _inner.PublishFile(temporary, final);
    }

    private static async Task Seed(AtlasCoreStore store)
    {
        for (var i = 0; i < 3; i++)
        { await store.SaveAsync($"ABCF{i:D3}", new byte[] { 1 }); await store.SaveAsync($"ABCG{i:D3}", new byte[] { 2 }); }
    }

    private static async Task RunCrashAsync(string root, string stage, string expected)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "InterfaceDB.sln"))) directory = directory.Parent;
        Assert.IsNotNull(directory);
        var config = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var host = Path.Combine(directory.FullName, "tests", "InterfaceDB.Storage.Atlas.CrashHost", "bin", config, "net10.0", "InterfaceDB.Storage.Atlas.CrashHost.dll");
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(host); start.ArgumentList.Add(root); start.ArgumentList.Add(stage);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
        StringAssert.Contains(await output, "CUT:" + expected, await errors);
        Assert.AreNotEqual(0, process.ExitCode);
    }

    [TestMethod]
    [DataRow("restore-atlas")]
    [DataRow("restore-segment")]
    public async Task RestoreProcessDeathKeepsIncompleteDataPrivateAndAllowsFreshRetry(string mode)
    {
        using var root = new HybridPartitionTests.Temp();
        var data = Path.Combine(root.Path, "original");
        var backup = Path.Combine(root.Path, "backup");
        var destination = Path.Combine(root.Path, "restored");
        byte[] value = [7, 8, 9];
        if (mode == "restore-atlas")
        {
            await using var store = await AtlasCoreStore.OpenAsync(data);
            await store.SaveAsync("sample", value);
            await store.BackupAsync(backup);
        }
        else
        {
            await using var store = await SegmentCoreStore.OpenAsync(data);
            await store.SaveAsync("sample", value);
            await store.BackupAsync(backup);
        }

        await RunCrashAsync(root.Path, mode, "before-publish");
        Assert.IsFalse(Directory.Exists(destination));
        var orphan = Directory.EnumerateDirectories(root.Path, ".restored.*").Single();
        if (OperatingSystem.IsLinux())
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(orphan));
        // A fresh operation does not own a previous process's directory.
        var marker = Path.Combine(orphan, "unrelated");
        await File.WriteAllTextAsync(marker, "preserve");
        if (mode == "restore-atlas")
        {
            await AtlasCoreStore.RestoreAsync(backup, destination);
            await using var current = await AtlasCoreStore.OpenAsync(destination);
            CollectionAssert.AreEqual(value, await current.GetAsync("sample"));
        }
        else
        {
            await SegmentCoreStore.RestoreBackupAsync(backup, destination);
            await using var current = await SegmentCoreStore.OpenAsync(destination);
            CollectionAssert.AreEqual(value, await current.GetAsync("sample"));
        }
        Assert.AreEqual("preserve", await File.ReadAllTextAsync(marker));
        Assert.AreEqual(1, Directory.EnumerateDirectories(root.Path, ".restored.*").Count());
    }

    [TestMethod]
    [DataRow("children-durable", 1)] [DataRow("ownership-published", 3)]
    public async Task ProcessDeathAtSplitCommitCutsRecoversWithoutLosingAcknowledgedWrites(string stage, int groups)
    {
        using var root = new HybridPartitionTests.Temp(); var options = HybridPartitionTests.Options();
        await using (var store = await AtlasCoreStore.OpenAsync(root.Path, options)) { await Seed(store); }
        await RunCrashAsync(root.Path, stage, stage);
        await using var reopened = await AtlasCoreStore.OpenAsync(root.Path, options);
        Assert.AreEqual(groups, reopened.Partitions.Count);
        Assert.AreEqual(6, (await reopened.ReadAllAsync()).Count);
        Assert.AreEqual((byte)2, (await reopened.GetAsync("ABCG000"))![0]);
        if (groups == 1) Assert.IsTrue((await reopened.SplitBucketAsync("ABCF000")).Published);
        await reopened.SaveAsync("ABCF000", new byte[] { 9 }); await reopened.CheckpointAsync();
        Assert.IsTrue((await reopened.VerifyIntegrityAsync()).IsValid);
    }

    [TestMethod]
    public async Task UncertainOwnershipPublishFaultsUntilReopen()
    {
        using var root = new HybridPartitionTests.Temp(); var fs = new UncertainMapFileSystem();
        var options = HybridPartitionTests.Options() with { DurableFileSystem = fs };
        await using (var store = await AtlasCoreStore.OpenAsync(root.Path, options))
        {
            await Seed(store); fs.Armed = true;
            await Assert.ThrowsAsync<IOException>(() => store.SplitBucketAsync("ABCF000").AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.GetAsync("ABCF000").AsTask());
        }
        await using var reopened = await AtlasCoreStore.OpenAsync(root.Path, options);
        Assert.AreEqual(3, reopened.Partitions.Count); Assert.AreEqual(6, (await reopened.ReadAllAsync()).Count);
    }

    [TestMethod]
    [DataRow("missing-map")] [DataRow("missing-child")]
    public async Task MissingCommittedOwnershipOrSplitDataIsNotTreatedAsAnEmptyStore(string damage)
    {
        using var root = new HybridPartitionTests.Temp(); var options = HybridPartitionTests.Options();
        await using (var store = await AtlasCoreStore.OpenAsync(root.Path, options))
        { await Seed(store); Assert.IsTrue((await store.SplitBucketAsync("ABCF000")).Published); }
        if (damage == "missing-map")
        {
            foreach (var file in Directory.GetFiles(Path.Combine(root.Path, "hybrid-placement"), "map-*.idbmap")) File.Delete(file);
        }
        else
        {
            var child = Directory.GetDirectories(root.Path, "bucket-00000001", SearchOption.AllDirectories).Single();
            // Individual known test files only; leave the directory so the check cannot rely on existence alone.
            foreach (var file in Directory.GetFiles(Path.Combine(child, "segments"), "segment-*.idbag")) File.Delete(file);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => AtlasCoreStore.OpenAsync(root.Path, options).AsTask());
    }

    [TestMethod]
    public async Task LegacyFormatAndChangedPrefixDepthAreRejectedRatherThanReinterpreted()
    {
        using var root = new HybridPartitionTests.Temp(); var options = HybridPartitionTests.Options();
        await using (var store = await AtlasCoreStore.OpenAsync(root.Path, options)) { await Seed(store); }
        await Assert.ThrowsAsync<InvalidDataException>(() => AtlasCoreStore.OpenAsync(root.Path,
            options with { Partitioning = options.Partitioning with { InitialPrefixBytes = 4 } }).AsTask());
        var path = Path.Combine(root.Path, "storage-format.idbatlas"); var bytes = await File.ReadAllBytesAsync(path);
        "IDBOLD!!"u8.CopyTo(bytes); SHA256.HashData(bytes.AsSpan(0, 24), bytes.AsSpan(24)); await File.WriteAllBytesAsync(path, bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => AtlasCoreStore.OpenAsync(root.Path, options).AsTask());
    }

    private sealed class UncertainMapFileSystem : IDurableFileSystem
    {
        private readonly IDurableFileSystem _inner = InterfaceDB.Engine.Storage.Files.DurableFileSystem.Instance;
        public bool Armed;
        public string DirectoryFlushStrategy => _inner.DirectoryFlushStrategy;
        public void FlushFile(SafeFileHandle handle) => _inner.FlushFile(handle);
        public void FlushDirectory(string path) => _inner.FlushDirectory(path);
        public void ReplaceFile(string temporary, string final) => _inner.ReplaceFile(temporary, final);
        public void PublishFile(string temporary, string final)
        {
            _inner.PublishFile(temporary, final);
            if (Armed && final.EndsWith(".idbmap", StringComparison.Ordinal))
            { Armed = false; throw new IOException("Injected uncertain map publication."); }
        }
    }
}
