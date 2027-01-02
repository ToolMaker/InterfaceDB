// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using System.Collections;
using System.Reflection;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using Microsoft.Extensions.DependencyInjection;
using static InterfaceDB.Development.Tests.Repositories.RepositoryNotificationTests;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class StorageReviewHardeningTests
{
    [TestMethod]
    public async Task LiveRevisionWorkingSetSurvivesMissingEntryChurnWithoutStorageReads()
    {
        await using var fixture = new Fixture(true, physical: true, enabled: false);
        await fixture.Repository.InitializeAsync();
        var envelopes = fixture.Services.GetRequiredKeyedService<IEnvelopeRepository<IRecord>>("notifications");
        var coordinator = (EnvelopeWriteCoordinator<IRecord>)Field(envelopes, "_revisions");
        for (var i = 0; i < 10_000; i++) coordinator.Committed("live-" + i, i + 1);
        for (var i = 0; i < 10_000; i++) coordinator.Committed("missing-" + i, null);
        var reads = 0;
        ValueTask<byte[]?> UnexpectedRead(CancellationToken _)
        {
            reads++;
            return ValueTask.FromResult<byte[]?>(null);
        }
        for (var i = 0; i < 10_000; i++)
            Assert.AreEqual(i + 1L, await coordinator.ReadCommittedRevisionAsync("live-" + i, UnexpectedRead, default));
        Assert.AreEqual(0, reads, "Unrelated missing entries must not evict current revisions.");
        Assert.IsTrue(coordinator.TrackedRevisionCount <= 10_000 + 1024);

        // Retiring an older tombstone for a reused key must not remove its new live revision.
        coordinator.Committed("reused", null);
        coordinator.Committed("reused", 42);
        for (var i = 0; i < 1025; i++) coordinator.Committed("another-miss-" + i, null);
        Assert.AreEqual(42L, await coordinator.ReadCommittedRevisionAsync("reused", UnexpectedRead, default));
        Assert.AreEqual(0, reads);

        for (var i = 0; i < 10_000; i++) coordinator.Committed("live-" + i, null);
        Assert.IsTrue(coordinator.TrackedRevisionCount <= 1 + 1024);
        coordinator.ObserveCommittedRevision("live-0", 1); // Delayed read of a deleted record.
        Assert.IsNull(await coordinator.ReadCommittedRevisionAsync("live-0", UnexpectedRead, default));
        Assert.AreEqual(1, reads);
    }

    [TestMethod]
    public async Task DeleteChurnBoundsTrackingAndLateReadCannotResurrectRetiredRevision()
    {
        await using var fixture = new Fixture(true, cache: StorageObjectCacheMode.MetadataOnly, physical: true, enabled: false);
        await fixture.Repository.InitializeAsync();
        for (var i = 0; i < 4200; i++)
        {
            var saved = await fixture.Repository.SaveAsync(new Record { Id = "churn" + i, Value = i });
            Assert.IsTrue(await fixture.Repository.DeleteAsync(saved));
        }
        var index = fixture.Services.GetRequiredKeyedService<IIndexManager<IRecord>>("notifications");
        var orders = (IDictionary)Field(index, "_lastMutationOrder");
        Assert.IsTrue(orders.Count <= 1024, $"Retained {orders.Count} deleted keys.");
        var envelopes = fixture.Services.GetRequiredKeyedService<IEnvelopeRepository<IRecord>>("notifications");
        var coordinator = (EnvelopeWriteCoordinator<IRecord>)Field(envelopes, "_revisions");
        Assert.IsTrue(coordinator.TrackedRevisionCount <= 4096);
        coordinator.ObserveCommittedRevision("retired-key", 1);
        var reads = 0;
        var revision = await coordinator.ReadCommittedRevisionAsync("retired-key", _ =>
        {
            reads++;
            return ValueTask.FromResult<byte[]?>(null);
        }, CancellationToken.None);
        Assert.IsNull(revision);
        Assert.AreEqual(1, reads);
    }

    [TestMethod]
    public async Task MissingQueryIsNullableInContractAndImplementation()
    {
        await using var fixture = new Fixture(true, enabled: false);
        await fixture.Repository.InitializeAsync();
        Assert.IsNull(await fixture.Repository.QueryAsync(_ => false));
        var method = typeof(InterfaceRepositoryDb<IRecord>).GetMethods().Single(m => m.Name == "QueryAsync" && !m.IsGenericMethod);
        Assert.AreEqual(NullabilityState.Nullable,
            new NullabilityInfoContext().Create(method.ReturnParameter).GenericTypeArguments[0].ReadState);
    }

    [TestMethod]
    public void InterruptedClockPublicationPreservesLastDurableFloorAndCorruptionFailsClosed()
    {
        var root = Path.Combine(Path.GetTempPath(), "idb-clock-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, ".idb-revision-clock");
            const long floor = long.MaxValue / 2;
            var bytes = new byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, floor);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), ~floor);
            File.WriteAllBytes(path, bytes); // Legacy format remains readable.
            Assert.ThrowsExactly<IOException>(() => new StoreRevisionClock(root, new InterruptedPublication()).Next(0));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
            var issued = new StoreRevisionClock(root).Next(0);
            Assert.IsTrue(issued > floor);
            Assert.IsTrue(new StoreRevisionClock(root).Next(0) > issued);
            Assert.AreEqual(16L, new FileInfo(path).Length);
            File.WriteAllBytes(path, new byte[16]);
            Assert.ThrowsExactly<InvalidDataException>(() => new StoreRevisionClock(root).Next(0));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class InterruptedPublication : IFilePublication
    {
        public void EnsureDirectory(string directoryPath) => PlatformFilePublication.Instance.EnsureDirectory(directoryPath);
        public void Replace(string stagedPath, string destinationPath)
        {
            File.WriteAllBytes(stagedPath, [1, 2, 3]);
            throw new IOException("Simulated interrupted staging write before publication.");
        }
        public void Delete(string path) => throw new NotSupportedException();
        public void FlushDirectory(string directoryPath) => throw new NotSupportedException();
    }

    [TestMethod]
    public async Task DurableReadyProposalsAreFlushedExactlyOnceBeforeRecoveryCanSeeThem()
    {
        string root = Path.Combine(Path.GetTempPath(), "idb-ready-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var publication = new RecordingPublication();
            var policy = StoragePolicy.Default with { DurabilityMode = StorageDurabilityMode.Durable };
            var coordinator = new CoalescingFileWriteCoordinator<IRecord>(new NoopLock(),
                new Config(root, ContractRepositoryType.FileSystem, policy), policy, publication);
            string path = Path.Combine(root, "record.mpk");
            Assert.IsTrue(await coordinator.PublishAndCommitAsync(path, true,
                async (file, token) => await File.WriteAllBytesAsync(file, [1], token)));
            Assert.IsTrue(await coordinator.PublishAndCommitAsync(path, false,
                async (file, token) => await File.WriteAllBytesAsync(file, [2], token)));
            Assert.IsTrue(await coordinator.ReplaceIfUnchangedAsync(path, new byte[] { 2 }, new byte[] { 3 }));
            Assert.AreEqual(3, publication.Flushes);
            Assert.AreEqual(3, publication.Replacements);

            publication.Fail = true;
            await Assert.ThrowsExactlyAsync<IOException>(async () => await coordinator.PublishAndCommitAsync(path,
                false, async (file, token) => await File.WriteAllBytesAsync(file, [4], token)));
            publication.Fail = false;
            await coordinator.DrainPendingWritesAsync(path);
            CollectionAssert.AreEqual(new byte[] { 3 }, await File.ReadAllBytesAsync(path));
            Assert.AreEqual(3, publication.Flushes);
            Assert.AreEqual(3, publication.Replacements);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task DurableFileCommitUsesPublicationBeforeAcknowledgementIncludingDeletion()
    {
        var root = Path.Combine(Path.GetTempPath(), "idb-publication-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var publication = new RecordingPublication();
            var policy = StoragePolicy.Default with { DurabilityMode = StorageDurabilityMode.Durable };
            var coordinator = new CoalescingFileWriteCoordinator<IRecord>(new NoopLock(),
                new Config(root, ContractRepositoryType.FileSystem, policy), policy, publication);
            Assert.AreEqual(CommitBarrier.FullFlush, coordinator.CommitInfo.Barrier);
            Assert.AreEqual(CommitMethod.Conservative, coordinator.CommitInfo.Requested);
            var path = Path.Combine(root, "record.mpk");
            await coordinator.CommitEnvelopeAsync(path, false, async (_, staged, token) =>
                await File.WriteAllBytesAsync(staged, [1, 2, 3], token), afterCommit: () => Assert.AreEqual(1, publication.Replacements));
            Assert.AreEqual(1, publication.Flushes);
            publication.Fail = true;
            await Assert.ThrowsExactlyAsync<IOException>(async () =>
                await coordinator.CommitEnvelopeAsync(path, false, async (_, staged, token) =>
                    await File.WriteAllBytesAsync(staged, [7], token), afterCommit: () => Assert.Fail("Acknowledged failed flush")));
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
            Assert.AreEqual(1, publication.Replacements);
            publication.Fail = false;
            await coordinator.CommitEnvelopeAsync(path, true, (_, _, _) => ValueTask.CompletedTask,
                afterCommit: () => Assert.AreEqual(1, publication.Deletions));
            Assert.IsFalse(File.Exists(path));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void AppleFullFlushRetriesInterruptsAndRejectsUnsupportedRequests()
    {
        using var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle();
        int calls = 0;
        DurableFileSystem.FlushApple(handle, (_, command) =>
        {
            Assert.AreEqual(51, command);
            return ++calls == 1 ? 4 : 0;
        });
        Assert.AreEqual(2, calls);
        foreach (int error in new[] { 5, 22, 45, 102 })
            Assert.ThrowsExactly<IOException>(() => DurableFileSystem.FlushApple(handle, (_, _) => error));
    }

    [TestMethod]
    public void PlatformBarriersDescribeTheActualOperationAndRejectBadHandles()
    {
        var files = DurableFileSystem.Instance;
        using var invalid = new Microsoft.Win32.SafeHandles.SafeFileHandle();
        Assert.ThrowsExactly<ArgumentException>(() => files.FlushFile(invalid));
        string root = Directory.CreateTempSubdirectory("idb-barrier-").FullName;
        try
        {
            string destination = Path.Combine(root, "manifest");
            foreach (byte b in new byte[] { 1, 2 })
            {
                string path = Path.Combine(root, "staged");
                using (var stream = File.Create(path))
                {
                    stream.WriteByte(b);
                    stream.Flush();
                    files.FlushFile(stream.SafeFileHandle);
                }
                if (b == 1) files.PublishFile(path, destination);
                else files.ReplaceFile(path, destination);
                files.FlushDirectory(root);
                Assert.AreEqual(b, File.ReadAllBytes(destination).Single());
            }
            if (OperatingSystem.IsWindows()) StringAssert.Contains(files.DirectoryFlushStrategy, "MOVEFILE_WRITE_THROUGH");
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst() || OperatingSystem.IsTvOS())
                StringAssert.Contains(files.DirectoryFlushStrategy, "F_FULLFSYNC");
            if (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() || OperatingSystem.IsFreeBSD())
            {
                StringAssert.Contains(files.DirectoryFlushStrategy, "fsync(directory)");
                Assert.ThrowsExactly<IOException>(() => files.FlushDirectory(destination));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void AutomaticDoesNotChangeFileDurabilityOrQualifyAMountByName()
    {
        string root = Directory.CreateTempSubdirectory("idb-policy-").FullName;
        try
        {
            Assert.AreEqual(StoreFileSystem.Unknown, DurableFileSystem.InspectVolume(Path.Combine(root, "absent")));
            Assert.AreEqual(StoreFileSystem.Removable, DurableFileSystem.Describe(DriveType.Removable, "NTFS"));
            Assert.AreEqual(StoreFileSystem.Network, DurableFileSystem.Describe(DriveType.Network, "ext4"));
            Assert.AreEqual(StoreFileSystem.Overlay, DurableFileSystem.Describe(DriveType.Fixed, "overlayfs"));
            Assert.AreEqual(CommitCapabilities.None, DurableFileSystem.Instance.GetCommitCapabilities(root));
            foreach (var mode in Enum.GetValues<StorageDurabilityMode>())
            {
                var policy = StoragePolicy.Default with { DurabilityMode = mode, CommitMethod = CommitMethod.Automatic };
                var coordinator = new CoalescingFileWriteCoordinator<IRecord>(new NoopLock(),
                    new Config(root, ContractRepositoryType.FileSystem, policy), policy);
                Assert.AreEqual(CommitMethod.Automatic, coordinator.CommitInfo.Requested);
                Assert.AreEqual(mode == StorageDurabilityMode.Durable ? CommitBarrier.FullFlush : CommitBarrier.Performance,
                    coordinator.CommitInfo.Barrier);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static object Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
    private sealed class NoopLock : IStorageWriteLock, IAsyncDisposable
    {
        public ValueTask<IAsyncDisposable> AcquireAsync(string providerLocator, CancellationToken cancellationToken = default) => ValueTask.FromResult<IAsyncDisposable>(this);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class RecordingPublication : IFilePublication
    {
        public int Replacements, Deletions, Flushes;
        public bool Fail;
        public void FlushFile(Microsoft.Win32.SafeHandles.SafeFileHandle file)
        {
            if (Fail) throw new IOException("Injected file barrier failure.");
            Assert.AreEqual(Replacements, Flushes);
            PlatformFilePublication.Instance.FlushFile(file);
            Flushes++;
        }
        public void Replace(string stagedPath, string destinationPath) { PlatformFilePublication.Instance.Replace(stagedPath, destinationPath); Replacements++; }
        public void Delete(string path) { PlatformFilePublication.Instance.Delete(path); Deletions++; }
        public void FlushDirectory(string directoryPath) => PlatformFilePublication.Instance.FlushDirectory(directoryPath);
    }
}
