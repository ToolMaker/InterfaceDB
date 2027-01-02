// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories.Envelopes;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private TcpRepositoryOptions<IRemotePerson> KeyedOptions(TcpStoreHost host, bool projected, string user = "parent-a")
        => projected ? Profiles(host, user) : Options(host, Token(user));

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task Keyed_ExactIdUsesOneRecordOnAFreshClientAndCannotSeedAPartialDirectory(bool projected, bool allowBatch)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        var setup = HostOptions(adapter);
        await using var host = await TcpStoreHost.StartAsync(setup with
        {
            Stores = projected ? [ProfileRegistration(adapter)] : setup.Stores
        });
        var options = KeyedOptions(host, projected);
        if (!allowBatch) options = options with { Connection = options.Connection with
            { RequiredCapabilities = EncodedStoreCapabilities.All & ~EncodedStoreCapabilities.GetMany } };
        await using var writer = new TcpRepository<IRemotePerson>(options);
        var items = await writer.SaveManyAsync(Enumerable.Range(0, 5).Select(i => new RemotePerson { Name = "record-number-" + i }));
        var original = items[2].Envelope!;
        var key = original.EnvelopeCacheKey;
        var calls = new System.Collections.Concurrent.ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        await using var services = new ServiceCollection()
            .AddTcpRepository(options with { MaximumSnapshotRecords = 1 }, "profiles").BuildServiceProvider();
        var reader = services.GetRequiredKeyedService<ITcpRecordReader<IRemotePerson>>("profiles");
        var repository = services.GetRequiredKeyedService<TcpRepository<IRemotePerson>>("profiles");
        Assert.AreSame(repository, reader);
        Assert.AreSame(reader, services.GetRequiredService<ITcpRecordReader<IRemotePerson>>());
        var read = (await reader.GetByRecordIdAsync(key))!;
        Assert.AreEqual("record-number-2", read.Name);
        Assert.AreEqual(original.RevisionTimestampUtcMicroseconds, read.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.AreEqual(key, read.Envelope.EnvelopeCacheKey);
        var batched = !projected && allowBatch;
        if (batched)
        {
            var keys = calls.Single(c => c.Command == EncodedStoreCommand.GetMany).Keys!;
            Assert.AreEqual(2, keys.Length);
            Assert.IsTrue(keys[0].EndsWith(RepositoryRevisionStore.ClockKey, StringComparison.Ordinal));
            Assert.IsTrue(keys[1].EndsWith(key, StringComparison.Ordinal));
            Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Get));
        }
        else
        {
            Assert.AreEqual(1, calls.Count(c => c.Command == EncodedStoreCommand.Get && c.Key!.EndsWith(key, StringComparison.Ordinal)));
            Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.GetMany));
        }
        read.Name = "unsaved";
        Assert.AreEqual("record-number-2", (await reader.GetByRecordIdAsync(key))!.Name);
        Assert.IsNull(await reader.GetByRecordIdAsync("missing-0"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await reader.GetByRecordIdAsync(RepositoryRevisionStore.ClockKey));
        await using var other = new TcpRepository<IRemotePerson>(KeyedOptions(host, projected, "parent-b"));
        Assert.IsNull(await other.GetByRecordIdAsync(key));
        await using var small = new TcpRepository<IRemotePerson>(options with { MaximumSnapshotBytes = 16 });
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await small.GetByRecordIdAsync(key));
        Assert.IsFalse(calls.Any(c => c.Command is EncodedStoreCommand.Enumerate or EncodedStoreCommand.Changes));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await repository.QueryFirstByStorageKeyAsync(key));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task Keyed_CustomProviderWithoutAFeedUsesBoundedSnapshots(bool projected, bool disabled)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var probes = 0;
        var snapshots = 0;
        var adapter = new RecordTestStore(store)
        {
            Completed = request =>
            {
                if (request.Command == EncodedStoreCommand.Enumerate) Interlocked.Increment(ref snapshots);
                if (request.Command != EncodedStoreCommand.Changes) return;
                Interlocked.Increment(ref probes);
                throw new NotSupportedException();
            }
        };
        var setup = HostOptions(adapter);
        await using var host = await TcpStoreHost.StartAsync(setup with
        {
            Stores = projected ? [ProfileRegistration(adapter)] : setup.Stores
        });
        var options = KeyedOptions(host, projected) with { UseChangeTrackingForKeyedOperations = !disabled };
        await using var client = new TcpRepository<IRemotePerson>(options);
        var saved = await client.SaveAsync(new RemotePerson { Name = "unchanged" });
        Assert.AreEqual("unchanged", (await client.QueryFirstByStorageKeyAsync(saved.Envelope!.EnvelopeCacheKey))!.Name);
        Assert.AreEqual(disabled ? 0 : 1, probes);
        Assert.IsTrue(snapshots >= 2);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Keyed_WarmReadAndWriteFetchOnlyTheTargetAndCheckFreshAuthority(bool projected)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        var setup = HostOptions(adapter);
        var allow = true;
        await using var host = await TcpStoreHost.StartAsync(setup with
        {
            Stores = projected ? [ProfileRegistration(adapter)] : setup.Stores,
            AuthorizeIdentity = (identity, alias, required) => setup.AuthorizeIdentity!(identity, alias, required)
                && (Volatile.Read(ref allow) || !required.HasFlag(EncodedStoreCapabilities.Enumerate))
        });
        await using var client = new TcpRepository<IRemotePerson>(KeyedOptions(host, projected));
        var saved = await client.SaveManyAsync(Enumerable.Range(0, 12).Select(i => new RemotePerson { Name = "row" + i }));
        var key = saved[3].Envelope!.EnvelopeCacheKey;
        await client.InitializeAsync();
        var calls = new System.Collections.Concurrent.ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        var edit = (await client.QueryFirstByStorageKeyAsync(key))!;
        Assert.AreEqual("row3", edit.Name);
        Assert.AreEqual(1, calls.Count(x => x.Command == EncodedStoreCommand.Changes));
        Assert.AreEqual(1, calls.Count(x => x.Command == EncodedStoreCommand.Get && x.Key!.EndsWith(key, StringComparison.Ordinal)));
        Assert.IsFalse(calls.Any(x => x.Command == EncodedStoreCommand.Enumerate));
        edit.Name = "edited";
        Assert.AreEqual("row3", (await client.QueryFirstByStorageKeyAsync(key))!.Name);
        calls.Clear();
        var accepted = await client.SaveAsync(edit);
        Assert.AreEqual("edited", accepted.Name);
        // One authoritative read for a stable-key update. For projected records
        // this happens in the host's policy path, for opaque records on the client.
        Assert.AreEqual(1, calls.Count(x => x.Command == EncodedStoreCommand.Get && x.Key!.EndsWith(key, StringComparison.Ordinal)));
        Assert.AreEqual("edited", (await client.QueryFirstByStorageKeyAsync(key))!.Name);
        Assert.IsTrue(await client.ExistsAsync(accepted));
        Assert.IsFalse(calls.Any(x => x.Command is EncodedStoreCommand.Enumerate));
        var refresh = calls.Where(x => x.Command == EncodedStoreCommand.GetMany).ToArray();
        if (projected) Assert.AreEqual(0, refresh.Length);
        else
        {
            var pair = refresh.Single().Keys!;
            Assert.AreEqual(2, pair.Length);
            Assert.IsTrue(pair[0].EndsWith(RepositoryRevisionStore.ClockKey, StringComparison.Ordinal));
            Assert.IsTrue(pair[1].EndsWith(key, StringComparison.Ordinal));
        }
        Assert.IsTrue(calls.Where(x => x.Command == EncodedStoreCommand.Get).All(x =>
            x.Key!.EndsWith(RepositoryRevisionStore.ClockKey, StringComparison.Ordinal) || x.Key.EndsWith(key, StringComparison.Ordinal)));
        Volatile.Write(ref allow, false);
        await Rejected(RemoteErrorCode.Unauthorized, async () => await client.QueryFirstByStorageKeyAsync(key));
        Volatile.Write(ref allow, true);
        await using var other = new TcpRepository<IRemotePerson>(KeyedOptions(host, projected, "parent-b"));
        Assert.IsNull(await other.QueryFirstByStorageKeyAsync(key));
        Assert.IsFalse(await other.ExistsAsync(accepted));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Keyed_RefreshesAnotherWritersChangesAndReadsTheLatestConflictUnderANewLease(bool projected)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var setup = HostOptions(store);
        await using var host = await TcpStoreHost.StartAsync(setup with
        {
            Stores = projected ? [ProfileRegistration(store)] : setup.Stores,
            Limits = new() { MaximumPageItems = 1 }
        });
        await using var first = new TcpRepository<IRemotePerson>(KeyedOptions(host, projected));
        await using var second = new TcpRepository<IRemotePerson>(KeyedOptions(host, projected));
        var original = await first.SaveAsync(new RemotePerson { Name = "initial" });
        var key = original.Envelope!.EnvelopeCacheKey;
        var stale = (await second.QueryFirstByStorageKeyAsync(key))!;
        original.Name = "changed";
        var updated = await first.SaveAsync(original);
        var conflict = await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(
            async () => await second.SaveAsync(stale));
        Assert.AreEqual(updated.Envelope!.RevisionTimestampUtcMicroseconds, conflict.CurrentRevision);
        updated.Name = "newest";
        updated = await first.SaveAsync(updated);
        Assert.AreEqual("newest", (await conflict.ReadCurrentAsync())!.Name);
        Assert.AreEqual("newest", (await second.QueryFirstByStorageKeyAsync(key))!.Name);
        Assert.IsTrue(await first.DeleteAsync(updated));
        Assert.IsNull(await second.QueryFirstByStorageKeyAsync(key));
        Assert.IsFalse(await second.ExistsAsync(stale));
        await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(async () => await second.SaveAsync(stale));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Keyed_ExternalInsertsAndResizesStillCountAgainstTheWholeSnapshot(bool projected)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = projected ? await RecordHost(store) : await Host(store);
        await using var client = new TcpRepository<IRemotePerson>(KeyedOptions(host, projected) with
            { MaximumSnapshotRecords = 2, MaximumSnapshotBytes = 4096 });
        await using var other = new TcpRepository<IRemotePerson>(KeyedOptions(host, projected));
        var row = await other.SaveAsync(new RemotePerson { Name = "start" });
        var key = row.Envelope!.EnvelopeCacheKey;
        var target = (await client.QueryFirstByStorageKeyAsync(key))!;
        var second = await other.SaveAsync(new RemotePerson { Name = "other" });
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await client.SaveAsync(new RemotePerson { Name = "too many" }));
        second.Name = new string('x', 8192);
        second = await other.SaveAsync(second);
        target.Name = "forbidden";
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await client.SaveAsync(target));
        Assert.AreEqual("start", (await other.QueryFirstByStorageKeyAsync(key))!.Name);
        Assert.IsTrue(await other.DeleteAsync(second));
        Assert.AreEqual("start", (await client.QueryFirstByStorageKeyAsync(key))!.Name);
        var replacement = await client.SaveAsync(new RemotePerson { Name = "replacement" });
        Assert.IsTrue(await client.ExistsAsync(replacement));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Keyed_ExpiredHistoryRebuildsOnceAndThenUsesPointReads(bool projected)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root, retainedChangeCount: 3);
        var adapter = new RecordTestStore(store);
        await using var host = projected ? await RecordHost(adapter) : await Host(adapter);
        await using var client = new TcpRepository<IRemotePerson>(KeyedOptions(host, projected));
        await using var writer = new TcpRepository<IRemotePerson>(KeyedOptions(host, projected));
        var original = await writer.SaveAsync(new RemotePerson { Name = "first" });
        var key = original.Envelope!.EnvelopeCacheKey;
        await client.InitializeAsync();
        original.Name = "changed";
        await writer.SaveAsync(original);
        await writer.SaveAsync(new RemotePerson { Name = "later" });
        var pages = 0;
        adapter.Completed = request =>
        {
            if (request.Command == EncodedStoreCommand.Enumerate) Interlocked.Increment(ref pages);
        };
        Assert.AreEqual("changed", (await client.QueryFirstByStorageKeyAsync(key))!.Name);
        Assert.AreEqual(1, pages);
        Assert.AreEqual("changed", (await client.QueryFirstByStorageKeyAsync(key))!.Name);
        Assert.AreEqual(1, pages);
    }

    internal sealed class SameLogicalKey : IEnvelopeStorageIdentityFactory<IRemotePerson>
    {
        public StorageObjectCardinality ObjectCardinality => StorageObjectCardinality.Multiple;
        public void InitEnvelope(IObjectEnvelope<IRemotePerson> envelope)
        {
            if (string.IsNullOrWhiteSpace(envelope.EnvelopeCacheKey)) envelope.InitializeStorageKey("order-6");
            envelope.Location = envelope.EnvelopeCacheKey;
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Keyed_MultiplePreservesSuffixOrderAndFillsAnExternalDeletionWithoutDuplicates(bool projected)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = projected ? await RecordHost(store) : await Host(store);
        var options = KeyedOptions(host, projected) with { StorageIdentityFactory = new SameLogicalKey() };
        await using var first = new TcpRepository<IRemotePerson>(options);
        await using var second = new TcpRepository<IRemotePerson>(options);
        var saved = await first.SaveManyAsync(Enumerable.Range(0, 12).Select(i => new RemotePerson { Name = i.ToString() }));
        Assert.AreEqual("order-6-0", saved[0].Envelope!.EnvelopeCacheKey);
        await second.InitializeAsync();
        var group = new List<string>();
        await foreach (var item in second.QueryManyByStorageKeyAsync("order-6")) group.Add(item.Name);
        CollectionAssert.AreEqual(new[] { "0", "1", "10", "11", "2", "3", "4", "5", "6", "7", "8", "9" }, group);
        Assert.IsNull(await second.QueryFirstByStorageKeyAsync("order"));
        Assert.AreEqual("6", (await second.QueryFirstByStorageKeyAsync("order-6-6"))!.Name);
        Assert.IsTrue(await first.DeleteAsync(saved[6]));
        Assert.IsFalse(await second.ExistsAsync(saved[6]));
        Assert.IsTrue(await second.ExistsAsync(saved[7]));
        var next = await second.SaveManyAsync([new RemotePerson { Name = "reuse" }, new RemotePerson { Name = "extra" }]);
        Assert.AreEqual("order-6-6", next[0].Envelope!.EnvelopeCacheKey);
        Assert.AreEqual("order-6-12", next[1].Envelope!.EnvelopeCacheKey);
        Assert.AreEqual("reuse", (await first.QueryFirstByStorageKeyAsync("order-6-6"))!.Name);
    }
}
