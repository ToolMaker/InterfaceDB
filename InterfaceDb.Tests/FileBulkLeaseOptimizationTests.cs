// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Text;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class FileBulkLeaseOptimizationTests
{
    [TestMethod]
    public async Task GuardedProposalScans_ShareOnlyTheNextInventoryAndNeverReuseAMiss()
    {
        await using var env = new TestEnvironment();
        using var directory = new ControlledDirectory();
        var lookup = new GuardedFileProposals(directory);
        var first = Task.Run(() => lookup.FindAsync(env.Root, "old.mpk").AsTask());
        Task<string[]> a, b, late;
        try
        {
            await directory.First.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await File.WriteAllTextAsync(Path.Combine(env.Root, "a.mpk.pending.002.delete.ready"), "");
            await File.WriteAllTextAsync(Path.Combine(env.Root, "a.mpk.pending.001.ready"), "old");
            await File.WriteAllTextAsync(Path.Combine(env.Root, "a.mpk.pending.003.writing"), "partial");
            await File.WriteAllTextAsync(Path.Combine(env.Root, "abc.mpk.pending.001.ready"), "unrelated");
            a = lookup.FindAsync(env.Root, "a.mpk").AsTask();
            b = lookup.FindAsync(env.Root, "b.mpk").AsTask();
            directory.ReleaseFirst.Set();
            await directory.Second.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await File.WriteAllTextAsync(Path.Combine(env.Root, "b.mpk.pending.002.ready"), "new");
            late = lookup.FindAsync(env.Root, "b.mpk").AsTask();
        }
        finally
        {
            directory.ReleaseFirst.Set();
            directory.ReleaseSecond.Set();
        }
        Assert.HasCount(0, await first);
        CollectionAssert.AreEqual(new[] { "a.mpk.pending.001.ready", "a.mpk.pending.002.delete.ready" },
            (await a).Select(Path.GetFileName).ToArray());
        Assert.HasCount(0, await b);
        Assert.AreEqual("b.mpk.pending.002.ready", Path.GetFileName((await late).Single()));
        Assert.AreEqual(3, directory.Scans, "The two waiting readers must use one new scan.");
        await File.WriteAllTextAsync(Path.Combine(env.Root, "old.mpk.pending.003.ready"), "after");
        Assert.HasCount(1, await lookup.FindAsync(env.Root, "old.mpk"));
        Assert.AreEqual(4, directory.Scans);
    }

    [TestMethod]
    public async Task GuardedProposalScans_SharedFailureDoesNotPoisonOtherDirectoriesOrFollowingScans()
    {
        await using var env = new TestEnvironment();
        using var directory = new ControlledDirectory { FailSecond = true };
        var lookup = new GuardedFileProposals(directory);
        var first = Task.Run(() => lookup.FindAsync(env.Root, "first.mpk").AsTask());
        Task<string[]> a, b, next;
        try
        {
            await directory.First.Task.WaitAsync(TimeSpan.FromSeconds(10));
            a = lookup.FindAsync(env.Root, "a.mpk").AsTask();
            b = lookup.FindAsync(env.Root, "b.mpk").AsTask();
            directory.ReleaseFirst.Set();
            await directory.Second.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var other = Directory.CreateDirectory(Path.Combine(env.Root, "other")).FullName;
            await File.WriteAllTextAsync(Path.Combine(other, "a.mpk.pending.001.ready"), "other");
            Assert.HasCount(1, await lookup.FindAsync(other, "a.mpk"));
            await File.WriteAllTextAsync(Path.Combine(env.Root, "a.mpk.pending.002.ready"), "later");
            next = lookup.FindAsync(env.Root, "a.mpk").AsTask();
        }
        finally
        {
            directory.ReleaseFirst.Set();
            directory.ReleaseSecond.Set();
        }
        Assert.HasCount(0, await first);
        await Assert.ThrowsExactlyAsync<IOException>(() => a);
        await Assert.ThrowsExactlyAsync<IOException>(() => b);
        Assert.AreEqual("a.mpk.pending.002.ready", Path.GetFileName((await next).Single()));
    }

    [TestMethod]
    public async Task GuardedProposalScans_PublishInTheOriginalOrderBeforeTheConditionalCheck()
    {
        await using var env = new TestEnvironment();
        var owner = env.CreateCoordinator();
        var path = Path.Combine(env.Root, "record-6.mpk");
        var other = Path.Combine(env.Root, "record-60.mpk.pending.003.ready");
        await File.WriteAllTextAsync(path, "old");
        await File.WriteAllTextAsync(path + ".pending.001.delete.ready", "");
        await File.WriteAllTextAsync(path + ".pending.002.ready", "new");
        await File.WriteAllTextAsync(other, "unrelated");
        await owner.InspectCommittedAsync(path, async (current, ct) =>
        {
            Assert.AreEqual("new", await File.ReadAllTextAsync(current!, ct));
        });
        await File.WriteAllTextAsync(path + ".pending.003.delete.ready", "");
        await owner.InspectCommittedAsync(path, (current, _) =>
        {
            Assert.IsNull(current);
            return ValueTask.CompletedTask;
        });
        Assert.IsFalse(File.Exists(path));
        Assert.AreEqual("unrelated", await File.ReadAllTextAsync(other));
        Assert.HasCount(0, Directory.GetFiles(env.Root, "record-6.mpk.pending.*.ready"));
    }

    private sealed class ControlledDirectory : IReadyFileDirectory, IDisposable
    {
        internal readonly TaskCompletionSource First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim ReleaseFirst = new(), ReleaseSecond = new();
        internal int Scans;
        internal bool FailSecond { get; init; }
        public IEnumerable<string> Enumerate(string directory)
        {
            var snapshot = ReadyFileDirectory.Instance.Enumerate(directory).ToArray();
            int scan = Interlocked.Increment(ref Scans);
            if (scan is 1 or 2)
            {
                (scan == 1 ? First : Second).TrySetResult();
                if (!(scan == 1 ? ReleaseFirst : ReleaseSecond).Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("The test did not finish the inventory.");
            }
            if (scan == 2 && FailSecond) throw new IOException("Injected directory enumeration failure.");
            return snapshot;
        }
        public void Dispose() { ReleaseFirst.Dispose(); ReleaseSecond.Dispose(); }
    }

    [TestMethod]
    public async Task UnsupportedLeasesFailBeforeReclaimingOrWriting()
    {
        await using var environment = new TestEnvironment();
        var marker = Path.Combine(environment.Root, ".idb-migration.lock");
        await File.WriteAllTextAsync(marker, "owned by another process");
        var validation = new RejectLeases();
        var coordinator = environment.CreateCoordinator(validation);
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => coordinator.AcquireMigrationScopeAsync().AsTask());
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => coordinator.CommitEnvelopeAsync(
            Path.Combine(environment.Root, "new.mpk"), false, (_, _, _) => throw new AssertFailedException("Must not write.")).AsTask());
        Assert.AreEqual("owned by another process", await File.ReadAllTextAsync(marker));
        Assert.AreEqual(2, validation.Attempts, "A failed capability check must never be cached as successful.");
    }

    [TestMethod]
    public async Task ExclusiveHandleProbeUsesOnlyItsOwnedFile()
    {
        await using var environment = new TestEnvironment();
        var existing = Path.Combine(environment.Root, "unrelated");
        await File.WriteAllTextAsync(existing, "keep");
        PlatformFileLeaseValidation.Instance.RequireExclusiveHandles(environment.Root);
        Assert.IsEmpty(Directory.GetFiles(environment.Root, ".idb-lock-probe-*"));
        Assert.AreEqual("keep", await File.ReadAllTextAsync(existing));
    }

    private sealed class RejectLeases : IFileLeaseValidation
    {
        public int Attempts { get; private set; }
        public void RequireExclusiveHandles(string directory)
        { Attempts++; throw new NotSupportedException("Injected unsupported locking."); }
    }

    [TestMethod]
    public async Task RecentAbandonedMigrationLeaseIsRecoveredWithoutWaitingForAge()
    {
        await using var environment = new TestEnvironment();
        await File.WriteAllTextAsync(Path.Combine(environment.Root, ".idb-migration.lock"), "legacy abandoned lease");
        await File.WriteAllTextAsync(Path.Combine(environment.Root, ".idb-writer.abandoned.lock"), "legacy abandoned writer");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await using (await environment.CreateCoordinator().AcquireMigrationScopeAsync(stop.Token))
            Assert.IsFalse(File.Exists(Path.Combine(environment.Root, ".idb-writer.abandoned.lock")));
        Assert.IsFalse(File.Exists(Path.Combine(environment.Root, ".idb-migration.lock")));
    }

    [TestMethod]
    public async Task LiveLegacyLeaseIsNeverReclaimedEvenWhenItsTimestampIsOld()
    {
        await using var environment = new TestEnvironment();
        var path = Path.Combine(environment.Root, ".idb-migration.lock");
        await File.WriteAllTextAsync(path, "legacy live lease");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        await using (var legacy = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            await Assert.ThrowsAsync<OperationCanceledException>(() => environment.CreateCoordinator().AcquireMigrationScopeAsync(stop.Token).AsTask());
            Assert.IsTrue(File.Exists(path));
        }
        await using var recovered = await environment.CreateCoordinator().AcquireMigrationScopeAsync();
    }

    [TestMethod]
    public async Task DurableBulkWritesShareOneLeasePerBoundedWindow()
    {
        await using var environment = new TestEnvironment();
        var observed = new ConcurrentDictionary<string, string>();
        var serializer = new CallbackSerializer((record, _) =>
        {
            var leases = Directory.GetFiles(environment.Root, ".idb-writer.*.lock");
            Assert.HasCount(1, leases);
            observed[record.Id] = leases[0];
            return ValueTask.CompletedTask;
        });
        var writer = environment.CreateWriter(serializer);
        var records = Enumerable.Range(0, 8).Select(index => new Record { Id = index.ToString() }).ToArray();
        var results = await writer.WriteManyAsync(records);

        Assert.HasCount(8, results);
        Assert.HasCount(1, observed.Where(item => int.Parse(item.Key) < 4).Select(item => item.Value).Distinct().ToArray());
        Assert.HasCount(1, observed.Where(item => int.Parse(item.Key) >= 4).Select(item => item.Value).Distinct().ToArray());
        Assert.HasCount(2, observed.Values.Distinct().ToArray());
        Assert.IsEmpty(Directory.GetFiles(environment.Root, ".idb-writer.*.lock"));
        Assert.IsEmpty(Directory.GetFiles(environment.Root, "*.pending.*"));
    }

    [TestMethod]
    public async Task MigrationWaitsUntilEveryWorkerInTheWindowHasFinished()
    {
        await using var environment = new TestEnvironment();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var writer = environment.CreateWriter(new CallbackSerializer(async (record, token) =>
        {
            if (Interlocked.Increment(ref active) == 2) { entered.TrySetResult(); }
            await (record.Id == "first" ? releaseFirst.Task : releaseSecond.Task).WaitAsync(token);
        }));
        var writes = writer.WriteManyAsync(new[] { new Record { Id = "first" }, new Record { Id = "second" } }).AsTask();
        Task<IAsyncDisposable>? migration = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            migration = environment.CreateCoordinator().AcquireMigrationScopeAsync().AsTask();
            await WaitUntil(() => File.Exists(Path.Combine(environment.Root, ".idb-migration.lock")));
            Assert.IsFalse(migration.IsCompleted);
            releaseFirst.TrySetResult();
            await WaitUntil(() => File.Exists(Path.Combine(environment.Root, "first.mpk")));
            Assert.IsFalse(migration.IsCompleted, "Finishing one worker must not release the window's writer lease.");
            releaseSecond.TrySetResult();
            await writes;
            await using var scope = await migration.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(File.Exists(Path.Combine(environment.Root, "second.mpk")));
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            await writes;
            if (migration is not null) { await (await migration).DisposeAsync(); }
        }
    }

    [TestMethod]
    public async Task CanceledWindowReleasesItsLeaseAfterAllWorkersExit()
    {
        await using var environment = new TestEnvironment();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var writer = environment.CreateWriter(new CallbackSerializer(async (_, token) =>
        {
            if (Interlocked.Increment(ref active) == 2) { entered.TrySetResult(); }
            await never.Task.WaitAsync(token);
        }));
        var writes = writer.WriteManyAsync(new[] { new Record { Id = "first" }, new Record { Id = "second" } }, cancellation.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => writes);
            Assert.IsEmpty(Directory.GetFiles(environment.Root, ".idb-writer.*.lock"));
            Assert.IsEmpty(Directory.GetFiles(environment.Root, "*.pending.*"));
            Assert.AreEqual(0, FileObjectWriter<Record>.RetainedIdentitySemaphoreCount);
            await using var migration = await environment.CreateCoordinator().AcquireMigrationScopeAsync();
        }
        finally
        {
            cancellation.Cancel();
            never.TrySetResult();
            try { await writes; } catch (OperationCanceledException) { }
        }
    }

    [TestMethod]
    public async Task PartialFailureKeepsSuccessfulCommitsAndReleasesTheWindowLease()
    {
        await using var environment = new TestEnvironment();
        var writer = environment.CreateWriter(new CallbackSerializer((record, _) =>
            record.Id == "fail" ? ValueTask.FromException(new IOException("injected serialization failure")) : ValueTask.CompletedTask));
        var error = await Assert.ThrowsExactlyAsync<StorageBulkOperationException>(() => writer.WriteManyAsync(new[]
        {
            new Record { Id = "before" }, new Record { Id = "fail" }, new Record { Id = "after" }
        }).AsTask());

        CollectionAssert.AreEqual(new[] { 0, 2 }, error.SucceededIndexes.ToArray());
        Assert.HasCount(1, error.Failures);
        Assert.AreEqual(1, error.Failures[0].Index);
        Assert.IsTrue(File.Exists(Path.Combine(environment.Root, "before.mpk")));
        Assert.IsTrue(File.Exists(Path.Combine(environment.Root, "after.mpk")));
        Assert.IsFalse(File.Exists(Path.Combine(environment.Root, "fail.mpk")));
        Assert.IsEmpty(Directory.GetFiles(environment.Root, ".idb-writer.*.lock"));
        Assert.IsEmpty(Directory.GetFiles(environment.Root, "*.pending.*"));
        await using var migration = await environment.CreateCoordinator().AcquireMigrationScopeAsync();
    }

    [TestMethod]
    public async Task CancellationWaitingForWriteSemaphoreDoesNotLeakIdentityLease()
    {
        await using var environment = new TestEnvironment();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var writer = environment.CreateWriter(new CallbackSerializer(async (_, token) =>
        {
            if (Interlocked.Increment(ref count) == 2) { entered.TrySetResult(); }
            await release.Task.WaitAsync(token);
        }));
        var first = writer.WriteAsync(new Record { Id = "first" }).AsTask();
        var second = writer.WriteAsync(new Record { Id = "second" }).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var cancellation = new CancellationTokenSource();
            var third = writer.WriteAsync(new Record { Id = "third" }, cancellation.Token).AsTask();
            await WaitUntil(() => FileObjectWriter<Record>.RetainedIdentitySemaphoreCount == 3);
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => third);
            Assert.AreEqual(2, FileObjectWriter<Record>.RetainedIdentitySemaphoreCount);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(first, second);
        }

        Assert.AreEqual(0, FileObjectWriter<Record>.RetainedIdentitySemaphoreCount);
    }

    [TestMethod]
    public async Task LinkedReadExcludesRecoveryAndSameCoordinatorWriters()
    {
        await using var environment = new TestEnvironment();
        var coordinator = environment.Coordinator;
        var recovery = environment.CreateCoordinator();
        var payload = Path.Combine(environment.Root, "recover.mpk");
        var ready = payload + ".pending.0001.ready";
        var fresh = Path.Combine(environment.Root, "live.mpk");
        await File.WriteAllTextAsync(ready, "committed");
        Task reader;
        Task<bool> writer;
        await using (await ((IRelationshipFileLease)coordinator).AcquireReadAsync(CancellationToken.None))
        {
            reader = recovery.DrainPendingWritesAsync(payload).AsTask();
            writer = coordinator.PublishAndCommitAsync(fresh, true,
                (path, token) => new ValueTask(File.WriteAllTextAsync(path, "new", token))).AsTask();
            Assert.IsFalse(reader.IsCompleted);
            Assert.IsFalse(writer.IsCompleted);
            Assert.IsTrue(File.Exists(ready));
            Assert.IsFalse(File.Exists(payload));
            Assert.IsFalse(File.Exists(fresh));
        }
        await Task.WhenAll(reader, writer).WaitAsync(TimeSpan.FromSeconds(12));
        Assert.AreEqual("committed", await File.ReadAllTextAsync(payload));
        Assert.AreEqual("new", await File.ReadAllTextAsync(fresh));
    }

    [TestMethod]
    public async Task RecoveryInventoryCommitsReadyFilesAndCleansOnlyStaleWritingFiles()
    {
        await using var environment = new TestEnvironment();
        var ready = Path.Combine(environment.Root, "recover.mpk.pending.0001.ready");
        var deleted = Path.Combine(environment.Root, "deleted.mpk");
        var stale = Path.Combine(environment.Root, "stale.mpk.pending.0001.writing");
        var recent = Path.Combine(environment.Root, "recent.mpk.pending.0001.writing");
        var unrelated = Path.Combine(environment.Root, "other.txt.pending.0001.ready");
        await File.WriteAllTextAsync(ready, "committed");
        await File.WriteAllTextAsync(deleted, "deleted");
        await File.WriteAllTextAsync(deleted + ".pending.0001.delete.ready", string.Empty);
        await File.WriteAllTextAsync(stale, "stale");
        await File.WriteAllTextAsync(recent, "recent");
        await File.WriteAllTextAsync(unrelated, "unrelated");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-1));

        await environment.Coordinator.DrainPendingWritesAsync(environment.Root, ".mpk");

        Assert.AreEqual("committed", await File.ReadAllTextAsync(Path.Combine(environment.Root, "recover.mpk")));
        Assert.IsFalse(File.Exists(ready));
        Assert.IsFalse(File.Exists(deleted));
        Assert.IsFalse(File.Exists(stale));
        Assert.IsTrue(File.Exists(recent));
        Assert.IsTrue(File.Exists(unrelated));
    }

    private static async Task WaitUntil(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!predicate()) { await Task.Delay(5, timeout.Token); }
    }

    private sealed class TestEnvironment : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "InterfaceDbBulkLeases", Guid.NewGuid().ToString("N"));
        public StoragePolicy Policy { get; } = StoragePolicy.Default with
        {
            DurabilityMode = StorageDurabilityMode.Durable,
            MaxConcurrency = 2,
            BulkWriteBatchSize = 4,
            ObjectCacheMode = StorageObjectCacheMode.StrongObject,
            UseSingleWriteBuffer = false,
            WatchStorageChanges = false,
            WriteLockRetryDelay = TimeSpan.FromMilliseconds(5),
            WriteLockTimeout = TimeSpan.FromSeconds(10)
        };
        public CoalescingFileWriteCoordinator<Record> Coordinator { get; }
        private readonly Config _config;
        public TestEnvironment()
        {
            Directory.CreateDirectory(Root);
            _config = new Config(Root, Policy);
            Coordinator = CreateCoordinator();
        }

        public CoalescingFileWriteCoordinator<Record> CreateCoordinator(IFileLeaseValidation? validation = null)
            => new(new SidecarFileWriteLock<Record>(Policy), _config, Policy, null, validation);

        public FileObjectWriter<Record> CreateWriter(IObjectSerializer<Record> serializer)
            => new(serializer, new Lifecycle(Root), _config, Policy,
                new EnvelopeConcurrentDictionary<string, IObjectEnvelope<Record>>(), Coordinator, new Identity());

        public ValueTask DisposeAsync()
        {
            Directory.Delete(Root, recursive: true);
            return ValueTask.CompletedTask;
        }
    }

    public sealed class Record : IStoredContract<Record>
    {
        public required string Id { get; init; }
        public IObjectEnvelope<Record>? Envelope { get; set; }
    }

    private sealed class Lifecycle(string root) : IEnvelopeLifecycle<Record>
    {
        public ValueTask<IObjectEnvelope<Record>> WrapAsync(Record entity)
        {
            entity.Envelope ??= new FileObjectEnvelope<Record>
            {
                EnvelopeCacheKey = entity.Id,
                VersionTag = "1.0.0",
                Location = Path.Combine(root, entity.Id + ".mpk"),
                ObjectInstance = entity,
                State = StorageObjectState.Active
            };
            return ValueTask.FromResult(entity.Envelope);
        }
        public Record Unwrap(IObjectEnvelope<Record> envelope) => envelope.ObjectInstance!;
    }

    private sealed class Identity : IEnvelopeStorageIdentityFactory<Record>
    {
        public StorageObjectCardinality ObjectCardinality => StorageObjectCardinality.Single;
        public void InitEnvelope(IObjectEnvelope<Record> envelope) { }
    }

    private sealed class CallbackSerializer(Func<Record, CancellationToken, ValueTask> beforeWrite) : IRevisionObjectSerializer<Record>
    {
        private readonly BinaryObjectSerializer<Record> _inner = new();
        public long ReadRevision(ReadOnlyMemory<byte> payload) => _inner.ReadRevision(payload);
        public ValueTask<long> ReadRevisionAsync(Stream source, CancellationToken cancellationToken = default) => _inner.ReadRevisionAsync(source, cancellationToken);
        public byte[] Serialize(IObjectEnvelope<Record> envelope) => _inner.Serialize(envelope);
        public IObjectEnvelope<Record> Deserialize(byte[] data) => _inner.Deserialize(data);
        public async ValueTask SerializeAsync(IObjectEnvelope<Record> envelope, Stream destination, CancellationToken cancellationToken = default)
        {
            await beforeWrite(envelope.ObjectInstance!, cancellationToken);
            await destination.WriteAsync(Serialize(envelope), cancellationToken);
        }
    }

    private sealed class Config(string root, StoragePolicy policy) : IDbContractConfigDto<Record>
    {
        public string EnvelopeDICacheKey => root;
        public string ContractName => "lease-test";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? DataRoot => root;
        public string? ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => ContractRepositoryType.FileSystem;
        public StoragePolicy? StoragePolicy => policy;
    }
}
