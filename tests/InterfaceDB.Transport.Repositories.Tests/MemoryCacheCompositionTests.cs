// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    public async Task LocalFirstMemory_PushesBetweenIndependentCachesWithoutExposingOtherAccounts()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        await using var host = await Host(store);
        await using var remoteA = Client(host, "parent-a");
        await using var remoteB = Client(host, "parent-a");
        await using var otherAccount = Client(host, "parent-b");
        await otherAccount.SaveAsync(new RemotePerson { Name = "same", Score = 90 });

        await using var cacheA = MemoryCacheWithBacking("first");
        await using var cacheB = MemoryCacheWithBacking("second");
        await using var first = Compose(cacheA, remoteA, RepositoryReadPreference.LocalFirst, background: true);
        await using var second = Compose(cacheB, remoteB, RepositoryReadPreference.LocalFirst, background: true);
        await first.InitializeAsync();
        await second.InitializeAsync();
        Assert.IsNull(await Local(cacheA).QueryFirstAsync(_ => true));
        Assert.IsNull(await Local(cacheB).QueryFirstAsync(_ => true));

        // Observe the local stores directly. A read through the composite could fetch a missing
        // record on demand and make a broken subscription look healthy.
        await first.SaveAsync(new RemotePerson { Name = "same", Score = 1 });
        await Until(async () => (await Local(cacheB).SearchFirstAsync(x => x.Name == "same"))?.Score == 1);
        var edit = await second.QuerySingleAsync(x => x.Name == "same");
        edit.Score = 2;
        await second.SaveAsync(edit);
        await Until(async () => (await Local(cacheA).SearchFirstAsync(x => x.Score == 2))?.Name == "same");
        Assert.IsNull(await Local(cacheA).SearchFirstAsync(x => x.Score == 1));
        var disk = cacheA.GetRequiredKeyedService<IRepository<IRemotePerson>>("disk");
        Assert.AreEqual(2, (await disk.QuerySingleAsync(x => x.Name == "same")).Score);

        await first.DeleteAsync(await first.QuerySingleAsync(x => x.Name == "same"));
        await Until(async () => await second.QueryFirstAsync(x => x.Name == "same") is null);
        Assert.AreEqual(90, (await otherAccount.QuerySingleAsync(x => x.Name == "same")).Score);
    }

    [TestMethod]
    [DataRow(RepositoryReadPreference.LocalFirst)]
    [DataRow(RepositoryReadPreference.RemoteFirst)]
    public async Task LocalFirstMemory_Composition_StableSnapshotReadsOneRecordAndRejectsChangedAccount(RepositoryReadPreference mode)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        await using var host = await Host(store);
        var tokens = new SwitchingTokenProvider(Token("parent-a"));
        var options = Options(host, tokens.Token);
        await using var remote = new TcpRepository<IRemotePerson>(options with
        { Connection = options.Connection with { TokenProvider = tokens } });
        foreach (var name in new[] { "one", "two", "three", "four", "five" }) await Seed(remote, name, 1);
        var counter = new MarkerSerializer(useMarker: false);
        await using var cache = MemoryCacheWithBacking("counted", counter);
        await using var db = Compose(cache, remote, mode);
        Assert.IsTrue((await db.SynchronizeAsync()).IsSuccessful);
        int before = counter.Reads;
        var hit = await db.QueryFirstByStorageKeyAsync("three");
        Assert.AreEqual(1, hit!.Score);
        Assert.AreEqual(1, counter.Reads - before, "A current key directory should read one memory record.");
        hit.Score = 9;
        before = counter.Reads;
        var exact = await db.SearchFirstAsync(x => x.Name == "three");
        Assert.AreEqual(1, exact!.Score);
        Assert.AreEqual(1, counter.Reads - before, "An isolated indexed hit should read one memory record.");
        await Seed(remote, "six", 6);
        Assert.AreEqual(6, (await db.QueryFirstByStorageKeyAsync("six"))!.Score);
        tokens.Token = Token("parent-b");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await db.QueryFirstByStorageKeyAsync("three"));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await db.SearchFirstAsync(x => x.Name == "three"));
    }

    [TestMethod]
    public async Task LocalFirstMemory_Composition_RejectsAnUnownedRowAfterSnapshotChanged()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        await using var host = await Host(store);
        await using var remote = Client(host, "parent-a");
        await Seed(remote, "approved", 1);
        await using var cache = MemoryCacheWithBacking("changed");
        await using var db = Compose(cache, remote, RepositoryReadPreference.LocalFirst);
        Assert.IsTrue((await db.SynchronizeAsync()).IsSuccessful);
        Assert.AreEqual(1, (await db.QueryFirstByStorageKeyAsync("approved"))!.Score);
        var local = Local(cache);
        var before = ((IRepositoryReadProfile)local).MemorySnapshotId;
        Assert.IsNotNull(before);
        // Deliberately violate exclusive ownership. The old directory is no longer proof that
        // the cache belongs to this account, even when the requested record itself is unchanged.
        await local.SaveAsync(new RemotePerson { Name = "unowned", Score = 99 });
        Assert.AreNotEqual(before, ((IRepositoryReadProfile)local).MemorySnapshotId);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await db.QueryFirstByStorageKeyAsync("approved"));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await db.SearchFirstAsync(x => x.Name == "approved"));
    }

    private ServiceProvider MemoryCacheWithBacking(string name, MarkerSerializer? counter = null)
    {
        var services = new ServiceCollection();
        var config = new CacheConfig(Path.Combine(_root, name), "disk");
        services.AddSegmentCoreRepository<IRemotePerson>(config, runtimeTypeAllowlist: new(typeof(RemotePerson)));
        if (counter is not null) services.AddKeyedSingleton<IObjectSerializer<IRemotePerson>>("cache", counter);
        services.AddMemoryRepository<IRemotePerson>("cache", new MemoryRepositoryOptions
        {
            Mode = MemoryWriteMode.WriteThrough, BackingRepositories = ["disk"]
        }, config.StoragePolicy, runtimeTypeAllowlist: new(typeof(RemotePerson)));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
