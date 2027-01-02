// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.InteropServices;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;
using static InterfaceDB.Development.Tests.Repositories.RepositoryNotificationTests;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class DirectoryPublicationBoundaryTests
{
    [TestMethod]
    public void PublicationStopsAtExistingParentAndDoesNotReflushProvisionedPaths()
    {
        var root = NewRoot();
        Directory.CreateDirectory(root);
        try
        {
            var publication = new RecordingPublication();
            IFilePublication service = publication;
            var nested = Path.Combine(root, "new", "nested");
            service.EnsureDirectory(nested);
            CollectionAssert.AreEquivalent(new[] { root, Path.Combine(root, "new"), nested },
                publication.Flushed.Distinct().ToArray());
            publication.Flushed.Clear();
            service.EnsureDirectory(nested);
            Assert.IsEmpty(publication.Flushed, "An already provisioned path needs no ancestor publication.");
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void FailedParentFlushIsRetriedBeforeAChildIsAcknowledged()
    {
        var root = NewRoot();
        Directory.CreateDirectory(root);
        try
        {
            var publication = new RecordingPublication { FailingPath = root };
            IFilePublication service = publication;
            var created = Path.Combine(root, "new");
            Assert.ThrowsExactly<IOException>(() => service.EnsureDirectory(created));
            publication.Flushed.Clear();
            Assert.ThrowsExactly<IOException>(() => service.EnsureDirectory(Path.Combine(created, "child")));
            Assert.IsFalse(Directory.Exists(Path.Combine(created, "child")));
            publication.FailingPath = null;
            service.EnsureDirectory(Path.Combine(created, "child"));
            Assert.IsTrue(publication.Flushed.Contains(root), "The failed link must not be forgotten on retry.");
            Assert.IsFalse(publication.Flushed.Contains(Path.GetDirectoryName(root)!));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    [DataRow(false, false, false)] [DataRow(false, true, false)]
    [DataRow(true, false, false)] [DataRow(true, true, false)]
    [DataRow(false, false, true)] [DataRow(false, true, true)]
    [DataRow(true, false, true)] [DataRow(true, true, true)]
    public async Task StoreSavesAndReopensBelowEnterOnlyAncestor(bool segment, bool durable, bool existingStore)
    {
        if (!OperatingSystem.IsLinux() || GetEffectiveUserId() == 0)
        {
            Assert.Inconclusive("Requires Linux running as a non-root user to enforce directory permissions.");
            return;
        }
        var root = NewRoot();
        var opaque = Path.Combine(root, "enter-only");
        var provisioned = existingStore ? Path.Combine(opaque, "store") : Path.Combine(opaque, "writable");
        Directory.CreateDirectory(provisioned);
        var storeRoot = existingStore ? provisioned : Path.Combine(provisioned, "new-store");
        File.SetUnixFileMode(opaque, UnixFileMode.UserExecute);
        try
        {
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => Directory.GetFileSystemEntries(opaque));
            var policy = StoragePolicy.Default with
            {
                DurabilityMode = durable ? StorageDurabilityMode.Durable : StorageDurabilityMode.Performance,
                WatchStorageChanges = false, ObjectCacheMode = StorageObjectCacheMode.MetadataOnly
            };
            var config = new Config(storeRoot, segment ? ContractRepositoryType.SegmentCore : ContractRepositoryType.FileSystem, policy);
            ServiceProvider Open()
            {
                var services = new ServiceCollection();
                if (segment) services.AddSegmentCoreRepository(config);
                else services.AddFileRepository(config);
                return services.BuildServiceProvider();
            }
            string savedKey;
            await using (var provider = Open())
            {
                var repository = provider.GetRequiredService<IRepository<IRecord>>();
                await repository.InitializeAsync();
                var saved = await repository.SaveAsync(new Record { Id = "saved", Value = 42 });
                savedKey = saved.Envelope!.EnvelopeCacheKey;
            }
            await using (var provider = Open())
            {
                var repository = provider.GetRequiredService<IRepository<IRecord>>();
                await repository.InitializeAsync();
                var saved = await repository.QueryFirstByStorageKeyAsync(savedKey);
                Assert.IsNotNull(saved);
                Assert.AreEqual(42, saved.Value);
                await repository.SaveAsync(new Record { Id = "after-reopen", Value = 43 });
            }
        }
        finally
        {
            File.SetUnixFileMode(opaque, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task WindowsReplacement_ReaderClosesWhileTheOriginalProposalIsPending()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows replacement semantics only.");
        var root = NewRoot();
        Directory.CreateDirectory(root);
        try
        {
            var destination = Path.Combine(root, "record");
            var proposal = Path.Combine(root, "proposal");
            File.WriteAllBytes(destination, [1]);
            File.WriteAllBytes(proposal, [2]);
            using var reader = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
            var waits = 0;
            Task<Stream>? next = null;
            Task<Stream>? cancelled = null;
            using var stop = new CancellationTokenSource();
            var error = WindowsFilePublication.Move(proposal, destination, replace: true, _ =>
            {
                Assert.AreEqual(1, ++waits);
                Assert.AreEqual(1, reader.ReadByte());
                var storage = FileRecordStorage.Instance;
                next = storage.OpenReadAsync(destination).AsTask();
                Assert.IsFalse(next.IsCompleted);
                cancelled = storage.OpenReadAsync(destination, stop.Token).AsTask();
                stop.Cancel();
                CollectionAssert.AreEqual(new byte[] { 2 }, File.ReadAllBytes(proposal));
                Assert.IsNull(WindowsFilePublication.PendingReplacement(proposal));
                reader.Dispose();
            });
            Assert.AreEqual(0, error);
            Assert.AreEqual(1, waits);
            Assert.IsNull(WindowsFilePublication.PendingReplacement(destination));
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await cancelled!);
            await using var current = await next!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(2, current.ReadByte());
            Assert.IsFalse(File.Exists(proposal));
            CollectionAssert.AreEqual(new byte[] { 2 }, File.ReadAllBytes(destination));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void WindowsReplacement_PersistentDenialIsBoundedAndCreateOnlyDoesNotRetry()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows replacement semantics only.");
        var root = NewRoot();
        Directory.CreateDirectory(root);
        try
        {
            var destination = Path.Combine(root, "record");
            var proposal = Path.Combine(root, "proposal");
            File.WriteAllBytes(destination, [1]);
            File.WriteAllBytes(proposal, [2]);
            using var reader = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
            var waits = new List<int>();
            var error = WindowsFilePublication.Move(proposal, destination, replace: true, milliseconds =>
            {
                waits.Add(milliseconds);
                Assert.IsLessThanOrEqualTo(7, waits.Count);
            });
            Assert.IsTrue(error is 5 or 32);
            Assert.IsNull(WindowsFilePublication.PendingReplacement(destination));
            Assert.IsGreaterThan(0, waits.Count);
            Assert.IsLessThanOrEqualTo(63, waits.Sum());
            Assert.AreNotEqual(0, WindowsFilePublication.Move(proposal, destination, replace: false,
                _ => Assert.Fail("Create-only publication must never retry.")));
            CollectionAssert.AreEqual(new byte[] { 1 }, File.ReadAllBytes(destination));
            CollectionAssert.AreEqual(new byte[] { 2 }, File.ReadAllBytes(proposal));
        }
        finally { Directory.Delete(root, true); }
    }

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "idb-directory-boundary-" + Guid.NewGuid().ToString("N"));
    [DllImport("libc", EntryPoint = "geteuid")] private static extern uint GetEffectiveUserId();

    private sealed class RecordingPublication : IFilePublication
    {
        public List<string> Flushed { get; } = [];
        public string? FailingPath { get; set; }
        public void FlushDirectory(string directoryPath)
        {
            if (directoryPath == FailingPath) throw new IOException("Injected parent barrier failure.");
            Flushed.Add(directoryPath);
        }
        public void Replace(string stagedPath, string destinationPath) => throw new NotSupportedException();
        public void Delete(string path) => throw new NotSupportedException();
    }
}
