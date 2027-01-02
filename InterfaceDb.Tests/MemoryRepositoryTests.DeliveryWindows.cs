// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Repositories.Envelopes;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class MemoryRepositoryTests
{
    [TestMethod]
    public async Task FirstKeyReadPreservesLogicalOrderCancellationAndOwnership()
    {
        var services = new ServiceCollection();
        services.AddMemoryRepository<IEntry>("memory", storageIdentityFactory: new Identity(StorageObjectCardinality.Multiple));
        await using var provider = Build(services);
        var db = Memory(provider);
        var saved = await db.SaveManyAsync(Enumerable.Range(0, 8)
            .Select(i => new Entry { Code = "order-5", Amount = i, Tags = ["original"] }));
        await db.DeleteAsync(saved[0]);
        var first = await db.QueryManyByStorageKeyAsync("order-5").FirstAsync();
        var byKey = await db.QueryFirstByStorageKeyAsync("order-5");
        Assert.IsNotNull(byKey);
        Assert.AreEqual(first.Envelope!.EnvelopeCacheKey, byKey.Envelope!.EnvelopeCacheKey);
        Assert.AreEqual(first.Envelope.RevisionTimestampUtcMicroseconds, byKey.Envelope.RevisionTimestampUtcMicroseconds);
        byKey.Tags.Clear();
        Assert.AreEqual("original", (await db.QueryFirstByStorageKeyAsync(byKey.Envelope.EnvelopeCacheKey))!.Tags.Single());
        Assert.IsNull(await db.QueryFirstByStorageKeyAsync("missing"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await db.QueryFirstByStorageKeyAsync(" "));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await db.QueryFirstByStorageKeyAsync("order-5", new CancellationToken(true)));
    }

    [TestMethod]
    [DataRow(MemoryWriteMode.WriteThrough)]
    [DataRow(MemoryWriteMode.WriteBehind)]
    public async Task EncryptedBatchKeepsDetachedFieldsAndReopensWithRevisions(MemoryWriteMode mode)
    {
        using var scratch = new Scratch();
        var services = new ServiceCollection();
        services.AddInterfaceDbAesGcmEncryption("segment", new Key());
        services.AddInterfaceDbAesGcmEncryption("memory", new Key());
        services.AddSegmentCoreRepository(new Store<ISecret>("segment", scratch.Root, ContractRepositoryType.SegmentCore, Notifying));
        services.AddMemoryRepository<ISecret>("memory", new()
        {
            Mode = mode, BackingRepositories = ["segment"], MaximumDeliveryBatchSize = 8
        }, Notifying);
        string[] keys;
        long[] revisions;
        await using (var provider = Build(services))
        {
            var db = provider.GetInterfaceDbRepository<ISecret>("memory");
            var saved = await db.SaveManyAsync([new Secret { Note = "one" }, new Secret { Note = "two", Score = 42 }]);
            keys = saved.Select(x => x.Envelope!.EnvelopeCacheKey).ToArray();
            var reread = await db.QueryFirstByStorageKeyAsync(keys[1]);
            Assert.AreEqual("two", reread!.Note);
            reread.Note = "unsaved";
            Assert.AreEqual("two", (await db.QueryFirstByStorageKeyAsync(keys[1]))!.Note);
            saved[0].Score = 0;
            saved[1].Note = null;
            var updated = await db.SaveManyAsync(saved);
            revisions = updated.Select(x => x.Envelope!.RevisionTimestampUtcMicroseconds).ToArray();
            await provider.GetRequiredKeyedService<IMemoryRepositoryControl<ISecret>>("memory").FlushAsync();
        }
        await using var next = Build(services);
        foreach (var name in new[] { "memory", "segment" })
        {
            var db = next.GetInterfaceDbRepository<ISecret>(name);
            var first = await db.QueryFirstByStorageKeyAsync(keys[0]);
            var second = await db.QueryFirstByStorageKeyAsync(keys[1]);
            Assert.AreEqual("one", first!.Note);
            Assert.AreEqual(0, first.Score);
            Assert.IsNull(second!.Note);
            Assert.AreEqual(42, second.Score);
            Assert.AreEqual(revisions[0], first.Envelope!.RevisionTimestampUtcMicroseconds);
            Assert.AreEqual(revisions[1], second.Envelope!.RevisionTimestampUtcMicroseconds);
        }
    }

    [TestMethod]
    public void DeliveryBatchingIsBoundedAndOptIn()
    {
        Assert.AreEqual(1, new MemoryRepositoryOptions().MaximumDeliveryBatchSize);
        foreach (var invalid in new[] { -1, 0, 1025 })
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Paired("unused", MemoryWriteMode.WriteBehind,
                deliveryBatchSize: invalid));
        Assert.ThrowsExactly<ArgumentException>(() => new ServiceCollection().AddMemoryRepository<IEntry>(
            "ram", new() { MaximumDeliveryBatchSize = 2 }));
    }

    [TestMethod]
    [DataRow(MemoryWriteMode.WriteThrough)]
    [DataRow(MemoryWriteMode.WriteBehind)]
    public async Task BoundedDeliveryPreservesIdentityIndexesNotificationsAndFileFallback(MemoryWriteMode mode)
    {
        using var scratch = new Scratch();
        var services = Paired(scratch.Root, mode, observeBacking: true, deliveryBatchSize: 2);
        var expected = new Dictionary<string, long>();
        await using (var provider = Build(services))
        {
            var db = Memory(provider);
            var seen = new ConcurrentQueue<int>();
            using var stored = provider.GetRequiredKeyedService<IEnvelopeRepository<IEntry>>("segment")
                .SubscribeToStored(e => { seen.Enqueue(e.ObjectInstance!.Amount); return default; });
            var values = await db.SaveManyAsync(Enumerable.Range(1, 5)
                .Select(i => new Entry { Code = $"item-{i}", Amount = i, Tags = ["first"] }));
            foreach (var value in values)
            {
                value.Code += "-edit";
                value.Amount += 5;
                value.Tags.Add("second");
            }
            var edits = await db.SaveManyAsync(values);
            foreach (var edit in edits) expected.Add(edit.Envelope!.EnvelopeCacheKey, edit.Envelope.RevisionTimestampUtcMicroseconds);
            await Control(provider).FlushAsync();
            CollectionAssert.AreEqual(Enumerable.Range(1, 10).ToArray(), seen.ToArray());
        }
        await using var reopened = Build(services);
        foreach (var name in new[] { "memory", "file", "segment" })
        {
            var store = reopened.GetInterfaceDbRepository<IEntry>(name);
            var all = await store.QueryManyAsync(_ => true).ToArrayAsync();
            Assert.HasCount(5, all);
            foreach (var row in all)
            {
                Assert.AreEqual(expected[row.Envelope!.EnvelopeCacheKey], row.Envelope.RevisionTimestampUtcMicroseconds);
                CollectionAssert.AreEqual(new[] { "first", "second" }, row.Tags);
            }
            Assert.IsNull(await store.SearchFirstAsync(x => x.Code == "item-3"));
            Assert.AreEqual(8, (await store.SearchFirstAsync(x => x.Code == "item-3-edit"))!.Amount);
        }
        var recovered = await Memory(reopened).QuerySingleAsync(x => x.Code == "item-3-edit");
        recovered.Amount++;
        await Memory(reopened).SaveAsync(recovered);
        await Control(reopened).FlushAsync();
        Assert.AreEqual(9, (await reopened.GetInterfaceDbRepository<IEntry>("segment").QuerySingleAsync(x => x.Code == "item-3-edit")).Amount);
    }

    [TestMethod]
    [DataRow(MemoryWriteMode.WriteBehind, 1, 3)]
    [DataRow(MemoryWriteMode.WriteBehind, 2, 2)]
    [DataRow(MemoryWriteMode.WriteThrough, 4, 0)]
    [DataRow(MemoryWriteMode.WriteThrough, 2, 2)]
    public async Task ConditionalFailureNeverPartiallyAppliesTheFailedWindow(MemoryWriteMode mode, int size, int confirmed)
    {
        using var scratch = new Scratch();
        await using var provider = Build(Paired(scratch.Root, mode, stores: ["segment"], deliveryBatchSize: size));
        var db = Memory(provider);
        var control = Control(provider);
        var rows = await db.SaveManyAsync(Enumerable.Range(1, 4).Select(i => new Entry { Code = $"r{i}", Amount = i }));
        await control.FlushAsync();
        var disk = provider.GetInterfaceDbRepository<IEntry>("segment");
        var outside = await disk.QuerySingleAsync(x => x.Code == "r4");
        outside.Amount = 99;
        await disk.SaveAsync(outside);
        foreach (var row in rows) row.Amount += 10;
        var error = await Assert.ThrowsExactlyAsync<MemoryPersistenceException>(async () =>
        {
            await db.SaveManyAsync(rows);
            Assert.AreEqual(MemoryWriteMode.WriteBehind, mode);
            await control.FlushAsync();
        });
        Assert.AreEqual(confirmed, error.CompletedChangesOnTarget);
        Assert.AreEqual(mode == MemoryWriteMode.WriteBehind, error.AcceptedInMemory);
        Assert.IsTrue(control.Status.IsFaulted);
        Assert.IsNull(control.SnapshotId);
        var actual = await disk.QueryManyAsync(_ => true).ToArrayAsync();
        var expected = Enumerable.Range(1, 4).Select(i => i == 4 ? 99 : i <= confirmed ? i + 10 : i);
        CollectionAssert.AreEqual(expected.ToArray(), actual.OrderBy(x => x.Code).Select(x => x.Amount).ToArray());
    }

    [TestMethod]
    public async Task FlushOnlyWaitsForItsOwnTailAndSupportsMultipleWaiters()
    {
        using var scratch = new Scratch();
        await using var provider = Build(Paired(scratch.Root, MemoryWriteMode.WriteBehind, stores: ["segment"],
            observeBacking: true, deliveryBatchSize: 8));
        var db = Memory(provider);
        var release = new TaskCompletionSource[2];
        var started = new TaskCompletionSource[2];
        for (int i = 0; i < 2; i++)
        {
            started[i] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            release[i] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        using var held = provider.GetRequiredKeyedService<IEnvelopeRepository<IEntry>>("segment").SubscribeToStored(async e =>
        {
            var index = e.ObjectInstance!.Amount;
            started[index].TrySetResult();
            await release[index].Task.WaitAsync(Deadline + Deadline);
        });
        try
        {
            var control = Control(provider);
            var item = await db.SaveAsync(new Entry());
            await started[0].Task.WaitAsync(Deadline);
            var one = control.FlushAsync().AsTask();
            var same = control.FlushAsync().AsTask();
            item.Amount = 1;
            await db.SaveAsync(item);
            var two = control.FlushAsync().AsTask();
            Assert.IsFalse(one.IsCompleted);
            release[0].TrySetResult();
            await started[1].Task.WaitAsync(Deadline);
            await Task.WhenAll(one, same).WaitAsync(Deadline);
            Assert.IsFalse(two.IsCompleted);
            release[1].TrySetResult();
            await two.WaitAsync(Deadline);
            Assert.AreEqual(0, control.Status.PendingChanges);
            await control.FlushAsync().AsTask().WaitAsync(Deadline);
        }
        finally
        {
            foreach (var source in release) source.TrySetResult();
        }
    }
}
