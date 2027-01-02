// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Development.Experiments.BlockStorage.Comparison;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Repositories;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

public sealed partial class BlockRepositoryTests
{
    private sealed class ObservedWrites : IRevisionObjectSerializer<IComparisonItem>
    {
        private readonly BinaryObjectSerializer<IComparisonItem> _inner = new(runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        internal readonly TaskCompletionSource Prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _count;
        public byte[] Serialize(IObjectEnvelope<IComparisonItem> envelope)
        {
            var result = _inner.Serialize(envelope);
            if (envelope.ObjectInstance!.Score >= 100 && Interlocked.Increment(ref _count) == 3)
                Prepared.TrySetResult();
            return result;
        }
        public IObjectEnvelope<IComparisonItem> Deserialize(byte[] data) => _inner.Deserialize(data);
        public long ReadRevision(ReadOnlyMemory<byte> data) => _inner.ReadRevision(data);
        public ValueTask<long> ReadRevisionAsync(Stream source, CancellationToken token = default)
            => _inner.ReadRevisionAsync(source, token);
    }

    [TestMethod]
    public async Task WriteQueue_PreparesDistinctUpdatesWhileFlushHoldsPublication()
    {
        using var root = new ScratchDirectory();
        using var files = new SharedFlushTests.ControlledFlush();
        var serializer = new ObservedWrites();
        var services = new ServiceCollection();
        var policy = Policy() with { RepositoryNotifications = null };
        services.AddSingleton<IDurableFileSystem>(files);
        services.AddKeyedSingleton<IObjectSerializer<IComparisonItem>>("block-comparison", serializer);
        services.AddBlockRepository(new ComparisonConfig(root.Path, ContractRepositoryType.Blocks, policy),
            storageIdentityFactory: new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        await using var provider = services.BuildServiceProvider(true);
        var db = provider.GetRequiredService<IRepository<IComparisonItem>>();
        await db.InitializeAsync();
        var rows = await db.SaveManyAsync(Enumerable.Range(1, 3).Select(ComparisonItem.Create).ToArray());
        Assert.IsNotNull(await db.SearchFirstAsync(x => x.Score == 1));
        foreach (var row in rows) row.Score += 100;
        await using var queue = new RepositoryWriteQueue<IComparisonItem>(db,
            new ScalarWriteSnapshotter<IComparisonItem>(_ => throw new AssertFailedException("Persisted rows already have a key.")),
            new() { MaximumConcurrentSaves = 3 });
        files.Arm();
        var timeout = TimeSpan.FromSeconds(5);
        Assert.IsTrue(queue.TrySubmit(rows[0], out var first));
        try
        {
            await files.InFlight.Task.WaitAsync(timeout);
            Assert.IsTrue(queue.TrySubmit(rows[1], out var second));
            Assert.IsTrue(queue.TrySubmit(rows[2], out var third));
            await serializer.Prepared.Task.WaitAsync(timeout);
            Assert.IsFalse(first.IsCompleted || second.IsCompleted || third.IsCompleted);
            Assert.AreEqual(1, files.Calls);
            Assert.AreEqual(1, (await db.SearchFirstAsync(x => x.Score == 1).AsTask().WaitAsync(timeout))!.Score);
            Assert.IsNull(await db.SearchFirstAsync(x => x.Score == 101).AsTask().WaitAsync(timeout));
        }
        finally { files.Release.Set(); }
        await queue.DrainAsync().AsTask().WaitAsync(timeout);
        Assert.AreEqual(3L, queue.Status.Succeeded);
        Assert.IsNull(await db.SearchFirstAsync(x => x.Score == 1));
        Assert.AreEqual(101, (await db.SearchFirstAsync(x => x.Score == 101))!.Score);
    }

    private sealed class InvalidCopy : IWriteSnapshotter<IComparisonItem>
    {
        public WriteSnapshot<IComparisonItem> Capture(IComparisonItem entity) => new(ComparisonItem.Create(5), 1234, "new");
    }

    [TestMethod]
    public async Task WriteQueue_RejectsSnapshotThatTurnsAnEditIntoAnInsert()
    {
        using var root = new ScratchDirectory();
        await using var provider = Build(false, root.Path, Policy());
        var db = provider.GetRequiredService<IRepository<IComparisonItem>>();
        await db.InitializeAsync();
        var draft = await db.SaveAsync(ComparisonItem.Create(5));
        await using var queue = new RepositoryWriteQueue<IComparisonItem>(db, new InvalidCopy(), new());
        Assert.Throws<InvalidOperationException>(() => queue.TrySubmit(draft, out _));
        Assert.AreEqual(new RepositoryWriteQueueStatus(0, 0, 0, 0, true), queue.Status);
    }

    [TestMethod]
    [DataRow(false, "messagepack")]
    [DataRow(true, "messagepack")]
    [DataRow(false, "protobuf")]
    [DataRow(true, "protobuf")]
    public async Task WriteQueue_IsolatesDraftAndWaitsForPublication(bool tree, string format)
    {
        using var root = new ScratchDirectory();
        using var files = new SharedFlushTests.ControlledFlush();
        var policy = Policy();
        long revision;
        await using (var provider = Build(tree, root.Path, policy, format, fileSystem: files))
        {
            var db = provider.GetRequiredService<IEnvelopeMetadataRepository<IComparisonItem>>();
            await db.InitializeAsync();
            var draft = await db.SaveWithExtensionMetadataAsync(ComparisonItem.Create(1), null, [2, 4]);
            var expected = draft.Envelope!.RevisionTimestampUtcMicroseconds;
            draft.Score = 100;
            Exception? reported = null;
            await using var queue = new RepositoryWriteQueue<IComparisonItem>(db, new ScalarWriteSnapshotter<IComparisonItem>(),
                new() { MaximumPending = 2, MaximumConcurrentSaves = 2, OnFailure = e => reported = e });
            files.Arm();
            using var stop = new CancellationTokenSource();
            Assert.IsTrue(queue.TrySubmit(draft, out var accepted, stop.Token));
            Task shutdown;
            try
            {
                await files.InFlight.Task.WaitAsync(TimeSpan.FromSeconds(5));
                draft.Score = 101;
                draft.Data[0] = 42;
                draft.Envelope.ExtensionMetadata![1] = 42;
                Assert.IsTrue(queue.TrySubmit(draft, out var stale));
                Assert.IsFalse(queue.TrySubmit(ComparisonItem.Create(2), out var refused));
                Assert.IsNull(refused);
                Assert.AreEqual(2, queue.Status.Pending);
                Assert.IsTrue(queue.Status.PendingBytes > 0);
                Assert.IsFalse(accepted.IsCompleted);
                Assert.IsFalse(stale.IsCompleted);
                stop.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => queue.DrainAsync(stop.Token).AsTask());
                shutdown = queue.DisposeAsync().AsTask();
                Assert.IsFalse(shutdown.IsCompleted);
                Assert.Throws<ObjectDisposedException>(() => queue.TrySubmit(draft, out _));
                files.Release.Set();
                var result = await accepted;
                var conflict = await Assert.ThrowsAsync<WriteConflictException<IComparisonItem>>(() => stale);
                Assert.AreSame(conflict, reported);
                Assert.AreNotSame(draft, result);
                Assert.AreNotSame(draft.Envelope, result.Envelope);
                Assert.AreEqual(expected, draft.Envelope.RevisionTimestampUtcMicroseconds);
                revision = result.Envelope!.RevisionTimestampUtcMicroseconds;
                Assert.IsTrue(revision > expected);
                Assert.AreEqual(100, result.Score);
                Assert.AreEqual((byte)1, result.Data[0]);
                CollectionAssert.AreEqual(new byte[] { 2, 4 }, result.Envelope.ExtensionMetadata);
            }
            finally { files.Release.Set(); }
            await shutdown;
            Assert.AreEqual(new RepositoryWriteQueueStatus(0, 0, 1, 1, false), queue.Status);
            Assert.AreEqual(1, files.Calls);
        }

        await using var fresh = Build(tree, root.Path, policy, format);
        var reopened = fresh.GetRequiredService<IRepository<IComparisonItem>>();
        await reopened.InitializeAsync();
        Assert.IsNull(await reopened.SearchFirstAsync(x => x.Score == 101));
        var stored = await reopened.SearchFirstAsync(x => x.Score == 100);
        Assert.AreEqual(revision, stored!.Envelope!.RevisionTimestampUtcMicroseconds);
        CollectionAssert.AreEqual(new byte[] { 2, 4 }, stored.Envelope.ExtensionMetadata);
        Assert.AreEqual((byte)1, stored.Data[0]);
    }

    [TestMethod]
    public async Task WriteQueue_ByteBoundAndFailureObservationCoverIgnoredSaves()
    {
        using var root = new ScratchDirectory();
        using var files = new SharedFlushTests.ControlledFlush();
        await using var provider = Build(false, root.Path, Policy(), fileSystem: files);
        var db = provider.GetRequiredService<IRepository<IComparisonItem>>();
        await db.InitializeAsync();
        var model = ComparisonItem.Create(1);
        var factory = new ScalarWriteSnapshotter<IComparisonItem>(x => x.Id);
        var charge = factory.Capture(model).Bytes;
        var failures = 0;
        await using var queue = new RepositoryWriteQueue<IComparisonItem>(db, factory,
            new() { MaximumPendingBytes = charge, OnFailure = _ => { failures++; throw new Exception("observer"); } });
        var tooLarge = ComparisonItem.Create(2);
        tooLarge.Name += "!";
        Assert.Throws<ArgumentException>(() => queue.TrySubmit(tooLarge, out _));
        Assert.Throws<OperationCanceledException>(() => queue.TrySubmit(model, out _, new(true)));
        files.Arm("failure");
        Assert.IsTrue(queue.TrySubmit(model, out var success));
        try
        {
            await files.InFlight.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(charge, queue.Status.PendingBytes);
            Assert.IsFalse(queue.TrySubmit(ComparisonItem.Create(2), out _));
            using var stop = new CancellationTokenSource();
            var drain = queue.DrainAsync(stop.Token).AsTask();
            Assert.IsFalse(drain.IsCompleted);
            stop.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => drain);
        }
        finally { files.Release.Set(); }
        await success;
        Assert.IsTrue(queue.TrySubmit(ComparisonItem.Create(2), out _));
        await queue.DrainAsync();
        Assert.AreEqual(1, failures);
        Assert.AreEqual(2, files.Calls);
        Assert.AreEqual(new RepositoryWriteQueueStatus(0, 0, 1, 1, true), queue.Status);
    }

    [TestMethod]
    public async Task WriteQueue_RegisteredOwnerDrainsBeforeRepositoryDisposal()
    {
        using var root = new ScratchDirectory();
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddRepositoryWriteQueue<IComparisonItem>("missing"));
        services.AddBlockRepository(new ComparisonConfig(root.Path, ContractRepositoryType.Blocks, Policy()),
            storageIdentityFactory: new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        services.AddRepositoryWriteQueue<IComparisonItem>("block-comparison");
        Task<IComparisonItem>? completed;
        await using (var provider = services.BuildServiceProvider(true))
        {
            var queue = provider.GetRequiredKeyedService<IRepositoryWriteQueue<IComparisonItem>>("block-comparison");
            Assert.IsTrue(queue.TrySubmit(ComparisonItem.Create(7), out completed));
        }
        Assert.IsTrue(completed.IsCompletedSuccessfully);
        await using var fresh = Build(false, root.Path, Policy());
        var repo = fresh.GetRequiredService<IRepository<IComparisonItem>>();
        await repo.InitializeAsync();
        Assert.AreEqual(7, (await repo.QueryFirstByStorageKeyAsync((await completed).Id))!.Score);
    }
}
