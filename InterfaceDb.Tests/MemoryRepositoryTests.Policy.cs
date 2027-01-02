// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Security.Encryption;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class MemoryRepositoryTests
{
    public sealed class FailingSetter : IEntry
    {
        public string Code { get; set; } = "unpublishable";
        public int Amount { get; set; }
        public List<string> Tags { get; set; } = [];
        public IObjectEnvelope<IEntry>? Envelope
        {
            get => null;
            private set { if (value is not null) throw new InvalidOperationException("Custom envelope setter failed."); }
        }
    }

    [TestMethod]
    public async Task PublicationFailureInvalidatesIndexesAndDoesNotHangFlush()
    {
        await using var provider = Build(new ServiceCollection().AddMemoryRepository<IEntry>("memory"));
        var db = Memory(provider);
        await db.SaveAsync(new Entry { Code = "A" });
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await db.SaveAsync(new FailingSetter()));
        var control = Control(provider);
        Assert.IsTrue(control.Status.IsFaulted);
        Assert.IsNull(control.SnapshotId);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await db.SearchFirstAsync(e => e.Code == "absent"));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await control.FlushAsync().AsTask().WaitAsync(Deadline));
    }

    private sealed class Key : IKeyProvider
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        public ReadOnlyMemory<byte> GetCurrentKey() => _key;
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface ISecret : IStoredContract<ISecret>
    {
        [EncryptedStorageField] string? Note { get; set; }
        [EncryptedStorageField] int? Score { get; set; }
    }

    public sealed class Secret : ISecret
    {
        public string? Note { get; set; }
        public int? Score { get; set; }
        public IObjectEnvelope<ISecret>? Envelope { get; private set; }
    }

    [TestMethod]
    [DataRow(MemoryWriteMode.WriteThrough)]
    [DataRow(MemoryWriteMode.WriteBehind)]
    public async Task EncryptedFieldsAreReboundPerStoreAndAreReadableAfterRestart(MemoryWriteMode mode)
    {
        using var scratch = new Scratch();
        var services = new ServiceCollection();
        foreach (var name in new[] { "file", "segment", "memory" })
            services.AddInterfaceDbAesGcmEncryption(name, new Key());
        services.AddFileRepository(new Store<ISecret>("file", Path.Combine(scratch.Root, "file"), ContractRepositoryType.FileSystem, Notifying));
        services.AddSegmentCoreRepository(new Store<ISecret>("segment", Path.Combine(scratch.Root, "segment"), ContractRepositoryType.SegmentCore, Notifying));
        services.AddMemoryRepository<ISecret>("memory", new() { Mode = mode, BackingRepositories = ["file", "segment"] }, Notifying);
        long revision;
        await using (var provider = Build(services))
        {
            var db = provider.GetInterfaceDbRepository<ISecret>("memory");
            ISecret? seen = null;
            using var subscription = ((IRepositoryNotifications<ISecret>)db).SubscribeCreated(value => { seen = value; return default; });
            await subscription.Ready;
            var original = await db.SaveAsync(new Secret { Note = "initial", Score = null });
            await subscription.WaitForIdleAsync();
            Assert.AreEqual("initial", seen!.Note);
            seen.Note = "discard";
            var edit = await db.QuerySingleAsync(_ => true);
            Assert.AreEqual("initial", edit.Note);
            Assert.IsNull(edit.Score);
            edit.Note = null;
            edit.Score = 0;
            var value = await db.SaveAsync(edit);
            revision = value.Envelope!.RevisionTimestampUtcMicroseconds;
            Assert.IsGreaterThan(original.Envelope!.RevisionTimestampUtcMicroseconds, revision);
            await provider.GetRequiredKeyedService<IMemoryRepositoryControl<ISecret>>("memory").FlushAsync();
        }
        await using var next = Build(services);
        foreach (var name in new[] { "memory", "file", "segment" })
        {
            var value = await next.GetInterfaceDbRepository<ISecret>(name).QuerySingleAsync(_ => true);
            Assert.IsNull(value.Note);
            Assert.AreEqual(0, value.Score);
            Assert.AreEqual(revision, value.Envelope!.RevisionTimestampUtcMicroseconds);
            Assert.IsTrue(value.Envelope.EncryptedFields.ContainsKey("Score"));
        }
    }

    [TestMethod]
    public async Task ApplicationDefaultsAndIndependentRepositoriesAreNeverRedirected()
    {
        using var scratch = new Scratch();
        var paired = Paired(scratch.Root, MemoryWriteMode.WriteBehind);
        await using (var provider = Build(paired))
        {
            Assert.AreSame(Memory(provider), provider.GetRequiredService<IRepository<IEntry>>());
            Assert.AreSame<object>(Memory(provider), provider.GetRequiredService<IRepositoryNotifications<IEntry>>());
            Assert.AreSame(Memory(provider), provider.GetRequiredService<IEnvelopeMetadataRepository<IEntry>>());
        }
        var separate = new ServiceCollection();
        separate.AddMemoryRepository<IEntry>("private");
        separate.AddFileRepository(new Store<IEntry>("file", scratch.Root, ContractRepositoryType.FileSystem));
        separate.AddMemoryRepository<IEntry>("memory", new() { Mode = MemoryWriteMode.WriteThrough, BackingRepositories = ["file"] });
        await using var next = Build(separate);
        Assert.AreSame(next.GetInterfaceDbRepository<IEntry>("private"), next.GetRequiredService<IRepository<IEntry>>());
        Assert.AreNotSame(Memory(next), next.GetRequiredService<IRepository<IEntry>>());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LegacyFileIdentityOverrideSurvivesMemoryAndSegmentRegistrations(bool memoryFirst)
    {
        using var scratch = new Scratch();
        var file = new Store<IEntry>("file", Path.Combine(scratch.Root, "file"), ContractRepositoryType.FileSystem, Notifying);
        var custom = new FlatFileNameFactory<IEntry>(file);
        var services = new ServiceCollection();
        services.AddSingleton<IEnvelopeStorageIdentityFactory<IEntry>>(custom);
        void AddMemory() => services.AddMemoryRepository<IEntry>("memory",
            new() { Mode = MemoryWriteMode.WriteThrough, BackingRepositories = ["file", "segment"] });
        if (memoryFirst) AddMemory();
        services.AddSegmentCoreRepository(new Store<IEntry>("segment", Path.Combine(scratch.Root, "sg"),
            ContractRepositoryType.SegmentCore, Notifying));
        services.AddFileRepository(file);
        if (!memoryFirst) AddMemory();
        await using var provider = Build(services);
        Assert.AreSame(custom, provider.GetRequiredService<IEnvelopeStorageIdentityFactory<IEntry>>());
        Assert.AreSame(custom, provider.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<IEntry>>("file"));
        Assert.AreNotSame(custom, provider.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<IEntry>>("memory"));
        var saved = await Memory(provider).SaveAsync(new Entry { Code = "custom" });
        var persisted = await provider.GetInterfaceDbRepository<IEntry>("file").QuerySingleAsync(_ => true);
        Assert.AreEqual(saved.Envelope!.EnvelopeCacheKey, persisted.Envelope!.EnvelopeCacheKey);
        Assert.IsTrue(File.Exists(persisted.Envelope.Location));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task FileAndMemoryUseTheirOwnIdentitiesInEitherRegistrationOrder(bool memoryFirst)
    {
        using var scratch = new Scratch();
        var services = new ServiceCollection();
        void AddMemory() => services.AddMemoryRepository<IEntry>("memory",
            new() { Mode = MemoryWriteMode.WriteBehind, BackingRepositories = ["file"] });
        if (memoryFirst) AddMemory();
        services.AddFileRepository(new Store<IEntry>("file", scratch.Root, ContractRepositoryType.FileSystem, Notifying));
        if (!memoryFirst) AddMemory();
        await using var provider = Build(services);
        var memory = Memory(provider);
        Assert.AreSame(memory, provider.GetRequiredService<IRepository<IEntry>>());
        Assert.AreSame(provider.GetRequiredKeyedService<IEnvelopeStorageIdentityFactory<IEntry>>("memory"),
            provider.GetRequiredService<IEnvelopeStorageIdentityFactory<IEntry>>());
        Assert.AreSame(provider.GetRequiredKeyedService<IReaderAndWriter<IEntry>>("memory").Writer,
            provider.GetRequiredService<IObjectWriter<IEntry>>());
        Assert.AreNotSame(provider.GetRequiredService<IObjectEnvelope<IEntry>>(), provider.GetRequiredService<IObjectEnvelope<IEntry>>());
        var result = await memory.SaveAsync(new Entry { Code = "from-memory" });
        await Control(provider).FlushAsync();
        var persisted = await provider.GetInterfaceDbRepository<IEntry>("file").QuerySingleAsync(_ => true);
        Assert.AreEqual(result.Envelope!.EnvelopeCacheKey, persisted.Envelope!.EnvelopeCacheKey);
        Assert.StartsWith("memory://", result.Envelope.Location);
        Assert.IsTrue(File.Exists(persisted.Envelope.Location));
    }

    [TestMethod]
    public async Task BackingAndMemoryMustAgreeOnKeyCardinality()
    {
        using var scratch = new Scratch();
        var services = new ServiceCollection();
        services.AddSegmentCoreRepository(new Store<IEntry>("segment", scratch.Root, ContractRepositoryType.SegmentCore),
            storageIdentityFactory: new Identity(StorageObjectCardinality.Single));
        services.AddMemoryRepository<IEntry>("memory", new() { Mode = MemoryWriteMode.WriteThrough, BackingRepositories = ["segment"] });
        await using var provider = Build(services);
        Assert.ThrowsExactly<InvalidOperationException>(() => Memory(provider));
    }

    [TestMethod]
    public async Task InvalidOrRecursivePersistenceIsRejected()
    {
        static void Register(MemoryRepositoryOptions options) =>
            new ServiceCollection().AddMemoryRepository<IEntry>("memory", options);
        Assert.ThrowsExactly<ArgumentException>(() => Register(new() { Mode = MemoryWriteMode.WriteThrough }));
        Assert.ThrowsExactly<ArgumentException>(() => Register(new() { BackingRepositories = ["file"] }));
        Assert.ThrowsExactly<ArgumentException>(() => Register(new() { Mode = MemoryWriteMode.WriteBehind, BackingRepositories = ["memory"] }));
        Assert.ThrowsExactly<ArgumentException>(() => Register(new() { Mode = MemoryWriteMode.WriteBehind, BackingRepositories = ["file", "FILE"] }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Register(new() { MaximumBytes = 0 }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Register(new() { Mode = (MemoryWriteMode)1000 }));
        Assert.ThrowsExactly<InvalidOperationException>(() => new ServiceCollection().AddMemoryRepository<IEntry>("memory",
            storagePolicy: Notifying with { DurabilityMode = StorageDurabilityMode.Durable }));

        var services = new ServiceCollection();
        services.AddMemoryRepository<IEntry>("first");
        services.AddMemoryRepository<IEntry>("memory", new() { Mode = MemoryWriteMode.WriteThrough, BackingRepositories = ["first"] });
        Assert.ThrowsExactly<InvalidOperationException>(() => services.AddMemoryRepository<IEntry>("another",
            new() { Mode = MemoryWriteMode.WriteBehind, BackingRepositories = ["first"] }));
        await using var provider = Build(services);
        Assert.ThrowsExactly<InvalidOperationException>(() => Memory(provider));

        var missing = new ServiceCollection();
        missing.AddMemoryRepository<IEntry>("memory", new() { Mode = MemoryWriteMode.WriteThrough, BackingRepositories = ["unknown"] });
        await using var absent = Build(missing);
        Assert.ThrowsExactly<InvalidOperationException>(() => Memory(absent));
    }

    [TestMethod]
    [DataRow(MemoryWriteMode.WriteThrough)]
    [DataRow(MemoryWriteMode.WriteBehind)]
    public async Task PersistenceCannotEchoIntoItsOwnSource(MemoryWriteMode mode)
    {
        using var scratch = new Scratch();
        await using var provider = Build(Paired(scratch.Root, mode, stores: ["segment"], observeBacking: true));
        var db = Memory(provider);
        var control = Control(provider);
        var fromSource = 0;
        using var observer = ((IRepositoryNotifications<IEntry>)db).SubscribeCreated(_ => { fromSource++; return default; });
        var physical = provider.GetRequiredKeyedService<IEnvelopeRepository<IEntry>>("segment");
        int blocked = 0;
        using var direct = physical.SubscribeToStored(async _ =>
        {
            try { await db.SaveAsync(new Entry { Code = "loop" }); }
            catch (InvalidOperationException) { Interlocked.Increment(ref blocked); }
            try { await control.FlushAsync(); }
            catch (InvalidOperationException) { Interlocked.Increment(ref blocked); }
        });
        var backing = provider.GetRequiredKeyedService<IRepositoryNotifications<IEntry>>("segment");
        using var echo = backing.SubscribeCreated(async _ =>
        {
            try { await db.SaveAsync(new Entry { Code = "echo" }); }
            catch (InvalidOperationException) { Interlocked.Increment(ref blocked); }
        });
        await Task.WhenAll(observer.Ready, echo.Ready);
        await db.SaveAsync(new Entry()).AsTask().WaitAsync(Deadline);
        await control.FlushAsync().AsTask().WaitAsync(Deadline);
        await echo.WaitForIdleAsync();
        await observer.WaitForIdleAsync();
        Assert.AreEqual(3, blocked);
        Assert.AreEqual(1, fromSource);
        Assert.AreEqual(1, control.Status.Records);
        Assert.AreEqual(1, await provider.GetInterfaceDbRepository<IEntry>("segment").QueryManyAsync(_ => true).CountAsync());
    }

    [TestMethod]
    [DataRow(MemoryWriteMode.WriteThrough)]
    [DataRow(MemoryWriteMode.WriteBehind)]
    public async Task QuietImportStaysQuietAcrossAllBackingsWhileNormalWritesNotify(MemoryWriteMode mode)
    {
        using var scratch = new Scratch();
        await using var provider = Build(Paired(scratch.Root, mode));
        var db = Memory(provider);
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var subscriptions = new[] { "memory", "file", "segment" }.Select(name =>
            provider.GetRequiredKeyedService<IRepositoryNotifications<IEntry>>(name)
                .SubscribeCreated(e => { seen.Enqueue(name + ":" + e.Code); return default; })).ToArray();
        try
        {
            await Task.WhenAll(subscriptions.Select(s => s.Ready));
            await ((IEnvelopeImportRepository<IEntry>)db).ImportWithoutNotificationsAsync(
                new Entry { Code = "restored" }, "restored-0", 429, [42]);
            await db.SaveAsync(new Entry { Code = "normal" });
            await Control(provider).FlushAsync();
            foreach (var subscription in subscriptions) await subscription.WaitForIdleAsync();
            CollectionAssert.AreEquivalent(new[] { "memory:normal", "file:normal", "segment:normal" }, seen.ToArray());
            foreach (var name in new[] { "memory", "file", "segment" })
            {
                var repo = provider.GetInterfaceDbRepository<IEntry>(name);
                var found = await repo.SearchFirstAsync(row => row.Code == "restored");
                Assert.AreEqual(429L, found!.Envelope!.RevisionTimestampUtcMicroseconds);
                Assert.AreEqual(42, found.Envelope.ExtensionMetadata!.Single());
            }
        }
        finally { foreach (var subscription in subscriptions) subscription.Dispose(); }
    }

    [TestMethod]
    public async Task PhysicalObserversCannotRecursivelyPublishOrWrite()
    {
        var services = new ServiceCollection();
        services.AddMemoryRepository<IEntry>("memory");
        await using var provider = Build(services);
        var db = Memory(provider);
        var events = provider.GetRequiredKeyedService<IEnvelopeRepository<IEntry>>("memory");
        int count = 0;
        bool blocked = false;
        using var subscription = events.SubscribeToStored(async e =>
        {
            if (++count != 1) return;
            await events.ContractStored(e);
            try { await db.SaveAsync(new Entry { Code = "echo" }); }
            catch (InvalidOperationException) { blocked = true; }
        });
        await db.SaveAsync(new Entry());
        Assert.IsTrue(blocked);
        Assert.AreEqual(1, count);
        Assert.AreEqual(1, Control(provider).Status.Records);
    }

    [TestMethod]
    public async Task RejectedAdmissionLeavesNotificationsAndIndexLive()
    {
        var services = new ServiceCollection();
        services.AddMemoryRepository<IEntry>("memory", new() { MaximumRecords = 1 }, Notifying);
        await using var provider = Build(services);
        var db = Memory(provider);
        var observed = new List<string>();
        using var subscription = ((IRepositoryNotifications<IEntry>)db).SubscribeCreated(value =>
        {
            observed.Add(value.Code);
            return default;
        });
        await subscription.Ready;
        var first = await db.SaveAsync(new Entry());
        await Assert.ThrowsExactlyAsync<MemoryRepositoryLimitException>(async () => await db.SaveAsync(new Entry { Code = "B" }));
        await db.DeleteAsync(first);
        await db.SaveAsync(new Entry { Code = "C" });
        await subscription.WaitForIdleAsync();
        CollectionAssert.AreEqual(new[] { "A", "C" }, observed);
        Assert.IsNull(await db.SearchFirstAsync(v => v.Code == "B"));
        Assert.IsNotNull(await db.SearchFirstAsync(v => v.Code == "C"));
    }
}
