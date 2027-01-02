// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using Microsoft.Extensions.DependencyInjection;
using static InterfaceDB.Development.Tests.Repositories.MemoryRepositoryTests;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class CommittedScalarCacheTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "idb-scalar-cache-" + Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed record Config<T>(string DataRoot, ContractRepositoryType RepositoryType, StoragePolicy StoragePolicy,
        string EnvelopeDICacheKey = "flat") : IDbContractConfigDto<T> where T : class, IStoredContract<T>
    {
        public string ContractName => "scalar";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? ActiveVersion => "1.0.0";
    }

    private ServiceProvider Open(bool segment, bool reuse = true, StorageObjectCacheMode mode = StorageObjectCacheMode.StrongObject,
        IRevisionObjectSerializer<IFlat>? serializer = null, int budget = 1024 * 1024)
    {
        var policy = StoragePolicy.Default with
        {
            ObjectCacheMode = mode, ScalarSnapshotBudgetBytes = reuse ? budget : 0,
            WatchStorageChanges = false, RaiseNotifications = false
        };
        var config = new Config<IFlat>(_root, segment ? ContractRepositoryType.SegmentCore : ContractRepositoryType.FileSystem, policy);
        var services = new ServiceCollection();
        if (serializer is not null) services.AddKeyedSingleton<IObjectSerializer<IFlat>>(config.EnvelopeDICacheKey, serializer);
        if (segment) services.AddSegmentCoreRepository(config);
        else services.AddFileRepository(config);
        return services.BuildServiceProvider();
    }

    private sealed class Counter(bool allow = true) : IRevisionObjectSerializer<IFlat>, IScalarSnapshotPolicy,
        IParallelEnvelopeDecoder
    {
        private readonly BinaryObjectSerializer<IFlat> _inner = new();
        internal int Decodes;
        public bool SupportsParallelReads => true;
        public bool CanCopyScalars(Type implementation) => allow && ((IScalarSnapshotPolicy)_inner).CanCopyScalars(implementation);
        public byte[] Serialize(IObjectEnvelope<IFlat> envelope) => _inner.Serialize(envelope);
        public IObjectEnvelope<IFlat> Deserialize(byte[] payload)
        {
            Interlocked.Increment(ref Decodes);
            return _inner.Deserialize(payload);
        }
        public long ReadRevision(ReadOnlyMemory<byte> payload) => _inner.ReadRevision(payload);
        public ValueTask<long> ReadRevisionAsync(Stream source, CancellationToken cancellationToken = default) =>
            _inner.ReadRevisionAsync(source, cancellationToken);
    }

    private sealed class Key : IKeyProvider
    {
        private readonly byte[] _key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        public ReadOnlyMemory<byte> GetCurrentKey() => _key;
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TemplateEligibilityAndBudgetAreLocalToEachRegistration(bool segment)
    {
        var policy = StoragePolicy.Default with
        {
            ObjectCacheMode = StorageObjectCacheMode.StrongObject, ScalarSnapshotBudgetBytes = 3000,
            WatchStorageChanges = false, RaiseNotifications = false
        };
        var services = new ServiceCollection();
        void Register<T>(string name) where T : class, IStoredContract<T>
        {
            var kind = segment ? ContractRepositoryType.SegmentCore : ContractRepositoryType.FileSystem;
            var config = new Config<T>(Path.Combine(_root, name), kind, policy, name);
            if (segment) services.AddSegmentCoreRepository(config);
            else services.AddFileRepository(config);
        }

        var first = new Counter();
        services.AddKeyedSingleton<IObjectSerializer<IFlat>>("first", first);
        services.AddInterfaceDbAesGcmEncryption("protected", new Key());
        services.AddInterfaceDbAesGcmEncryption("fields", new Key());
        Register<IFlat>("first");
        Register<IFlat>("second");
        Register<IFlat>("protected");
        Register<ISecret>("fields");
        await using var provider = services.BuildServiceProvider();
        string? firstKey = null;
        int afterWarm = 0;
        foreach (var name in new[] { "first", "second", "protected" })
        {
            var db = provider.GetInterfaceDbRepository<IFlat>(name);
            await db.InitializeAsync();
            var label = new string(name[0], 700);
            var row = await db.SaveAsync(new Flat { Label = label });
            var key = row.Envelope!.EnvelopeCacheKey;
            var a = (await db.QueryFirstByStorageKeyAsync(key))!;
            var b = (await db.QueryFirstByStorageKeyAsync(key))!;
            Assert.AreEqual(label, b.Label);
            Assert.AreEqual(name != "protected", ReferenceEquals(a.Label, b.Label));
            if (name == "first") (firstKey, afterWarm) = (key, first.Decodes);
        }
        var again = await provider.GetInterfaceDbRepository<IFlat>("first").QueryFirstByStorageKeyAsync(firstKey!);
        Assert.AreEqual(new string('f', 700), again!.Label);
        Assert.AreEqual(afterWarm, first.Decodes, "Another store must not evict this store's template.");

        var fields = provider.GetInterfaceDbRepository<ISecret>("fields");
        await fields.InitializeAsync();
        var secret = await fields.SaveAsync(new Secret { Score = 42, Note = "stored" });
        var edit = (await fields.QueryFirstByStorageKeyAsync(secret.Envelope!.EnvelopeCacheKey))!;
        edit.Note = "draft";
        edit.Envelope!.EncryptedFields.Clear();
        var read = (await fields.QueryFirstByStorageKeyAsync(secret.Envelope.EnvelopeCacheKey))!;
        Assert.AreEqual("stored", read.Note);
        Assert.AreEqual(42, read.Score);
        Assert.IsTrue(read.Envelope!.EncryptedFields.ContainsKey(nameof(ISecret.Score)));
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(false, false)]
    public async Task StrongCacheRetainsOnlyCommittedStateAcrossReopen(bool segment, bool reuse)
    {
        var counter = new Counter();
        string key;
        long revision;
        string label = Guid.NewGuid().ToString("N");
        await using (var provider = Open(segment, reuse, serializer: counter))
        {
            var db = provider.GetRequiredKeyedService<IEnvelopeMetadataRepository<IFlat>>("flat");
            await db.InitializeAsync();
            byte[] metadata = [1, 2, 3];
            var stored = await db.SaveWithExtensionMetadataAsync(new Flat { Label = label, Number = 9 }, null, metadata);
            key = stored.Envelope!.EnvelopeCacheKey;
            revision = stored.Envelope.RevisionTimestampUtcMicroseconds;
            stored.Label = "pending";
            metadata[0] = 9;
            var first = (await db.QueryFirstByStorageKeyAsync(key))!;
            int warm = counter.Decodes;
            first.Label = "unsaved";
            first.Envelope!.ExtensionMetadata![0] = 4;
            first.Envelope.EncryptedFields["draft"] = new() { Ciphertext = [5] };
            first.Envelope.Location = "changed";
            for (int i = 0; i < 5; i++)
            {
                var read = (await db.QueryFirstByStorageKeyAsync(key))!;
                Assert.AreEqual(label, read.Label);
                Assert.AreEqual(9, read.Number);
                Assert.AreNotSame(first, read);
                Assert.AreNotSame(first.Envelope, read.Envelope);
                Assert.AreSame(read, read.Envelope!.ObjectInstance);
                Assert.AreEqual(key, read.Envelope.EnvelopeCacheKey);
                Assert.AreNotEqual("changed", read.Envelope.Location);
                Assert.IsEmpty(read.Envelope.EncryptedFields);
                Assert.AreEqual(revision, read.Envelope.RevisionTimestampUtcMicroseconds);
                CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, read.Envelope.ExtensionMetadata);
                read.Number = null;
            }
            Assert.AreEqual(reuse ? warm : warm + 5, counter.Decodes);
        }
        await using var reopened = Open(segment, reuse, serializer: counter);
        var repo = reopened.GetRequiredService<IRepository<IFlat>>();
        await repo.InitializeAsync();
        var original = (await repo.QueryFirstByStorageKeyAsync(key))!;
        var stale = (await repo.QueryFirstByStorageKeyAsync(key))!;
        int afterOpen = counter.Decodes;
        var current = (await repo.QueryFirstByStorageKeyAsync(key))!;
        Assert.AreEqual(reuse ? afterOpen : afterOpen + 1, counter.Decodes);
        Assert.IsNotNull(current);
        Assert.AreEqual(label, current.Label);
        Assert.AreEqual(revision, current.Envelope!.RevisionTimestampUtcMicroseconds);
        current.Label = "committed";
        current.Number = null;
        var updated = await repo.SaveAsync(current);
        Assert.IsTrue(updated.Envelope!.RevisionTimestampUtcMicroseconds > revision);
        Assert.AreEqual(label, original.Label);
        stale.Number = -1;
        await Assert.ThrowsExactlyAsync<WriteConflictException<IFlat>>(async () => await repo.SaveAsync(stale));
        var latest = (await repo.QueryFirstByStorageKeyAsync(key))!;
        Assert.AreEqual("committed", latest.Label);
        Assert.IsNull(latest.Number);
        Assert.AreEqual(updated.Envelope.RevisionTimestampUtcMicroseconds, latest.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.IsNull(await repo.SearchFirstAsync(r => r.Label == label));
        Assert.IsNotNull(await repo.SearchFirstAsync(r => r.Label == "committed"));
        await repo.DeleteAsync(latest);
        Assert.IsNull(await repo.QueryFirstByStorageKeyAsync(key));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task BuiltInSerializerCopiesOnlyEligibleImplementations(bool segment)
    {
        await using var provider = Open(segment);
        var db = provider.GetRequiredService<IRepository<IFlat>>();
        foreach (var item in new IFlat[] { new Flat(), new CallbackFlat(), new FlatWithPrivateList(), new Flat() })
        {
            item.Label = Guid.NewGuid().ToString("N");
            var row = await db.SaveAsync(item);
            string key = row.Envelope!.EnvelopeCacheKey;
            var a = (await db.QueryFirstByStorageKeyAsync(key))!;
            var b = (await db.QueryFirstByStorageKeyAsync(key))!;
            Assert.AreNotSame(a, b);
            Assert.AreNotSame(a.Envelope, b.Envelope);
            Assert.AreEqual(item.Label, a.Label);
            Assert.AreEqual(item.Label, b.Label);
            Assert.AreEqual(item is Flat, ReferenceEquals(a.Label, b.Label));
            if (a is FlatWithPrivateList mutable)
            {
                mutable.Add(1);
                Assert.AreEqual(0, ((FlatWithPrivateList)b).Count());
            }
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ReopenUsesOneDecodedRowForIndexAndIsolatedScalarCopies(bool segment)
    {
        string key;
        await using (var writer = Open(segment))
        {
            var db = writer.GetRequiredKeyedService<IEnvelopeMetadataRepository<IFlat>>("flat");
            await db.InitializeAsync();
            var saved = await db.SaveWithExtensionMetadataAsync(new Flat { Label = "one", Number = 42 }, null, new byte[] { 1, 2 });
            key = saved.Envelope!.EnvelopeCacheKey;
            saved.Label = "writer draft";
        }

        var counter = new Counter();
        await using var provider = Open(segment, serializer: counter);
        var reader = provider.GetRequiredService<IRepository<IFlat>>();
        await reader.InitializeAsync();
        var first = (await reader.QueryFirstByStorageKeyAsync(key))!;
        first.Label = "reader draft";
        first.Envelope!.ExtensionMetadata![0] = 8;
        first.Envelope.RevisionTimestampUtcMicroseconds = -1;
        var second = (await reader.QueryFirstByStorageKeyAsync(key))!;
        Assert.AreNotSame(first, second);
        Assert.AreNotSame(first.Envelope, second.Envelope);
        Assert.AreEqual("one", second.Label);
        Assert.AreEqual(42, second.Number);
        Assert.IsGreaterThan(0, second.Envelope!.RevisionTimestampUtcMicroseconds);
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, second.Envelope.ExtensionMetadata);
        Assert.AreEqual(1, counter.Decodes);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TemplateBudgetEvictsOldestAndBypassesOversizedObjects(bool segment)
    {
        var counter = new Counter();
        await using var provider = Open(segment, serializer: counter, budget: 3000);
        var db = provider.GetRequiredService<IRepository<IFlat>>();
        await db.InitializeAsync();
        // Even before headers, two 700-byte records cost more than 3000.
        var a = await db.SaveAsync(new Flat { Label = new string('a', 700) });
        var b = await db.SaveAsync(new Flat { Label = new string('b', 700) });
        var large = await db.SaveAsync(new Flat { Label = new string('l', 2000) });

        async Task CheckAsync(IFlat record, bool hit)
        {
            var before = counter.Decodes;
            var value = await db.QueryFirstByStorageKeyAsync(record.Envelope!.EnvelopeCacheKey);
            Assert.AreEqual(record.Label, value!.Label);
            Assert.AreEqual(before + (hit ? 0 : 1), counter.Decodes);
            value.Label = "unsaved";
        }
        await CheckAsync(a, false);
        await CheckAsync(a, true);
        await CheckAsync(large, false);
        await CheckAsync(large, false);
        await CheckAsync(a, true);
        await CheckAsync(b, false);
        await CheckAsync(b, true);
        await CheckAsync(a, false);
        await CheckAsync(a, true);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ParallelReadersOwnTheirCopiesDuringEviction(bool segment)
    {
        await using var provider = Open(segment, budget: 3000);
        var db = provider.GetRequiredService<IRepository<IFlat>>();
        await db.InitializeAsync();
        var rows = await db.SaveManyAsync(Enumerable.Range(0, 4)
            .Select(i => new Flat { Label = new string((char)('a' + i), 700), Number = i }));
        await Parallel.ForEachAsync(Enumerable.Range(0, 128), new ParallelOptions { MaxDegreeOfParallelism = 8 },
            async (i, token) =>
            {
                var row = rows[i % rows.Count];
                var read = await db.QueryFirstByStorageKeyAsync(row.Envelope!.EnvelopeCacheKey, token);
                Assert.AreEqual(row.Label, read!.Label);
                Assert.AreEqual(row.Number, read.Number);
                Assert.AreSame(read, read.Envelope!.ObjectInstance);
                Assert.AreEqual(row.Envelope.RevisionTimestampUtcMicroseconds, read.Envelope.RevisionTimestampUtcMicroseconds);
                read.Number = -1;
                read.Envelope.RevisionTimestampUtcMicroseconds = -1;
            });
    }

    [TestMethod]
    [DataRow(false, StorageObjectCacheMode.StrongObject, true)]
    [DataRow(true, StorageObjectCacheMode.StrongObject, false)]
    [DataRow(true, StorageObjectCacheMode.WeakObject, true)]
    [DataRow(true, StorageObjectCacheMode.MetadataOnly, true)]
    public async Task OrdinaryReadsRetainDecoderBehavior(bool reuse, StorageObjectCacheMode mode, bool allow)
    {
        Assert.AreEqual(0, StoragePolicy.Default.ScalarSnapshotBudgetBytes);
        var counter = new Counter(allow);
        await using var provider = Open(false, reuse, mode, counter);
        var db = provider.GetRequiredService<IRepository<IFlat>>();
        IFlat input = mode == StorageObjectCacheMode.MetadataOnly ? new CachedFlat() : new Flat();
        input.Label = "stored";
        var stored = await db.SaveAsync(input);
        string key = stored.Envelope!.EnvelopeCacheKey;
        var a = (await db.QueryFirstByStorageKeyAsync(key))!;
        var before = counter.Decodes;
        a.Label = "draft";
        var b = (await db.QueryFirstByStorageKeyAsync(key))!;
        Assert.IsTrue(counter.Decodes > before);
        Assert.AreEqual("stored", b.Label);
        GC.KeepAlive(a);
    }
}
