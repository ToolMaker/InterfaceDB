using InterfaceDB.Contracts;
using InterfaceDB.Development.Experiments.BlockStorage.Comparison;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

public sealed partial class BlockRepositoryTests
{
    [TestMethod]
    [DataRow(false, StorageObjectCacheMode.MetadataOnly, false)]
    [DataRow(true, StorageObjectCacheMode.MetadataOnly, true)]
    [DataRow(false, StorageObjectCacheMode.StrongObject, true)]
    [DataRow(true, StorageObjectCacheMode.WeakObject, false)]
    public async Task SkipUnchanged_OnlyChangesFlushAndPublish(bool tree, StorageObjectCacheMode cache, bool capture)
    {
        using var root = new ScratchDirectory();
        using var files = new SharedFlushTests.ControlledFlush();
        var policy = Policy(cache) with { CaptureSerializedIndexValues = capture };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        long Revision(IComparisonItem i) => i.Envelope!.RevisionTimestampUtcMicroseconds;
        long[] expected;
        await using (var provider = Build(tree, root.Path, policy, fileSystem: files))
        {
            var db = provider.GetRequiredService<IRepository<IComparisonItem>>();
            await db.InitializeAsync(token);
            var notices = provider.GetRequiredService<IRepositoryNotifications<IComparisonItem>>();
            var events = new List<RepositoryChange<IComparisonItem>>();
            using var subscription = notices.SubscribeChanged(e => { events.Add(e); return default; },
                x => true, receiveOwnWrites: true);
            await subscription.Ready.WaitAsync(token);
            var batch = (await db.SaveManyAsync(Enumerable.Range(1, 5).Select(ComparisonItem.Create), token)).ToArray();
            var initial = batch.Select(Revision).ToArray();
            var stale = await db.SearchFirstAsync(x => x.Score == 2, token);
            files.Release.Set();
            files.Arm();
            batch[0].Data = batch[0].Data.ToArray();
            batch[1].Score++;
            batch[1].Score--;
            batch[2].Name = new string(batch[2].Name.ToCharArray());
            var unchanged = await db.SaveManyAsync(batch, token);
            CollectionAssert.AreEqual(initial, unchanged.Select(Revision).ToArray());
            Assert.IsTrue(unchanged.All(x => EnvelopeWriteOutcome.IsNoChange(x.Envelope)));
            Assert.AreEqual(0, files.Calls);
            var same = await db.SaveAsync(unchanged[0], token);
            Assert.AreEqual(initial[0], Revision(same));
            Assert.AreEqual(0, files.Calls);
            await subscription.WaitForIdleAsync(token);
            Assert.AreEqual(0, events.Count);
            batch[1].Score = 102;
            batch[3].Data[0] = 253;
            var saved = await db.SaveManyAsync(batch, token);
            Assert.AreEqual(1, files.Calls);
            CollectionAssert.AreEqual(batch.Select(x => x.Id).ToArray(), saved.Select(x => x.Id).ToArray());
            for (int i = 0; i < batch.Length; i++)
                Assert.AreEqual(i is 1 or 3, Revision(saved[i]) > initial[i]);
            await subscription.WaitForIdleAsync(token);
            CollectionAssert.AreEquivalent(new[] { "Score", "Data" }, events.SelectMany(e => e.ChangedProperties).ToArray());
            Assert.IsNull(await db.SearchFirstAsync(x => x.Score == 2, token));
            Assert.AreEqual(saved[1].Id, (await db.SearchFirstAsync(x => x.Score == 102, token))!.Id);
            stale!.Score = 102; // Equal contents never defeat a stale revision.
            var rollback = await db.SearchFirstAsync(x => x.Score == 1, token);
            rollback!.Score = 301;
            await Assert.ThrowsAsync<WriteConflictException<IComparisonItem>>(() =>
                db.SaveManyAsync([saved[2], rollback, stale], token).AsTask());
            Assert.IsNull(await db.SearchFirstAsync(x => x.Score == 301, token));
            Assert.AreEqual(1, files.Calls);
            await Assert.ThrowsAsync<ArgumentException>(() => db.SaveManyAsync([same, same], token).AsTask());
            Assert.AreEqual(1, files.Calls);
            var metadata = saved[4];
            metadata.Envelope!.ExtensionMetadata = [5];
            var updated = await db.SaveAsync(metadata, token);
            Assert.IsTrue(Revision(updated) > initial[4]);
            Assert.AreEqual(2, files.Calls);
            var sameMetadata = await db.SaveAsync(updated, token);
            Assert.AreEqual(Revision(updated), Revision(sameMetadata));
            Assert.AreEqual(2, files.Calls);
            expected = saved.Select(Revision).ToArray();
            expected[4] = Revision(updated);
            await using var queue = new RepositoryWriteQueue<IComparisonItem>(db, new ScalarWriteSnapshotter<IComparisonItem>(), new());
            Assert.IsTrue(queue.TrySubmit(sameMetadata, out var pending));
            Assert.AreEqual(expected[4], Revision(await pending.WaitAsync(token)));
            await queue.DrainAsync(token);
            Assert.AreEqual(1L, queue.Status.Succeeded);
            Assert.AreEqual(1L, queue.Status.Unchanged);
            Assert.AreEqual(2, files.Calls);
            sameMetadata.Envelope!.EncryptedFields["protected"] = new() { Ciphertext = [9] };
            Assert.Throws<NotSupportedException>(() => queue.TrySubmit(sameMetadata, out _));
            Assert.AreEqual(1L, queue.Status.Succeeded);
            sameMetadata.Envelope.EncryptedFields.Clear();
            sameMetadata.Name += "-updated";
            Assert.IsTrue(queue.TrySubmit(sameMetadata, out var edit));
            var committed = await edit.WaitAsync(token);
            await queue.DrainAsync(token);
            Assert.IsTrue(Revision(committed) > expected[4]);
            expected[4] = Revision(committed);
            Assert.AreEqual(2L, queue.Status.Succeeded);
            Assert.AreEqual(1L, queue.Status.Unchanged);
            Assert.AreEqual(3, files.Calls);
        }
        await using var reopened = Build(tree, root.Path, policy);
        var repo = reopened.GetRequiredService<IRepository<IComparisonItem>>();
        await repo.InitializeAsync(token);
        var records = new List<IComparisonItem>();
        await foreach (var row in repo.QueryManyAsync(_ => true, token)) records.Add(row);
        var ordered = records.OrderBy(x => x.Id).ToArray();
        CollectionAssert.AreEqual(expected, ordered.Select(Revision).ToArray());
        Assert.AreEqual(102, ordered[1].Score);
        Assert.AreEqual((byte)253, ordered[3].Data[0]);
        CollectionAssert.AreEqual(new byte[] { 5 }, ordered[4].Envelope!.ExtensionMetadata);
        Assert.AreEqual(expected[1], Revision(await repo.SaveAsync(ordered[1], token)));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task SkipUnchanged_ExplicitTouchAndEncryptedWritesKeepOrdinarySemantics(bool skip, bool encrypted)
    {
        using var root = new ScratchDirectory();
        var policy = Policy() with { SkipUnchangedSaves = skip };
        await using var provider = Build(false, root.Path, policy, encrypted: encrypted);
        var db = provider.GetRequiredService<IRepository<IComparisonItem>>();
        var item = await db.SaveAsync(ComparisonItem.Create(1));
        long initial = item.Envelope!.RevisionTimestampUtcMicroseconds;
        var saved = await db.SaveAsync(item);
        Assert.IsTrue(saved.Envelope!.RevisionTimestampUtcMicroseconds > initial);
        Assert.IsFalse(EnvelopeWriteOutcome.IsNoChange(saved.Envelope));
    }
}
