// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class MemoryRepositoryTests
{
    [StorageScope(VersionTag = "1.0.0")]
    public interface IFlat : IStoredContract<IFlat>
    {
        [SearchIndex(SearchIndexMode.Exact)] string Label { get; set; }
        int? Number { get; set; }
    }

    public sealed class Flat : IFlat
    {
        public string Label { get; set; } = "";
        public int? Number { get; set; }
        public IObjectEnvelope<IFlat>? Envelope { get; private set; }
    }

    [StorageCached]
    public sealed class CachedFlat : IFlat
    {
        public string Label { get; set; } = "";
        public int? Number { get; set; }
        public IObjectEnvelope<IFlat>? Envelope { get; private set; }
    }

    public sealed class CallbackFlat : IFlat, MessagePack.IMessagePackSerializationCallbackReceiver
    {
        public string Label { get; set; } = "";
        public int? Number { get; set; }
        public IObjectEnvelope<IFlat>? Envelope { get; private set; }
        public void OnBeforeSerialize() { }
        public void OnAfterDeserialize() { }
    }

    public sealed class FlatWithPrivateList : IFlat
    {
        private readonly List<int> _history = [];
        public string Label { get; set; } = "";
        public int? Number { get; set; }
        public IObjectEnvelope<IFlat>? Envelope { get; private set; }
        public void Add(int value) => _history.Add(value);
        public int Count() => _history.Count;
    }

    private static ServiceProvider FlatStore(StorageObjectCacheMode mode, bool reuse = true)
    {
        var services = new ServiceCollection();
        services.AddMemoryRepository<IFlat>("flat", new() { ReuseScalarSnapshots = reuse },
            Notifying with { ObjectCacheMode = mode });
        return Build(services);
    }

    [TestMethod]
    [DataRow(StorageObjectCacheMode.StrongObject)]
    [DataRow(StorageObjectCacheMode.WeakObject)]
    public async Task ScalarCopiesUseSeparateObjectsAndEnvelopesAndRespectNewRevisions(StorageObjectCacheMode mode)
    {
        await using var provider = FlatStore(mode);
        var db = provider.GetInterfaceDbRepository<IFlat>("flat");
        string label = Guid.NewGuid().ToString("N");
        var inserted = await db.SaveAsync(new Flat { Label = label, Number = 22 });
        var key = inserted.Envelope!.EnvelopeCacheKey;
        var first = (await db.QueryFirstByStorageKeyAsync(key))!;
        var next = (await db.QueryFirstByStorageKeyAsync(key))!;
        Assert.AreSame(first.Label, next.Label, "Immutable data should be shared across these cache hits.");
        Assert.AreNotSame(inserted.Label, next.Label, "The template must come from the encoded snapshot.");
        Assert.AreNotSame(first, next);
        Assert.AreNotSame(first.Envelope, next.Envelope);
        Assert.AreSame(first, first.Envelope!.ObjectInstance);
        Assert.AreSame(next, next.Envelope!.ObjectInstance);
        Assert.AreEqual(inserted.Envelope.RevisionTimestampUtcMicroseconds, next.Envelope.RevisionTimestampUtcMicroseconds);
        Assert.AreEqual(inserted.Envelope.Location, next.Envelope.Location);
        Assert.AreEqual(inserted.Envelope.VersionTag, next.Envelope.VersionTag);
        first.Label = "draft";
        first.Envelope.EncryptedFields["bogus"] = new() { Ciphertext = [9] };
        first.Envelope.ExtensionMetadata = [7];
        first.Envelope.Location = "foreign";
        next.Number = null;
        next.Envelope.EncryptedFields["other"] = new();
        var current = (await db.SearchFirstAsync(value => value.Label == label))!;
        Assert.AreEqual(22, current.Number);
        Assert.IsEmpty(current.Envelope!.EncryptedFields);
        Assert.IsNull(current.Envelope.ExtensionMetadata);
        Assert.AreSame(current, current.Envelope.ObjectInstance);
        Assert.IsNull(await db.SearchFirstAsync(value => value.Label == "draft"));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await db.SaveAsync(first));
        current.Number = null;
        current.Label = "committed";
        var updated = await db.SaveAsync(current);
        Assert.IsGreaterThan(inserted.Envelope.RevisionTimestampUtcMicroseconds, updated.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.IsNull(await db.SearchFirstAsync(value => value.Label == label));
        Assert.IsNull((await db.QueryFirstByStorageKeyAsync(key))!.Number);
        Assert.AreEqual("committed", (await db.QueryFirstByStorageKeyAsync(key))!.Label);
        var stale = await Assert.ThrowsExactlyAsync<WriteConflictException<IFlat>>(async () => await db.SaveAsync(inserted));
        var actual = (await stale.ReadCurrentAsync())!;
        Assert.AreEqual("committed", actual.Label);
        actual.Label = "draft";
        Assert.AreEqual("committed", (await stale.ReadCurrentAsync())!.Label);
        var staleDelete = await Assert.ThrowsExactlyAsync<WriteConflictException<IFlat>>(async () => await db.DeleteAsync(inserted));
        Assert.AreEqual("committed", (await staleDelete.ReadCurrentAsync())!.Label);
        Assert.IsTrue(await db.DeleteAsync(updated));
        Assert.IsNull(await stale.ReadCurrentAsync());
        Assert.IsNull(await db.QueryFirstByStorageKeyAsync(key));
        GC.KeepAlive(first);
    }

    [TestMethod]
    [DataRow(StorageObjectCacheMode.StrongObject, false)]
    [DataRow(StorageObjectCacheMode.WeakObject, false)]
    [DataRow(StorageObjectCacheMode.MetadataOnly, true)]
    public async Task ScalarReuseRequiresBothExplicitOptInAndAnObjectCache(StorageObjectCacheMode mode, bool enabled)
    {
        Assert.IsFalse(new MemoryRepositoryOptions().ReuseScalarSnapshots);
        await using var provider = FlatStore(mode, enabled);
        var db = provider.GetInterfaceDbRepository<IFlat>("flat");
        var saved = await db.SaveAsync(new Flat { Label = Guid.NewGuid().ToString("N") });
        string key = saved.Envelope!.EnvelopeCacheKey;
        var a = await db.QueryFirstByStorageKeyAsync(key);
        var b = await db.QueryFirstByStorageKeyAsync(key);
        Assert.AreEqual(a!.Label, b!.Label);
        Assert.AreNotSame(a.Label, b.Label);
    }

    [TestMethod]
    public async Task ScalarCopiesNeverSharePrivateReferencesOrNestedCollections()
    {
        await using var provider = FlatStore(StorageObjectCacheMode.StrongObject);
        var db = provider.GetInterfaceDbRepository<IFlat>("flat");
        var saved = await db.SaveAsync(new FlatWithPrivateList { Label = "complex" });
        var key = saved.Envelope!.EnvelopeCacheKey;
        var a = (FlatWithPrivateList)(await db.QueryFirstByStorageKeyAsync(key))!;
        a.Add(1);
        Assert.AreEqual(0, ((FlatWithPrivateList)(await db.QueryFirstByStorageKeyAsync(key))!).Count());

        var services = new ServiceCollection();
        services.AddMemoryRepository<IEntry>("memory", new() { ReuseScalarSnapshots = true },
            Notifying with { ObjectCacheMode = StorageObjectCacheMode.StrongObject }, new Identity(StorageObjectCardinality.Single));
        await using var nested = Build(services);
        var repo = Memory(nested);
        await repo.SaveAsync(new Entry { Code = "nested", Tags = ["stored"] });
        (await repo.QueryFirstByStorageKeyAsync("nested"))!.Tags.Add("draft");
        (await repo.QueryFirstByStorageKeyAsync("nested"))!.Tags.Clear();
        Assert.AreEqual("stored", (await repo.QueryFirstByStorageKeyAsync("nested"))!.Tags.Single());
    }

    [TestMethod]
    public async Task ScalarReuseRespectsTheIndividualCacheAttributeAndSerializationCallbacks()
    {
        await using var provider = FlatStore(StorageObjectCacheMode.MetadataOnly);
        var db = provider.GetInterfaceDbRepository<IFlat>("flat");
        var cached = await db.SaveAsync(new CachedFlat { Label = Guid.NewGuid().ToString("N") });
        var ordinary = await db.SaveAsync(new Flat { Label = Guid.NewGuid().ToString("N") });
        var first = await db.QueryFirstByStorageKeyAsync(cached.Envelope!.EnvelopeCacheKey);
        var second = await db.QueryFirstByStorageKeyAsync(cached.Envelope.EnvelopeCacheKey);
        Assert.AreSame(first!.Label, second!.Label);
        Assert.AreNotSame(first, second);
        var a = await db.QueryFirstByStorageKeyAsync(ordinary.Envelope!.EnvelopeCacheKey);
        var b = await db.QueryFirstByStorageKeyAsync(ordinary.Envelope.EnvelopeCacheKey);
        Assert.AreNotSame(a!.Label, b!.Label);

        await using var strong = FlatStore(StorageObjectCacheMode.StrongObject);
        var withCallbacks = strong.GetInterfaceDbRepository<IFlat>("flat");
        var saved = await withCallbacks.SaveAsync(new CallbackFlat { Label = Guid.NewGuid().ToString("N") });
        var original = await withCallbacks.QueryFirstByStorageKeyAsync(saved.Envelope!.EnvelopeCacheKey);
        var repeat = await withCallbacks.QueryFirstByStorageKeyAsync(saved.Envelope.EnvelopeCacheKey);
        Assert.AreEqual(original!.Label, repeat!.Label);
        Assert.AreNotSame(original.Label, repeat.Label);
    }

    [TestMethod]
    public async Task ScalarNotificationsDeliverUnsharedValuesEvenAfterTheKeyIsWarm()
    {
        await using var provider = FlatStore(StorageObjectCacheMode.StrongObject);
        var db = provider.GetInterfaceDbRepository<IFlat>("flat");
        int count = 0;
        using var subscription = ((IRepositoryNotifications<IFlat>)db).SubscribeChanged(value =>
        {
            value.Entity.Label = "subscriber draft";
            value.Entity.Envelope!.ExtensionMetadata = [11];
            Interlocked.Increment(ref count);
            return default;
        }, _ => true);
        await subscription.Ready;
        var saved = await db.SaveAsync(new Flat { Label = "v1" });
        var key = saved.Envelope!.EnvelopeCacheKey;
        var edit = (await db.QueryFirstByStorageKeyAsync(key))!;
        edit.Label = "v2";
        await db.SaveAsync(edit);
        var beforeDelivery = (await db.QueryFirstByStorageKeyAsync(key))!;
        await subscription.WaitForIdleAsync();
        Assert.AreEqual(1, count);
        Assert.AreEqual("v2", beforeDelivery.Label);
        var after = (await db.QueryFirstByStorageKeyAsync(key))!;
        Assert.AreEqual("v2", after.Label);
        Assert.IsNull(after.Envelope!.ExtensionMetadata);
        Assert.AreNotSame(beforeDelivery, after);
    }

    private sealed class RejectEdits : IWriteConflictStrategy<IFlat>
    {
        internal int Calls;
        public async ValueTask<EnvelopeWriteDecision<IFlat>> DecideAsync(EnvelopeWriteConflict<IFlat> context,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            if (context.IsInsert) return new(true);
            var previous = await context.ReadCurrentAsync(cancellationToken);
            Assert.AreEqual("original", previous!.Label);
            previous.Label = "discard";
            return new EnvelopeWriteRejected<IFlat>(context.IsDelete ? "delete" : "update");
        }
    }

    [TestMethod]
    public async Task KeyedLookupPreservesCustomDecisionsAndRejectsOtherStores()
    {
        var services = new ServiceCollection();
        var rules = new RejectEdits();
        services.AddKeyedSingleton<IWriteConflictStrategy<IFlat>>("flat", rules);
        services.AddMemoryRepository<IFlat>("flat", new() { ReuseScalarSnapshots = true },
            Notifying with { ObjectCacheMode = StorageObjectCacheMode.StrongObject });
        await using var provider = Build(services);
        var db = provider.GetInterfaceDbRepository<IFlat>("flat");
        var saved = await db.SaveAsync(new Flat { Label = "original" });
        string key = saved.Envelope!.EnvelopeCacheKey;
        var edit = (await db.QueryFirstByStorageKeyAsync(key))!;
        edit.Label = "updated";
        var failure = await Assert.ThrowsExactlyAsync<WriteConflictException<IFlat>>(async () => await db.SaveAsync(edit));
        Assert.AreEqual("update", failure.Reason);
        Assert.AreEqual("original", (await failure.ReadCurrentAsync())!.Label);
        var delete = await Assert.ThrowsExactlyAsync<WriteConflictException<IFlat>>(async () => await db.DeleteAsync(edit));
        Assert.AreEqual("delete", delete.Reason);
        Assert.AreEqual(3, rules.Calls);
        Assert.AreEqual("original", (await db.QueryFirstByStorageKeyAsync(key))!.Label);

        await using var second = FlatStore(StorageObjectCacheMode.StrongObject);
        var other = second.GetInterfaceDbRepository<IFlat>("flat");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await other.SaveAsync(edit));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await other.DeleteAsync(edit));
        edit.Envelope!.Location += "x";
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await db.SaveAsync(edit));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await db.DeleteAsync(edit));
        Assert.AreEqual(3, rules.Calls);
    }

    [TestMethod]
    public async Task ConcurrentScalarReadersNeverShareDraftsOrMutableEnvelopeState()
    {
        await using var provider = FlatStore(StorageObjectCacheMode.StrongObject);
        var db = provider.GetInterfaceDbRepository<IFlat>("flat");
        var saved = await db.SaveAsync(new Flat { Label = "saved", Number = 17 });
        var key = saved.Envelope!.EnvelopeCacheKey;
        await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(async () =>
        {
            for (var i = 0; i < 48; i++)
            {
                var hit = (await db.QueryFirstByStorageKeyAsync(key))!;
                Assert.AreEqual("saved", hit.Label);
                Assert.AreEqual(17, hit.Number);
                Assert.AreSame(hit, hit.Envelope!.ObjectInstance);
                Assert.IsEmpty(hit.Envelope.EncryptedFields);
                Assert.IsNull(hit.Envelope.ExtensionMetadata);
                Assert.IsNull(hit.Envelope.ObjectInstanceWeakReference);
                hit.Envelope.EncryptedFields["draft"] = new();
                hit.Envelope.ExtensionMetadata = [5];
                hit.Envelope.ObjectInstanceWeakReference = new(hit);
                hit.Number = worker;
                hit.Label = "draft";
            }
        })));
        Assert.AreEqual(17, (await db.QueryFirstByStorageKeyAsync(key))!.Number);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await db.QueryFirstByStorageKeyAsync(key, cancel.Token));
    }

    [TestMethod]
    [DataRow(StorageObjectCacheMode.StrongObject)]
    [DataRow(StorageObjectCacheMode.WeakObject)]
    public async Task ScalarCacheIsolatesExtensionBytesAcrossConditionalAcknowledgements(StorageObjectCacheMode mode)
    {
        await using var provider = FlatStore(mode);
        var db = provider.GetRequiredKeyedService<IEnvelopeMetadataRepository<IFlat>>("flat");
        byte[] original = [1, 2, 3];
        var saved = await db.SaveWithExtensionMetadataAsync(new Flat { Label = "original" }, null, original);
        string key = saved.Envelope!.EnvelopeCacheKey;
        var revision = saved.Envelope.RevisionTimestampUtcMicroseconds;
        original[0] = 4;
        var first = (await db.QueryFirstByStorageKeyAsync(key))!;
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, first.Envelope!.ExtensionMetadata);
        first.Envelope.ExtensionMetadata![0] = 7;
        var second = (await db.QueryFirstByStorageKeyAsync(key))!;
        Assert.AreSame(first.Label, second.Label);
        Assert.AreNotSame(first.Envelope.ExtensionMetadata, second.Envelope!.ExtensionMetadata);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, second.Envelope.ExtensionMetadata);
        second.Envelope.ExtensionMetadata![0] = 9;
        var condition = new EnvelopeWriteCondition(revision, EnvelopeRevisionAction.MetadataOnly,
            ExpectedExtensionMetadata: [1, 2, 3]);
        var ack = await db.SaveWithExtensionMetadataAsync(new Flat { Label = "ignored" }, key, [6, 7], condition);
        Assert.AreEqual(revision, ack.Envelope!.RevisionTimestampUtcMicroseconds);
        await Assert.ThrowsExactlyAsync<WriteConflictException<IFlat>>(async () =>
            await db.SaveWithExtensionMetadataAsync(new Flat(), key, [9], condition));
        var afterAck = (await db.QueryFirstByStorageKeyAsync(key))!;
        Assert.AreEqual("original", afterAck.Label);
        CollectionAssert.AreEqual(new byte[] { 6, 7 }, afterAck.Envelope!.ExtensionMetadata);
        afterAck.Envelope.ExtensionMetadata![0] = 0;
        CollectionAssert.AreEqual(new byte[] { 6, 7 }, (await db.QueryFirstByStorageKeyAsync(key))!.Envelope!.ExtensionMetadata);
        GC.KeepAlive(first);
    }

    private sealed class CountingCodec : IRevisionObjectSerializer<IFlat>
    {
        private readonly BinaryObjectSerializer<IFlat> _binary = new();
        internal int Decodes;
        public byte[] Serialize(IObjectEnvelope<IFlat> source) => _binary.Serialize(source);
        public IObjectEnvelope<IFlat> Deserialize(byte[] data)
        {
            Interlocked.Increment(ref Decodes);
            return _binary.Deserialize(data);
        }
        public long ReadRevision(ReadOnlyMemory<byte> payload) => _binary.ReadRevision(payload);
        public ValueTask<long> ReadRevisionAsync(Stream source, CancellationToken cancellationToken = default)
            => _binary.ReadRevisionAsync(source, cancellationToken);
    }

    [TestMethod]
    public async Task ScalarOptionDoesNotBypassCustomDecodersOrEncryption()
    {
        var services = new ServiceCollection();
        var codec = new CountingCodec();
        services.AddKeyedSingleton<IObjectSerializer<IFlat>>("custom", codec);
        var options = new MemoryRepositoryOptions { ReuseScalarSnapshots = true };
        var policy = Notifying with { ObjectCacheMode = StorageObjectCacheMode.StrongObject };
        services.AddMemoryRepository<IFlat>("custom", options, policy);
        services.AddInterfaceDbAesGcmEncryption("protected", new Key());
        services.AddMemoryRepository<IFlat>("protected", options, policy);
        services.AddInterfaceDbAesGcmEncryption("fields", new Key());
        services.AddMemoryRepository<ISecret>("fields", options, policy);
        await using var provider = Build(services);
        foreach (var name in new[] { "custom", "protected" })
        {
            var db = provider.GetInterfaceDbRepository<IFlat>(name);
            var saved = await db.SaveAsync(new Flat { Label = Guid.NewGuid().ToString("N") });
            var a = await db.QueryFirstByStorageKeyAsync(saved.Envelope!.EnvelopeCacheKey);
            int calls = codec.Decodes;
            var b = await db.QueryFirstByStorageKeyAsync(saved.Envelope.EnvelopeCacheKey);
            if (name == "custom") Assert.IsGreaterThan(calls, codec.Decodes);
            Assert.AreEqual(a!.Label, b!.Label);
            Assert.AreNotSame(a.Label, b.Label);
        }
        var secrets = provider.GetInterfaceDbRepository<ISecret>("fields");
        var secret = await secrets.SaveAsync(new Secret { Score = 42, Note = "kept" });
        var key = secret.Envelope!.EnvelopeCacheKey;
        var edit = (await secrets.QueryFirstByStorageKeyAsync(key))!;
        edit.Note = "unsaved";
        edit.Envelope!.EncryptedFields.Clear();
        var fresh = (await secrets.QueryFirstByStorageKeyAsync(key))!;
        Assert.AreEqual("kept", fresh.Note);
        Assert.AreEqual(42, fresh.Score);
        Assert.IsTrue(fresh.Envelope!.EncryptedFields.ContainsKey("Score"));
    }
}
