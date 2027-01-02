// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Repositories.Envelopes;
using Microsoft.Extensions.DependencyInjection;
using static InterfaceDB.Development.Tests.Repositories.RepositoryNotificationTests;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class MemoryRepositoryTests
{
    [TestMethod]
    [DataRow(MemoryWriteMode.MemoryOnly)]
    [DataRow(MemoryWriteMode.WriteThrough)]
    [DataRow(MemoryWriteMode.WriteBehind)]
    public async Task SkipUnchanged_ComparesMutableContentsBeforeMemoryDelivery(MemoryWriteMode mode)
    {
        using var root = new Scratch();
        var services = mode == MemoryWriteMode.MemoryOnly
            ? new ServiceCollection().AddMemoryRepository<IEntry>("memory", storagePolicy: Notifying)
            : Paired(root.Root, mode);
        await using var provider = Build(services);
        var repo = Memory(provider);
        await repo.InitializeAsync();
        var saved = await repo.SaveManyAsync([new Entry { Code = "A", Tags = ["first"] }, new Entry { Code = "B" }]);
        var first = saved[0].Envelope!.RevisionTimestampUtcMicroseconds;
        var second = saved[1].Envelope!.RevisionTimestampUtcMicroseconds;
        var control = Control(provider);
        await control.FlushAsync();
        saved[0].Tags = ["first"];
        saved[1].Amount++;
        saved[1].Amount--;
        var same = await repo.SaveManyAsync(saved);
        Assert.IsTrue(same.All(e => EnvelopeWriteOutcome.IsNoChange(e.Envelope)));
        Assert.AreEqual(first, same[0].Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.AreEqual(second, same[1].Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.AreEqual(0, control.Status.PendingChanges);
        var stale = await repo.SearchFirstAsync(x => x.Code == "A");
        same[0].Tags.Add("second");
        var edited = await repo.SaveManyAsync(same);
        Assert.IsTrue(edited[0].Envelope!.RevisionTimestampUtcMicroseconds > first);
        Assert.AreEqual(second, edited[1].Envelope!.RevisionTimestampUtcMicroseconds);
        stale!.Tags.Add("second");
        await Assert.ThrowsExactlyAsync<WriteConflictException<IEntry>>(() => repo.SaveAsync(stale).AsTask());
        await control.FlushAsync();
        string[] targets = mode == MemoryWriteMode.MemoryOnly ? ["memory"] : ["memory", "file", "segment"];
        foreach (var name in targets)
        {
            var target = provider.GetInterfaceDbRepository<IEntry>(name);
            var one = (await target.SearchFirstAsync(e => e.Code == "A"))!;
            var two = (await target.SearchFirstAsync(e => e.Code == "B"))!;
            Assert.AreEqual(edited[0].Envelope!.RevisionTimestampUtcMicroseconds, one.Envelope!.RevisionTimestampUtcMicroseconds);
            CollectionAssert.AreEqual(new[] { "first", "second" }, one.Tags);
            Assert.AreEqual(second, two.Envelope!.RevisionTimestampUtcMicroseconds);
        }
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task SkipUnchanged_EqualCollectionsKeepRevisionAndExplicitConditionsStillCommit(bool segment, bool buffered)
    {
        using var root = new Scratch();
        var policy = Notifying with
        {
            UseSingleWriteBuffer = buffered, UsePersistentSearchIndexCatalog = false, DurabilityMode = StorageDurabilityMode.Durable
        };
        var config = new Config(root.Root, segment ? ContractRepositoryType.SegmentCore : ContractRepositoryType.FileSystem, policy);
        var services = new ServiceCollection();
        if (segment) services.AddSegmentCoreRepository(config);
        else services.AddFileRepository(config);
        await using var provider = Build(services);
        var db = provider.GetRequiredService<IRepository<IRecord>>();
        await db.InitializeAsync();
        var first = await db.SaveAsync(new Record { Id = "one", Names = ["a"], Bytes = [4, 5] });
        long revision = first.Envelope!.RevisionTimestampUtcMicroseconds;
        var stale = await db.SearchFirstAsync(x => x.Id == "one");
        first.Names = ["a"];
        first.Bytes[1] = 6;
        first.Bytes[1] = 5;
        var equal = await db.SaveAsync(first);
        Assert.IsTrue(EnvelopeWriteOutcome.IsNoChange(equal.Envelope));
        Assert.AreEqual(revision, equal.Envelope!.RevisionTimestampUtcMicroseconds);
        equal.Bytes[1] = 6;
        var bytes = await db.SaveAsync(equal);
        Assert.IsTrue(bytes.Envelope!.RevisionTimestampUtcMicroseconds > revision);
        revision = bytes.Envelope.RevisionTimestampUtcMicroseconds;
        bytes.Names.Add("b");
        var names = await db.SaveAsync(bytes);
        Assert.IsTrue(names.Envelope!.RevisionTimestampUtcMicroseconds > revision);
        revision = names.Envelope.RevisionTimestampUtcMicroseconds;
        stale!.Bytes[1] = 6;
        stale.Names.Add("b");
        await Assert.ThrowsExactlyAsync<WriteConflictException<IRecord>>(() => db.SaveAsync(stale).AsTask());
        var command = (IEnvelopeMetadataRepository<IRecord>)db;
        var explicitSave = await command.SaveWithExtensionMetadataAsync(
            new Record { Id = "one", Names = ["a", "b"], Bytes = [4, 6] }, names.Envelope.EnvelopeCacheKey,
            null, new EnvelopeWriteCondition(revision));
        Assert.IsTrue(explicitSave.Envelope!.RevisionTimestampUtcMicroseconds > revision);
        Assert.IsFalse(explicitSave.IsChanged);
        explicitSave.Names.Add("cancel");
        var refreshed = await explicitSave.RejectChangesAsync();
        Assert.AreEqual(2, refreshed.Names.Count);
        refreshed.Bytes[0]++;
        Assert.IsTrue(refreshed.IsChanged);
        var persisted = await refreshed.PersistChangesAsync();
        Assert.IsTrue(persisted.WasStored, persisted.Exception?.ToString());
        Assert.IsFalse(persisted.Entity.IsChanged);
    }
}
