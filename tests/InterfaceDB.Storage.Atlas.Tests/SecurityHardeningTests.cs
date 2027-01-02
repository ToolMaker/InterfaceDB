// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Development.Tests.Storage.Atlas;

using System.Diagnostics;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Repositories.Adapters.Embedded;
using InterfaceDB.Security.Encryption;
using Microsoft.Win32.SafeHandles;

[TestClass]
public sealed class SecurityHardeningTests
{
    [TestMethod]
    public async Task OversizedWalTransactionIsRejectedBeforeWritesAndStoreRemainsUsable()
    {
        using var root = new HybridPartitionTests.Temp();
        var options = HybridPartitionTests.Options() with
        {
            MaximumTransactionLogRecordBytes = 1024 * 1024
        };
        await using var store = await AtlasCoreStore.OpenAsync(root.Path, options);
        await using var transaction = await store.BeginTransactionAsync();
        await transaction.SaveAsync("first", new byte[600 * 1024]);
        _ = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            () => transaction.SaveAsync("second", new byte[600 * 1024]).AsTask());
        Assert.AreEqual(1, transaction.PendingMutationCount);
        await transaction.RollbackAsync();

        Assert.IsNull(await store.GetAsync("first"));
        Assert.IsNull(await store.GetAsync("second"));
        await store.SaveAsync("after", new byte[] { 42 });
        CollectionAssert.AreEqual(new byte[] { 42 }, await store.GetAsync("after"));
    }

    [TestMethod]
    public async Task TransactionMutationCountIsBoundedWhileStaging()
    {
        using var root = new HybridPartitionTests.Temp();
        var options = HybridPartitionTests.Options() with { MaximumTransactionMutations = 2 };
        await using var store = await AtlasCoreStore.OpenAsync(root.Path, options);
        await using var transaction = await store.BeginTransactionAsync();
        await transaction.SaveAsync("one", new byte[] { 1 });
        await transaction.SaveAsync("two", new byte[] { 2 });

        _ = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            () => transaction.SaveAsync("three", new byte[] { 3 }).AsTask());
        Assert.AreEqual(2, transaction.PendingMutationCount);
        await transaction.RollbackAsync();

        await store.SaveAsync("after", new byte[] { 42 });
        CollectionAssert.AreEqual(new byte[] { 42 }, await store.GetAsync("after"));
    }

    [TestMethod]
    [DataRow(".")]
    [DataRow("..")]
    [DataRow("nested/path")]
    [DataRow("nested\\path")]
    public void RepositoryPathSegmentsRejectTraversal(string value)
    {
        var repositoryOptions = new AtlasCoreRepositoryOptions { DirectoryName = value };
        _ = Assert.ThrowsExactly<ArgumentException>(repositoryOptions.Validate);
        _ = Assert.ThrowsExactly<ArgumentException>(
            () => AtlasCoreEnvelopeRepository<IAtlasProviderRecord>.ValidatePathSegment(value, "activeVersion"));
    }

    private sealed class LateFileChange(bool quotaFailure = false) : IDurableFileSystem
    {
        private static IDurableFileSystem Inner => InterfaceDB.Engine.Storage.Files.DurableFileSystem.Instance;
        public bool Changed { get; private set; }
        public string DirectoryFlushStrategy => Inner.DirectoryFlushStrategy;
        public void FlushFile(SafeFileHandle handle) => Inner.FlushFile(handle);
        public void PublishFile(string temporaryPath, string finalPath) => Inner.PublishFile(temporaryPath, finalPath);
        public void ReplaceFile(string temporaryPath, string finalPath) => Inner.ReplaceFile(temporaryPath, finalPath);
        public void FlushDirectory(string directoryPath)
        {
            Inner.FlushDirectory(directoryPath);
            var path = Path.Combine(directoryPath, "storage-format.idbatlas");
            if (Changed || !File.Exists(path)) return;
            if (quotaFailure)
                throw new IOException("Injected capacity limit.", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28);
            var bytes = File.ReadAllBytes(path);
            bytes[^1] ^= 1;
            File.WriteAllBytes(path, bytes);
            Changed = true;
        }
    }

    [TestMethod]
    public async Task LateQuotaFailureLeavesSourceAndPermitsACompleteRetry()
    {
        using var root = new HybridPartitionTests.Temp();
        var options = HybridPartitionTests.Options();
        var backup = Path.Combine(root.Path, "backup");
        var destination = Path.Combine(root.Path, "restore");
        await using (var store = await AtlasCoreStore.OpenAsync(Path.Combine(root.Path, "source"), options))
        {
            await store.SaveAsync("alpha", new byte[] { 1, 2 });
            await store.BackupAsync(backup);
        }

        var exhausted = options with { DurableFileSystem = new LateFileChange(quotaFailure: true) };
        var error = await Assert.ThrowsAsync<IOException>(() => AtlasCoreStore.RestoreAsync(backup, destination, exhausted).AsTask());
        Assert.AreEqual(OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28, error.HResult);
        Assert.IsFalse(Directory.Exists(destination));
        Assert.IsFalse(Directory.EnumerateDirectories(root.Path, ".restore.atlas-restore-*").Any());
        await AtlasCoreStore.RestoreAsync(backup, destination, options);
        await using var reopened = await AtlasCoreStore.OpenAsync(destination, options);
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, await reopened.GetAsync("alpha"));
    }

    [TestMethod]
    [DataRow("absent")]
    [DataRow("damaged")]
    [DataRow("empty")]
    [DataRow("publication")]
    public async Task RestoreRejectsIncompleteOrChangedTransferWithoutPublishing(string mode)
    {
        using var root = new HybridPartitionTests.Temp();
        var backup = Path.Combine(root.Path, "backup");
        var destination = Path.Combine(root.Path, "restore");
        var options = HybridPartitionTests.Options();
        var fs = new LateFileChange();
        if (mode == "empty") Directory.CreateDirectory(backup);
        else
        {
            await using (var store = await AtlasCoreStore.OpenAsync(Path.Combine(root.Path, "source"), options))
            {
                await store.SaveAsync("alpha", new byte[] { 1, 2 });
                await store.BackupAsync(backup);
            }
            var format = Path.Combine(backup, "storage-format.idbatlas");
            if (mode == "absent") File.Delete(format);
            if (mode == "damaged") File.WriteAllBytes(format, [0]);
            if (mode == "publication") options = options with { DurableFileSystem = fs };
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => AtlasCoreStore.RestoreAsync(backup, destination, options).AsTask());
        if (mode == "publication") Assert.IsTrue(fs.Changed);
        Assert.IsFalse(Directory.Exists(destination));
        Assert.IsFalse(Directory.EnumerateDirectories(root.Path, ".restore.atlas-restore-*").Any());
    }

    [TestMethod]
    public async Task RestoreRejectsUnknownManifestlessContent()
    {
        using var root = new HybridPartitionTests.Temp();
        var storePath = Path.Combine(root.Path, "store");
        var backup = Path.Combine(root.Path, "backup");
        var restore = Path.Combine(root.Path, "restore");
        await using (var store = await AtlasCoreStore.OpenAsync(storePath, HybridPartitionTests.Options()))
        {
            await store.SaveAsync("one", new byte[] { 1 });
            await store.BackupAsync(backup);
        }
        await File.WriteAllTextAsync(Path.Combine(backup, "unknown-extra.txt"), "must not publish");

        _ = await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => AtlasCoreStore.RestoreAsync(backup, restore, HybridPartitionTests.Options()).AsTask());
        Assert.IsFalse(Directory.Exists(restore));
    }

    [TestMethod]
    public async Task RestoreAdmissionRejectsFileCountBeforePublication()
    {
        using var root = new HybridPartitionTests.Temp();
        var storePath = Path.Combine(root.Path, "store");
        var backup = Path.Combine(root.Path, "backup");
        var restore = Path.Combine(root.Path, "restore");
        await using (var store = await AtlasCoreStore.OpenAsync(storePath, HybridPartitionTests.Options()))
        {
            await store.SaveAsync("one", new byte[] { 1 });
            await store.BackupAsync(backup);
        }

        _ = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => AtlasCoreStore.RestoreAsync(
            backup,
            restore,
            HybridPartitionTests.Options(),
            new AtlasCoreRestoreOptions { MaximumFiles = 1 },
            CancellationToken.None).AsTask());
        Assert.IsFalse(Directory.Exists(restore));
    }

    [TestMethod]
    public async Task RestoreAdmissionRejectsInsufficientFreeSpaceBeforePublication()
    {
        using var root = new HybridPartitionTests.Temp();
        var storePath = Path.Combine(root.Path, "store");
        var backup = Path.Combine(root.Path, "backup");
        var restore = Path.Combine(root.Path, "restore");
        await using (var store = await AtlasCoreStore.OpenAsync(storePath, HybridPartitionTests.Options()))
        {
            await store.SaveAsync("one", new byte[] { 1 });
            await store.BackupAsync(backup);
        }

        _ = await Assert.ThrowsExactlyAsync<IOException>(() => AtlasCoreStore.RestoreAsync(
            backup,
            restore,
            HybridPartitionTests.Options(),
            new AtlasCoreRestoreOptions
            {
                RequireFreeSpaceAdmission = true,
                MinimumFreeSpaceReserveBytes = long.MaxValue
            },
            CancellationToken.None).AsTask());
        Assert.IsFalse(Directory.Exists(restore));
    }

    [TestMethod]
    public async Task RestoreRejectsDirectoryLinks()
    {
        using var root = new HybridPartitionTests.Temp();
        var storePath = Path.Combine(root.Path, "store");
        var backup = Path.Combine(root.Path, "backup");
        var restore = Path.Combine(root.Path, "restore");
        var outside = Path.Combine(root.Path, "outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "catalog-leak.idbsidx"), "secret");
        await using (var store = await AtlasCoreStore.OpenAsync(storePath, HybridPartitionTests.Options()))
        {
            await store.SaveAsync("one", new byte[] { 1 });
            await store.BackupAsync(backup);
        }

        var link = Path.Combine(backup, "search-indexes");
        if (Directory.Exists(link)) Directory.Delete(link, recursive: true);
        try
        {
            Directory.CreateSymbolicLink(link, outside);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            if (!OperatingSystem.IsWindows() || !TryCreateDirectoryJunction(link, outside))
            {
                Assert.Inconclusive($"Filesystem links are unavailable: {exception.Message}");
            }
        }

        try
        {
            _ = await Assert.ThrowsExactlyAsync<InvalidDataException>(
                () => AtlasCoreStore.RestoreAsync(backup, restore, HybridPartitionTests.Options()).AsTask());
            Assert.IsFalse(Directory.Exists(restore));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
        }
    }

    [TestMethod]
    public async Task OversizedNewestCheckpointIsRejectedBeforeRead()
    {
        using var root = new HybridPartitionTests.Temp();
        var storePath = Path.Combine(root.Path, "store");
        var options = HybridPartitionTests.Options() with { MaximumRecoveryMetadataBytes = 1024 * 1024 };
        await using (var store = await AtlasCoreStore.OpenAsync(storePath, options))
        {
            await store.SaveAsync("one", new byte[] { 1 });
            _ = await store.CheckpointAsync();
        }

        var newestCheckpoint = Directory
            .GetFiles(storePath, "checkpoint-*.idbagi", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Last();
        await using (var stream = new FileStream(newestCheckpoint, FileMode.Open, FileAccess.Write))
        {
            stream.SetLength(2L * 1024 * 1024);
        }

        await using var reopened = await AtlasCoreStore.OpenAsync(storePath, options);
        _ = await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => reopened.GetAsync("one").AsTask());
    }

    [TestMethod]
    public void WitnessRejectsAnIntermediateDirectoryLinkToTheSameParent()
    {
        RepositoryTestWitness.RequireNativeFiles();
        using var root = new HybridPartitionTests.Temp();
        var path = Path.Combine(root.Path, "container", "trusted");
        Directory.CreateDirectory(path);
        var original = Path.Combine(path, "anchor");
        var witness = FileRecordRollbackAnchor.Create(original);
        var link = Path.Combine(root.Path, "container");
        var target = Path.Combine(root.Path, "moved");
        Directory.Move(link, target);
        if (OperatingSystem.IsWindows())
        {
            if (!TryCreateDirectoryJunction(link, target)) Assert.Inconclusive("Directory junctions unavailable.");
        }
        else Directory.CreateSymbolicLink(link, target);
        try
        {
            var missing = new RecordFingerprint(new string('D', 64), null);
            Assert.Throws<InvalidDataException>(() => witness.Verify(missing));
            Assert.Throws<InvalidDataException>(() => witness.Commit([new(missing, new string('E', 64))]));
            Assert.Throws<InvalidDataException>(() => FileRecordRollbackAnchor.Open(original));
            Assert.Throws<InvalidDataException>(() => FileRecordRollbackAnchor.Create(Path.Combine(path, "new")));
            Assert.IsFalse(File.Exists(Path.Combine(target, "trusted", "new")));
        }
        finally { Directory.Delete(link); }
        Directory.Move(target, link);
        witness.Verify(new(new string('D', 64), null));
    }

    private static bool TryCreateDirectoryJunction(string link, string target)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.StartInfo.ArgumentList.Add("/d");
        process.StartInfo.ArgumentList.Add("/c");
        process.StartInfo.ArgumentList.Add("mklink");
        process.StartInfo.ArgumentList.Add("/J");
        process.StartInfo.ArgumentList.Add(link);
        process.StartInfo.ArgumentList.Add(target);
        if (!process.Start()) return false;
        process.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(link);
    }
}
