// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed partial class MemoryRepositoryTests
{
    [StorageScope(VersionTag = "1.0.0")]
    public interface IEntry : IStoredContract<IEntry>
    {
        [SearchIndex(SearchIndexMode.Exact)] string Code { get; set; }
        int Amount { get; set; }
        List<string> Tags { get; set; }
    }

    public sealed class Entry : IEntry
    {
        public string Code { get; set; } = "A";
        public int Amount { get; set; }
        public List<string> Tags { get; set; } = [];
        public IObjectEnvelope<IEntry>? Envelope { get; private set; }
    }

    private sealed record Store<T>(string EnvelopeDICacheKey, string? DataRoot, ContractRepositoryType RepositoryType,
        StoragePolicy? StoragePolicy = null) : IDbContractConfigDto<T> where T : class, IStoredContract<T>
    {
        public string ContractName => typeof(T).Name;
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string ActiveVersion => "1.0.0";
    }

    private sealed class Identity(StorageObjectCardinality cardinality) : IEnvelopeStorageIdentityFactory<IEntry>
    {
        public StorageObjectCardinality ObjectCardinality => cardinality;
        public void InitEnvelope(IObjectEnvelope<IEntry> envelope)
        {
            if (string.IsNullOrWhiteSpace(envelope.EnvelopeCacheKey))
                envelope.EnvelopeCacheKey = envelope.ObjectInstance!.Code;
        }
    }

    private sealed class Scratch : IDisposable
    {
        private static readonly string Parent = OperatingSystem.IsWindows()
            ? @"C:\Temp\InterfaceDBMemoryTests" : Path.Combine(Path.GetTempPath(), "InterfaceDBMemoryTests");
        internal string Root { get; } = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        public void Dispose()
        {
            var owned = new DirectoryInfo(Root);
            if (!owned.Exists) return;
            if (owned.Parent?.FullName != Path.GetFullPath(Parent) || !Guid.TryParseExact(owned.Name, "N", out _) ||
                owned.LinkTarget is not null || owned.Parent.LinkTarget is not null ||
                ContainsLink(owned))
                throw new IOException("Unexpected test directory.");
            owned.Delete(true);
        }

        private static bool ContainsLink(DirectoryInfo dir) => dir.EnumerateFileSystemInfos().Any(f =>
            f.Attributes.HasFlag(FileAttributes.ReparsePoint) || f is DirectoryInfo child && ContainsLink(child));
    }

    private static readonly StoragePolicy Notifying = StoragePolicy.Default with
        { WatchStorageChanges = false, RepositoryNotifications = new() };
    private static ServiceProvider Build(IServiceCollection services) =>
        services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    private static IRepository<IEntry> Memory(IServiceProvider provider) => provider.GetInterfaceDbRepository<IEntry>("memory");
    private static IMemoryRepositoryControl<IEntry> Control(IServiceProvider provider) =>
        provider.GetRequiredKeyedService<IMemoryRepositoryControl<IEntry>>("memory");
    private static IEnvelopeMetadataRepository<IEntry> Commands(IServiceProvider provider) =>
        provider.GetRequiredKeyedService<IEnvelopeMetadataRepository<IEntry>>("memory");

    [TestMethod]
    [DataRow(StorageObjectCacheMode.MetadataOnly)]
    [DataRow(StorageObjectCacheMode.WeakObject)]
    [DataRow(StorageObjectCacheMode.StrongObject)]
    public async Task ReadsAreDetachedAndIndexedInEveryMode(StorageObjectCacheMode mode)
    {
        using var scratch = new Scratch();
        var services = new ServiceCollection();
        services.AddRepository(new Store<IEntry>("memory", scratch.Root, ContractRepositoryType.Memory,
            Notifying with { ObjectCacheMode = mode, RaiseNotifications = false }));
        await using var provider = Build(services);
        var db = Memory(provider);
        Assert.AreSame(db, provider.GetRequiredService<IRepository<IEntry>>());
        Assert.AreEqual(ContractRepositoryType.Memory, db.RepositoryType);
        Assert.AreEqual("1.0.0", db.RunningVersion);
        Assert.AreEqual(MemoryWriteMode.MemoryOnly, Control(provider).Mode);
        Assert.AreEqual(StorageDurabilityMode.Performance, Commands(provider).CommitDurability);
        await db.InitializeAsync();
        var initial = Control(provider).SnapshotId;
        var input = new Entry { Code = "order-5", Tags = ["saved"] };
        var saved = await db.SaveAsync(input);
        var key = saved.Envelope!.EnvelopeCacheKey;
        Assert.IsTrue(await db.ExistsAsync(input));
        Assert.AreNotEqual(initial, Control(provider).SnapshotId);
        var current = await db.QuerySingleAsync(_ => true);
        input.Tags.Add("original changed");
        saved.Tags.Add("saved changed");
        current.Code = "draft";
        current.Tags.Add("draft");
        Assert.AreEqual("order-5", (await db.QueryFirstByStorageKeyAsync(key))!.Code);
        Assert.AreEqual("saved", (await db.SearchFirstAsync(r => r.Code == "order-5"))!.Tags.Single());
        Assert.IsNull(await db.SearchFirstAsync(r => r.Code == "draft"));
        Assert.IsTrue(provider.GetRequiredKeyedService<IIndexManager<IEntry>>("memory").ExplainSearch(e => e.Code == "order-5").UsesIndexes);
        var next = await db.SaveAsync(current);
        Assert.IsTrue(next.Envelope!.RevisionTimestampUtcMicroseconds > saved.Envelope.RevisionTimestampUtcMicroseconds);
        Assert.IsNotNull(await db.SearchFirstAsync<Entry>(r => r.Code == "draft"));
        Assert.IsNull(await db.SearchFirstAsync(r => r.Code == "order-5"));
        await Assert.ThrowsExactlyAsync<WriteConflictException<IEntry>>(async () => await db.SaveAsync(saved));
        await Assert.ThrowsExactlyAsync<WriteConflictException<IEntry>>(async () => await db.DeleteAsync(saved));
        Assert.IsTrue(await db.DeleteAsync(next));
        Assert.IsFalse(await db.DeleteAsync(next));
        Assert.IsFalse(await db.ExistsAsync(next));
        Assert.IsNull(await db.SearchFirstAsync(r => r.Code == "draft"));
        Assert.AreEqual(0L, Control(provider).Status.EncodedBytes);
        Assert.IsFalse(Directory.Exists(scratch.Root));
        await using var reopened = Build(services);
        Assert.IsNull(await Memory(reopened).QueryFirstAsync(_ => true));
    }

    [TestMethod]
    public async Task NamedRepositoriesCardinalityAndPhysicalKeysStayIndependent()
    {
        var services = new ServiceCollection();
        services.AddMemoryRepository<IEntry>("memory", storageIdentityFactory: new Identity(StorageObjectCardinality.Single));
        services.AddMemoryRepository<IEntry>("multi", storageIdentityFactory: new Identity(StorageObjectCardinality.Multiple));
        await using var provider = Build(services);
        var single = Memory(provider);
        var multi = provider.GetInterfaceDbRepository<IEntry>("multi");
        var item = await single.SaveAsync(new Entry { Code = "order-5" });
        Assert.IsNull(await single.QueryFirstByStorageKeyAsync("order-6"));
        await Assert.ThrowsExactlyAsync<WriteConflictException<IEntry>>(async () =>
            await single.SaveAsync(new Entry { Code = "order-5" }));
        var group = await multi.SaveManyAsync([new Entry { Code = "order-5", Amount = 1 }, new Entry { Code = "order-5", Amount = 2 }]);
        Assert.AreEqual(2, await multi.QueryManyByStorageKeyAsync("order-5").CountAsync());
        Assert.AreEqual(2, (await multi.QueryFirstByStorageKeyAsync("order-5-1"))!.Amount);
        Assert.AreEqual("order-5-0", group[0].Envelope!.EnvelopeCacheKey);
        Assert.IsTrue(await multi.DeleteAsync(group[0]));
        Assert.IsNull(await multi.QueryFirstByStorageKeyAsync("order-5-0"));
        Assert.AreEqual(2, (await multi.QueryManyByStorageKeyAsync("order-5").SingleAsync()).Amount);
        var third = await multi.SaveAsync(new Entry { Code = "order-5", Amount = 3 });
        Assert.AreEqual("order-5-2", third.Envelope!.EnvelopeCacheKey);
        Assert.AreEqual(2, await multi.QueryManyByStorageKeyAsync("order-5").CountAsync());
        Assert.IsTrue(await multi.DeleteAsync(group[1]));
        Assert.IsTrue(await multi.DeleteAsync(third));
        Assert.IsNull(await multi.QueryFirstByStorageKeyAsync("order-5"));
        Assert.AreEqual(0, (await single.QuerySingleAsync(_ => true)).Amount);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await multi.SaveAsync(item));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await multi.DeleteAsync(item));
    }

    [TestMethod]
    public async Task BatchIsValidatedBeforePublicationAndIterationNeverHoldsAWriter()
    {
        var services = new ServiceCollection();
        services.AddMemoryRepository<IEntry>("memory", new() { MaximumRecords = 2, MaximumBytes = 4096 });
        await using var provider = Build(services);
        var db = Memory(provider);
        var a = new Entry { Code = "1" };
        var b = new Entry { Code = "2" };
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await db.SaveManyAsync([a, a]));
        await Assert.ThrowsExactlyAsync<MemoryRepositoryLimitException>(async () => await db.SaveManyAsync([a, b, new Entry()]));
        await Assert.ThrowsExactlyAsync<MemoryRepositoryLimitException>(async () => await db.SaveAsync(new Entry { Code = new string('x', 4096) }));
        Assert.AreEqual(0, Control(provider).Status.Records);
        Assert.IsNull(a.Envelope);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await db.SaveManyAsync([a, b], cancelled.Token));
        await db.SaveManyAsync([a, b]);
        var stale = await db.QuerySingleAsync(r => r.Code == "2");
        b.Amount = 2;
        await db.SaveAsync(b);
        a.Amount = 10;
        await Assert.ThrowsExactlyAsync<WriteConflictException<IEntry>>(async () => await db.SaveManyAsync([a, stale]));
        Assert.AreEqual(0, (await db.QuerySingleAsync(r => r.Code == "1")).Amount);
        var seen = new List<int>();
        await foreach (var item in db.QueryManyAsync(_ => true))
        {
            seen.Add(item.Amount);
            item.Amount++;
            await db.SaveAsync(item);
        }
        CollectionAssert.AreEquivalent(new[] { 0, 2 }, seen);
        Assert.AreEqual(4, (await db.QueryManyAsync(_ => true).ToListAsync()).Sum(e => e.Amount));
    }

    [TestMethod]
    public async Task NotificationsUseCommittedCopiesAndDisposeCleanly()
    {
        var services = new ServiceCollection();
        services.AddMemoryRepository<IEntry>("memory", storagePolicy: Notifying);
        await using var provider = Build(services);
        var db = Memory(provider);
        var notifications = provider.GetRequiredKeyedService<IRepositoryNotifications<IEntry>>("memory");
        var events = new ConcurrentQueue<string>();
        using var created = notifications.SubscribeCreated(r => { events.Enqueue("+" + r.Code); r.Tags.Clear(); return default; });
        using var changed = notifications.SubscribeChanged(r => { events.Enqueue("=" + r.Entity.Code); return default; }, _ => true);
        using var deleted = notifications.SubscribeDeleted(r => { events.Enqueue("-" + r.Code); return default; });
        await Task.WhenAll(created.Ready, changed.Ready, deleted.Ready);
        var source = provider.GetRequiredKeyedService<IEnvelopeRepository<IEntry>>("memory");
        int stored = 0;
        using var observer = source.SubscribeToStored(e => { stored++; e.ObjectInstance!.Tags.Clear(); return default; });
        var value = await db.SaveAsync(new Entry { Tags = ["mine"] });
        await created.WaitForIdleAsync();
        Assert.AreEqual("mine", value.Tags.Single());
        Assert.AreEqual("mine", (await db.QuerySingleAsync(_ => true)).Tags.Single());
        value.Code = "B";
        value = await db.SaveAsync(value);
        await changed.WaitForIdleAsync();
        value.Code = "unsaved";
        await db.DeleteAsync(value);
        await deleted.WaitForIdleAsync();
        created.Dispose();
        observer.Dispose();
        await db.SaveAsync(new Entry());
        Assert.AreEqual(2, stored);
        CollectionAssert.AreEqual(new[] { "+A", "=B", "-B" }, events.ToArray());
    }

    [TestMethod]
    public async Task ConcurrentWritersHaveOneWinnerAndReadersKeepTheirSnapshot()
    {
        await using var provider = Build(new ServiceCollection().AddMemoryRepository<IEntry>("memory"));
        var db = Memory(provider);
        await db.InitializeAsync();
        await db.SaveManyAsync([new Entry { Code = "one" }, new Entry { Code = "two" }]);
        await using var scan = db.QueryManyAsync(_ => true).GetAsyncEnumerator();
        Assert.IsTrue(await scan.MoveNextAsync());
        var key = scan.Current.Code == "one" ? "two" : "one";
        var edits = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => db.QuerySingleAsync(r => r.Code == key).AsTask()));
        var wins = await Task.WhenAll(edits.Select((edit, i) => Task.Run(async () =>
        {
            edit.Code = "winner-" + i;
            try { await db.SaveAsync(edit); return 1; }
            catch (WriteConflictException<IEntry>) { return 0; }
        })));
        Assert.AreEqual(1, wins.Sum());
        Assert.IsTrue(await scan.MoveNextAsync());
        Assert.AreEqual(key, scan.Current.Code);
        Assert.IsNull(await db.SearchFirstAsync(r => r.Code == key));
        Assert.AreEqual(1, await db.QueryManyAsync(r => r.Code.StartsWith("winner-", StringComparison.Ordinal)).CountAsync());
    }

    private static ServiceCollection Paired(string root, MemoryWriteMode mode, StoragePolicy? policy = null,
        string[]? stores = null, bool observeBacking = false, int pending = 4096, long pendingBytes = 64L * 1024 * 1024,
        int deliveryBatchSize = 1, long coalescedBytes = 0)
    {
        var services = new ServiceCollection();
        var durable = Notifying with { DurabilityMode = StorageDurabilityMode.Durable, RaiseNotifications = observeBacking };
        services.AddFileRepository(new Store<IEntry>("file", Path.Combine(root, "files"), ContractRepositoryType.FileSystem, durable));
        services.AddSegmentCoreRepository(new Store<IEntry>("segment", Path.Combine(root, "segments"), ContractRepositoryType.SegmentCore, durable));
        services.AddMemoryRepository<IEntry>("memory", new() { Mode = mode, BackingRepositories = stores ?? ["file", "segment"],
            MaximumPendingChanges = pending, MaximumPendingBytes = pendingBytes, MaximumDeliveryBatchSize = deliveryBatchSize,
            MaximumCoalescedSaveBytes = coalescedBytes },
            policy ?? Notifying);
        return services;
    }

    [TestMethod]
    [DataRow(MemoryWriteMode.WriteThrough)]
    [DataRow(MemoryWriteMode.WriteBehind)]
    public async Task TwoStoresReopenWithTheSameMetadataRevisionsAndDeletes(MemoryWriteMode mode)
    {
        using var scratch = new Scratch();
        var services = Paired(scratch.Root, mode);
        string key;
        long revision;
        await using (var provider = Build(services))
        {
            var db = Memory(provider);
            await db.InitializeAsync();
            var control = Control(provider);
            var durable = mode == MemoryWriteMode.WriteThrough ? StorageDurabilityMode.Durable : StorageDurabilityMode.Performance;
            Assert.AreEqual(durable, Commands(provider).CommitDurability);
            var values = await db.SaveManyAsync([new Entry { Code = "stay" }, new Entry { Code = "go" }]);
            key = values[0].Envelope!.EnvelopeCacheKey;
            var item = await Commands(provider).SaveWithExtensionMetadataAsync(
                new Entry { Code = "updated", Amount = 8 }, key, [1, 2],
                new EnvelopeWriteCondition(values[0].Envelope!.RevisionTimestampUtcMicroseconds));
            revision = item.Envelope!.RevisionTimestampUtcMicroseconds;
            var acknowledged = await Commands(provider).SaveWithExtensionMetadataAsync(new Entry { Code = "ignored" }, key, [3],
                new EnvelopeWriteCondition(revision, EnvelopeRevisionAction.MetadataOnly, ExpectedExtensionMetadata: [1, 2]));
            Assert.AreEqual("updated", acknowledged.Code);
            Assert.IsTrue(await db.DeleteAsync(values[1]));
            await control.FlushAsync();
            Assert.AreEqual(0, control.Status.PendingChanges);
            foreach (var target in new[] { "memory", "file", "segment" })
            {
                var copy = await provider.GetInterfaceDbRepository<IEntry>(target).QuerySingleAsync(_ => true);
                Assert.AreEqual("updated", copy.Code);
                Assert.AreEqual(revision, copy.Envelope!.RevisionTimestampUtcMicroseconds);
                Assert.AreEqual(key, copy.Envelope.EnvelopeCacheKey);
                CollectionAssert.AreEqual(new byte[] { 3 }, copy.Envelope.ExtensionMetadata!);
            }
        }
        await using var reopened = Build(services);
        var restored = Memory(reopened);
        var created = 0;
        using var sub = ((IRepositoryNotifications<IEntry>)restored).SubscribeCreated(_ => { created++; return default; });
        await restored.InitializeAsync();
        var found = await restored.SearchFirstAsync(e => e.Code == "updated");
        Assert.IsNotNull(found);
        Assert.AreEqual(key, found.Envelope!.EnvelopeCacheKey);
        Assert.AreEqual(revision, found.Envelope.RevisionTimestampUtcMicroseconds);
        Assert.AreEqual(8, found.Amount);
        await sub.WaitForIdleAsync();
        Assert.AreEqual(0, created);
    }

    [TestMethod]
    public async Task StartupRejectsDifferentCopiesEvenWhenKeysAndRevisionsAgree()
    {
        using var scratch = new Scratch();
        await using var provider = Build(Paired(scratch.Root, MemoryWriteMode.WriteThrough));
        foreach (var name in new[] { "file", "segment" })
        {
            var target = provider.GetRequiredKeyedService<IEnvelopeMetadataRepository<IEntry>>(name);
            await target.InitializeAsync();
            await target.SaveWithExtensionMetadataAsync(new Entry { Code = name }, "same-0", [1],
                new EnvelopeWriteCondition(0, EnvelopeRevisionAction.Import, 100, ExpectedMissing: true));
        }
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await Memory(provider).InitializeAsync());
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await Control(provider).FlushAsync());
        Assert.IsNull(Control(provider).SnapshotId);
        Assert.AreEqual(0, Control(provider).Status.Records);
        foreach (var name in new[] { "file", "segment" })
            Assert.AreEqual(name, (await provider.GetInterfaceDbRepository<IEntry>(name).QuerySingleAsync(_ => true)).Code);
    }
}
