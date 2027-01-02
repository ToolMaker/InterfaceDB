// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.Serialization;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Repositories.Synchronization;
using InterfaceDB.Security.Encryption;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task Regression_ClockSlot(int n)
    {
        var limits = new TransportLimits { MaximumBatchItems = 2 };
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root, limits: limits);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Limits = limits });
        var connection = Options(host, Token("parent-a")).Connection with { Limits = limits };
        await using (var client = await TcpEncodedEnvelopeStore.ConnectAsync(connection))
        {
            await client.ExecuteAsync(new EncodedStoreRequest { Command = EncodedStoreCommand.ReserveRevisions, PageSize = n });
            var changes = Enumerable.Range(0, n).Select(i => new EncodedMutation("item" + i, [5])).ToArray();
            if (n == 1) Assert.AreEqual(1, (await client.ApplyBatchAsync(changes)).AffectedCount);
            else
            {
                var error = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await client.ApplyBatchAsync(changes));
                Assert.AreEqual(RemoteErrorCode.LimitExceeded, error.Code);
                Assert.IsNull(await client.GetAsync("item0"));
                Assert.IsNull(await client.GetAsync(".idb-remote-repository-clock-v1"));
            }
        }
    }
    [TestMethod]
    public async Task Regression_ServerClockOverBudgetRejectsBeforeCommit()
    {
        var limits = new TransportLimits { MaximumBatchItems = 4, MaximumPayloadBytes = 8192, MaximumFrameBytes = 16384 };
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root, limits: limits);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Limits = limits });
        var connection = Options(host, Token("parent-a")).Connection with { Limits = limits };
        await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(connection);
        await client.ExecuteAsync(new EncodedStoreRequest { Command = EncodedStoreCommand.ReserveRevisions, PageSize = 2 });
        EncodedMutation[] batch = [new("a", new byte[6600]), new("b", new byte[6600])];
        var error = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await client.ApplyBatchAsync(batch));
        Assert.AreEqual(RemoteErrorCode.LimitExceeded, error.Code);
        Assert.IsNull(await client.GetAsync("a"));
        Assert.IsNull(await client.GetAsync(".idb-remote-repository-clock-v1"));
        await client.ApplyBatchAsync([new("c", [8])]);
        Assert.IsNotNull(await client.GetAsync("c"));
    }

    private sealed class CountingEncryptor(IContextualEncryptor inner) : IContextualEncryptor
    {
        public int Encrypted, Decrypted;
        public byte[] Encrypt(ReadOnlySpan<byte> b) => inner.Encrypt(b);
        public byte[] Decrypt(ReadOnlySpan<byte> b) => inner.Decrypt(b);
        public byte[] Encrypt(ReadOnlySpan<byte> b, ReadOnlySpan<byte> c) { Encrypted++; return inner.Encrypt(b, c); }
        public byte[] Decrypt(ReadOnlySpan<byte> b, ReadOnlySpan<byte> c) { Decrypted++; return inner.Decrypt(b, c); }
        public EncryptionDecryptionResult DecryptWithMetadata(ReadOnlySpan<byte> b, ReadOnlySpan<byte> c)
        {
            Decrypted++;
            return inner.DecryptWithMetadata(b, c);
        }
    }

    [TestMethod]
    public async Task Regression_MultipleInsertEncryptsFieldOnceAtFinalKey()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await Host(store);
        var count = new CountingEncryptor(new AesGcmEncryptor(new SerializerKey()));
        await using var repo = new TcpRepository<IRemoteSecret>(new TcpRepositoryOptions<IRemoteSecret>
        {
            Connection = Options(host, Token("parent-a")).Connection,
            Contract = new SecretConfig(), RuntimeTypes = new(typeof(RemoteSecret)),
            Encryptor = count, StorageIdentityFactory = new SecretIdentity()
        });
        var saved = await repo.SaveAsync(new RemoteSecret { Secret = "sample" });
        Assert.AreEqual("same-0", saved.Envelope!.EnvelopeCacheKey);
        Assert.AreEqual(2, count.Encrypted); // one field and one whole envelope
        Assert.AreEqual(0, count.Decrypted);
        Assert.AreEqual("sample", saved.Secret);
    }

    private sealed class CompareMapper : IResilientEntityMapper<IRemoteSecret>
    {
        public string GetStorageKey(IRemoteSecret entity) => "sole-record";
        public IRemoteSecret CreateDetachedCopy(IRemoteSecret entity) => new RemoteSecret { Secret = entity.Secret };
        public void CopyValues(IRemoteSecret source, IRemoteSecret target) => target.Secret = source.Secret;
    }
    private sealed class CompareOptions(string root, string name) : IDbContractConfigDto<IRemoteSecret>
    {
        public ContractRepositoryType RepositoryType => ContractRepositoryType.SegmentCore;
        public StoragePolicy StoragePolicy => new() { DurabilityMode = StorageDurabilityMode.Durable };
        public string EnvelopeDICacheKey => name;
        public string ContractName => "secret";
        public string FileExtension => ".mpk";
        public string? DataRoot => root;
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? ActiveVersion => "1.0.0";
    }
    [TestMethod]
    public async Task Regression_EncryptedConcreteRead()
    {
        var service = new ServiceCollection();
        foreach (var id in new[] { "first", "second" }) service.AddSegmentCoreRepository<IRemoteSecret>(new CompareOptions(Path.Combine(_root, id), id), storageIdentityFactory: new SecretIdentity(), encryptor: new AesGcmEncryptor(new SerializerKey()), runtimeTypeAllowlist: new(typeof(RemoteSecret)));
        await using var provider = service.BuildServiceProvider();
        var local = provider.GetRequiredKeyedService<IRepository<IRemoteSecret>>("first");
        var remote = provider.GetRequiredKeyedService<IRepository<IRemoteSecret>>("second");
        await using var repo = new ResilientRepository<IRemoteSecret>(local, remote, new CompareMapper(), new ResilientRepositoryOptions<IRemoteSecret>
        {
            DatasetId = "review",
            CacheScope = "account",
            ReadPreference = RepositoryReadPreference.LocalFirst,
            EnableBackgroundSynchronization = false
        });
        await repo.SaveAsync(new RemoteSecret { Secret = "sample" });
        var ordinary = await local.QueryManyAsync<RemoteSecret>(static _ => true).FirstOrDefaultAsync(x => x.Secret == "sample");
        var contract = await repo.QueryManyAsync(static _ => true).FirstOrDefaultAsync(x => x.Secret == "sample");
        var typed = await repo.QueryManyAsync<RemoteSecret>(static _ => true).FirstOrDefaultAsync(x => x.Secret == "sample");
        Assert.IsNotNull(ordinary);
        Assert.IsNotNull(contract);
        Assert.IsNotNull(typed);
        typed.Secret = "changed";
        Assert.AreEqual("sample", (await repo.QueryFirstAsync<RemoteSecret>(_ => true))!.Secret);
    }
    private sealed class ReviewStore(IEncodedEnvelopeStore inner) : IEncodedEnvelopeStore
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Commands = new();
        public EncodedStoreCapabilities Capabilities => inner.Capabilities;
        public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken cancellationToken = default)
        {
            var result = await inner.ExecuteAsync(request, cancellationToken);
            Commands.Enqueue($"{request.Command}({result.Records?.Length ?? 0})");
            return result;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    [TestMethod]
    [DataRow(8)]
    [DataRow(32)]
    public async Task Regression_RemoteCommandCount(int n)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        var counter = new ReviewStore(store);
        await using var host = await Host(counter);
        await using var remote = Client(host, "parent-a");
        await remote.SaveManyAsync(Enumerable.Range(0, n).Select(i => (IRemotePerson)new RemotePerson { Name = "p" + i, Score = i }).ToArray());
        await using var cache = Cache("cache");
        await using var repo = Compose(cache, remote, RepositoryReadPreference.RemoteFirst);
        var value = await repo.QuerySingleAsync(x => x.Name == "p0");
        counter.Commands.Clear();
        value.Score = 12;
        await repo.SaveAsync(value);
        Assert.AreEqual(1, counter.Commands.Count(command => command.StartsWith("Enumerate(", StringComparison.Ordinal)));
        counter.Commands.Clear();
        var result = await repo.QuerySingleAsync(x => x.Name == "p0");
        Assert.AreEqual(12, result.Score);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Regression_RemoteFirstFilter(bool pure)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        await using var host = await Host(store);
        await using var remote = Client(host, "parent-a");
        await Seed(remote, "p", 0);
        await using var cache = Cache("cache");
        await using var repo = Compose(cache, remote, RepositoryReadPreference.RemoteFirst);
        Assert.IsTrue((await repo.SynchronizeAsync()).IsSuccessful);
        var value = await remote.QuerySingleAsync(_ => true);
        value.Score = 2;
        await remote.SaveAsync(value);
        var seen = new List<int>();
        Func<int, bool> observe = score => { seen.Add(score); return score == 2; };
        var got = pure ? await repo.QueryFirstAsync(r => 10 / r.Score > 0) : await repo.QueryFirstAsync(r => observe(r.Score));
        Assert.AreEqual(2, got!.Score);
        if (!pure) CollectionAssert.AreEqual(new[] { 2 }, seen);
    }
    [TestMethod]
    public async Task Regression_DisjointCapacity()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        await using var host = await Host(store);
        await using var remote = Client(host, "parent-a");
        await using var cache = Cache("cache");
        await using var repo = new ResilientRepository<IRemotePerson>(Local(cache), remote, new PersonMapper(), new ResilientRepositoryOptions<IRemotePerson>
        {
            DatasetId = "people",
            CacheScope = "parent-a",
            ReadPreference = RepositoryReadPreference.LocalFirst,
            EnableBackgroundSynchronization = false,
            MaximumSynchronizationScanItems = 1
        });
        await repo.SaveAsync(new RemotePerson { Name = "local", Score = 5 });
        await Seed(remote, "remote", 6);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var sync = await repo.SynchronizeAsync();
            Assert.IsFalse(sync.IsSuccessful);
            Assert.AreEqual(0, sync.PeerCommits);
            Assert.AreEqual(0, sync.Acknowledgements);
            Assert.AreEqual(0, sync.PreferredRefreshes);
        }
        int l = 0, r = 0;
        await foreach (var _ in Local(cache).QueryManyAsync(_ => true)) l++;
        await foreach (var _ in remote.QueryManyAsync(_ => true)) r++;
        Assert.AreEqual(1, l);
        Assert.AreEqual(1, r);
        Assert.AreEqual(5, (await Local(cache).QuerySingleAsync(_ => true)).Score);
        Assert.AreEqual(5, (await repo.QueryFirstByStorageKeyAsync("local"))!.Score);
        Assert.AreEqual(6, (await remote.QuerySingleAsync(_ => true)).Score);
    }
    [TestMethod]
    public async Task Regression_ReopenRequiresRefreshAfterRemoteDispatch()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        await using var host = await Host(store);
        await using var remote = Client(host, "parent-a");
        await Seed(remote, "p", 1);
        ResilientRepositoryOptions<IRemotePerson> Options() => new()
        {
            DatasetId = "people", CacheScope = "parent-a", EnableBackgroundSynchronization = false,
            ReadPreference = RepositoryReadPreference.RemoteFirst,
            RefreshGuard = new FileRepositoryRefreshGuard(Path.Combine(_root, "markers"))
        };
        await using (var cache = Cache("cache"))
        await using (var repo = new ResilientRepository<IRemotePerson>(Local(cache), remote, new PersonMapper(), Options()))
        {
            var record = await repo.QuerySingleAsync(_ => true);
            record.Score = 2;
            await repo.SaveAsync(record);
        }
        await host.DisposeAsync();
        await using var reopened = Cache("cache");
        await using var replay = new ResilientRepository<IRemotePerson>(Local(reopened), remote, new PersonMapper(), Options());
        await Assert.ThrowsAsync<Exception>(async () => await replay.QueryFirstAsync(_ => true));
        Assert.IsTrue(replay.Connection.IsDowntime);
    }

    [TestMethod]
    public async Task Regression_SessionGuardOnCacheHit()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        await using var host = await Host(store);
        await using var remote = Client(host, "parent-a");
        await using var cache = Cache("cache");
        bool allowed = true, seen = false;
        await using var repo = new ResilientRepository<IRemotePerson>(Local(cache), remote, new PersonMapper(), new ResilientRepositoryOptions<IRemotePerson>
        {
            DatasetId = "people",
            CacheScope = "parent-a",
            ReadPreference = RepositoryReadPreference.LocalFirst,
            EnableBackgroundSynchronization = false,
            ValidateAccessAsync = _ => allowed ? ValueTask.CompletedTask : ValueTask.FromException(new UnauthorizedAccessException())
        });
        await repo.SaveAsync(new RemotePerson { Name = "local", Score = 1 });
        Assert.IsNotNull(await repo.QueryFirstAsync(x => x.Score == 1));
        allowed = false;
        Func<bool> observe = () => seen = true;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await repo.QueryFirstAsync(_ => observe()));
        Assert.IsFalse(seen);
    }
    [TestMethod]
    [DataRow(0, false)]
    [DataRow(1, false)]
    [DataRow(2, false)]
    [DataRow(0, true)]
    [DataRow(1, true)]
    [DataRow(2, true)]
    public async Task Regression_Subtypes(int engine, bool reopen)
    {
        var services = new ServiceCollection();
        var config = new ReviewContractConfig(Path.Combine(_root, "db"), engine == 0, engine == 2);
        if (engine == 2) services.AddAtlasCoreRepository<IReviewRecord>(config, runtimeTypeAllowlist: new(typeof(ScoredReviewRecord)));
        else if (engine == 0) services.AddFileRepository<IReviewRecord>(config);
        else services.AddSegmentCoreRepository<IReviewRecord>(config, runtimeTypeAllowlist: new(typeof(ScoredReviewRecord)));
        if (reopen)
        {
            await using var initial = services.BuildServiceProvider();
            var writer = initial.GetRequiredKeyedService<IRepository<IReviewRecord>>("review");
            await writer.InitializeAsync();
            await writer.SaveAsync(new ScoredReviewRecord { Score = 2, Points = 2 });
        }
        await using var provider = services.BuildServiceProvider();
        var repo = provider.GetRequiredKeyedService<IRepository<IReviewRecord>>("review");
        await repo.InitializeAsync();
        if (!reopen) await repo.SaveAsync(new ScoredReviewRecord { Score = 2, Points = 2 });
        var baseline = await repo.QuerySingleAsync(x => x.Score == 2);
        Assert.IsTrue(baseline is IScoredReview { Points: 2 });
        var concrete = await repo.SearchFirstAsync<ScoredReviewRecord>(x => x.Points == 2);
        Assert.AreEqual(2, concrete?.Points);
        var first = await repo.QueryFirstAsync<IScoredReview>(x => x.Points == 2);
        var second = await repo.SearchFirstAsync<IScoredReview>(x => x.Points == 2);
        Assert.AreEqual(2, second?.Points, "Typed search must include implementations of the requested interface.");
        Assert.AreEqual(2, first?.Points, "The typed predicate scan must find the same item.");
    }
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Regression_GuardedLookup(bool supplied)
    {
        var services = new ServiceCollection();
        var config = new ReviewContractConfig(Path.Combine(_root, "db"), false);
        services.AddSegmentCoreRepository<IReviewRecord>(config, runtimeTypeAllowlist: new(typeof(ScoredReviewRecord)));
        await using var provider = services.BuildServiceProvider();
        var repo = provider.GetRequiredKeyedService<IRepository<IReviewRecord>>("review");
        await repo.InitializeAsync();
        await repo.SaveAsync(new ScoredReviewRecord { Score = 2 });
        int? optional = supplied ? 2 : null;
        var expected = await repo.QueryFirstAsync(x => optional.HasValue && x.Score == optional.Value);
        var result = await repo.SearchFirstAsync(x => optional.HasValue && x.Score == optional.Value);
        Assert.AreEqual(expected?.Score, result?.Score);
    }
}
[StorageScope(VersionTag = "1.0.0"), SearchIndex]
public interface IReviewRecord : IStoredContract<IReviewRecord> { int Score { get; set; } }
[SearchIndex]
public interface IScoredReview : IReviewRecord { int Points { get; set; } }
public sealed class ScoredReviewRecord : IScoredReview
{
    [SearchIndex] public int Points { get; set; }
    public int Score { get; set; }
    [IgnoreDataMember] public IObjectEnvelope<IReviewRecord>? Envelope { get; set; }
}
public sealed class ReviewContractConfig(string root, bool file, bool atlas = false) : IDbContractConfigDto<IReviewRecord>
{
    public string EnvelopeDICacheKey => "review";
    public string ContractName => "Review";
    public string FileExtension => ".mpk";
    public string? ImplementationsPath => null; public string? ContractPath => null; public string? MigrationsPath => null; public string? DataRoot => root;
    public string? ActiveVersion => "1.0.0";
    public ContractRepositoryType RepositoryType => atlas ? ContractRepositoryType.AtlasCore : file ? ContractRepositoryType.FileSystem : ContractRepositoryType.SegmentCore;
    public StoragePolicy? StoragePolicy => new() { WatchStorageChanges = false, HydrateOnInitialize = false };
}
