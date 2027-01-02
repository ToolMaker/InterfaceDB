// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Managed;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private sealed class ComposedLinkGrant : IRelationshipAccessPolicy
    {
        public ValueTask<RelationshipAccess?> AuthorizeAsync(RelationshipDefinition relationship, CancellationToken token)
            => ValueTask.FromResult<RelationshipAccess?>(new("parent-a"));
    }

    [TestMethod]
    [DataRow(RepositoryReadPreference.LocalFirst)]
    [DataRow(RepositoryReadPreference.RemoteFirst)]
    public async Task ComposedRelationshipUsesTheSelectedApplicationViewAndRechecksItsIdentity(RepositoryReadPreference mode)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        await using var host = await Host(store);
        var tokens = new SwitchingTokenProvider(Token("parent-a"));
        var options = Options(host, tokens.Token);
        await using var remote = new TcpRepository<IRemotePerson>(options with
        {
            Connection = options.Connection with { TokenProvider = tokens }
        });
        await using var cache = Cache("links");
        await using var composed = Compose(cache, remote, mode);
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IRepository<IRemotePerson>>("people", composed);
        services.AddSegmentCoreRepository<IRemotePerson>(new CacheConfig(Path.Combine(_root, "archive"), "archive"),
            runtimeTypeAllowlist: new(typeof(RemotePerson)));
        services.AddRelationship<IRemotePerson, IRemotePerson, string>("person", "people", "archive",
            left => left.Name, right => right.Name, new() { AllowRemoteSnapshots = true });
        services.AddKeyedSingleton<IRelationshipAccessPolicy>("person", new ComposedLinkGrant());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider;
        await db.GetRequiredKeyedService<IRepository<IRemotePerson>>("archive").SaveAsync(new RemotePerson { Name = "one" });
        var link = db.GetRequiredKeyedService<IRelationship<IRemotePerson, IRemotePerson, string>>("person");
        await composed.SaveAsync(new RemotePerson { Name = "one", Score = 7 });
        var match = await link.WhereRelatedAsync().SingleAsync();
        Assert.AreEqual(7, match.Score);
        Assert.IsTrue(await composed.DeleteAsync(match));
        Assert.IsEmpty(await link.JoinAsync().ToListAsync());
        tokens.Token = Token("parent-b");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await link.ExplainAsync());
    }

    [TestMethod]
    [DataRow(RepositoryReadPreference.LocalFirst)]
    [DataRow(RepositoryReadPreference.RemoteFirst)]
    public async Task CompositionSearchUsesOnlyLiveRowsAndRetainsLazyReads(RepositoryReadPreference mode)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        await using var host = await Host(store);
        var tokens = new SwitchingTokenProvider(Token("parent-a"));
        var model = new CompositionModel();
        var counter = new CompositionCodec();
        var config = new SearchConfig(Path.Combine(_root, "cache"));
        await using var remote = new TcpRepository<ISyncStory>(new()
        {
            Contract = config, RuntimeTypes = new(typeof(SyncStory)),
            Connection = Options(host, tokens.Token).Connection with { TokenProvider = tokens },
            Encryptor = new AesGcmEncryptor(new SerializerKey()), Embeddings = model
        });
        var local = new ServiceCollection().AddSingleton<ITextEmbeddingProvider>(model)
            .AddSingleton<IStorageCompressor>(counter);
        local.AddSegmentCoreRepository(config, encryptor: new AesGcmEncryptor(new SerializerKey()),
            runtimeTypeAllowlist: new(typeof(SyncStory)));
        await using var cache = local.BuildServiceProvider();
        var db = cache.GetRequiredKeyedService<IRepository<ISyncStory>>("stories");
        await using var repo = new ResilientRepository<ISyncStory>(db, remote, new SyncStoryMapper(),
            new ResilientRepositoryOptions<ISyncStory>
            {
                DatasetId = "story", ReadPreference = mode, CacheScope = "parent-a",
                EnableBackgroundSynchronization = false, IsUnavailableException = TcpRepositoryAvailability.IsUnavailable,
                IsEndpointWideFailureException = TcpRepositoryAvailability.IsUnavailable
            });
        var text = string.Concat(Enumerable.Repeat("rabbit forest ", 100));
        await repo.SaveAsync(new SyncStory { Key = "one", Text = text });
        await repo.SaveAsync(new SyncStory { Key = "two", Text = "lake" });
        var synced = await repo.SynchronizeAsync();
        Assert.IsTrue(synced.IsSuccessful, FailureText(synced));
        var query = new MultiIndexQuery<ISyncStory>().FullText(x => x.Text, "rabbit")
            .Vector(x => x.Text, "bunny", 1).Exact(x => x.Key, "one");
        var results = await repo.SearchIndexesAsync(query).ToGroupsAsync();
        Assert.AreEqual(3, results.Combined.Single().Matches.Count);
        var calls = model.Count;
        var opened = counter.Count;
        results = await repo.SearchIndexesAsync(query).ToGroupsAsync();
        Assert.AreSame(results.FullText.Single(), results.Exact.Single());
        var match = results.Vector.Single().Entity;
        Assert.AreEqual("one", match.Key);
        Assert.IsNull(match.Envelope!.ExtensionMetadata);
        Assert.IsEmpty(match.Envelope.EncryptedFields);
        Assert.AreEqual(calls + 1, model.Count, "A synchronized index should reuse document vectors.");
        Assert.AreEqual(opened, counter.Count, "A title-only read should leave the body closed.");
        Assert.AreEqual(text, match.Text);
        Assert.AreEqual(opened + 1, counter.Count);
        match.Text = "uncommitted edit";
        Assert.IsEmpty(match.Envelope.EncryptedFields);
        Assert.AreEqual("one", (await repo.SearchIndexesAsync(query).ToGroupsAsync()).Vector.Single().Entity.Key);
        Assert.IsTrue(await repo.DeleteAsync(match));
        var after = await repo.SearchIndexesAsync(query).ToGroupsAsync();
        Assert.IsEmpty(after.Exact);
        Assert.IsEmpty(after.FullText);
        Assert.AreEqual("two", after.Vector.Single().Entity.Key, "A tombstone occupied the only vector slot.");
        Assert.IsEmpty(after.ToSingleCollection(exclude: SearchIndexMode.Vector));
        Assert.AreSame(after.Vector.Single().Entity, after.ToDictionary().Single().Value);
        var selected = await repo.SearchIndexesAsync(query).ToDictionaryAsync(x => x.Key, include: SearchIndexMode.Vector);
        Assert.AreEqual("two", selected.Single().Key);
        tokens.Token = Token("parent-b");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await repo.SearchIndexesAsync(query).ToGroupsAsync());
    }

    [TestMethod]
    [DataRow(RepositoryReadPreference.LocalFirst)]
    [DataRow(RepositoryReadPreference.RemoteFirst)]
    public async Task CompositionSearchManagedVersionUsesTheSelectedLease(RepositoryReadPreference mode)
    {
        var port = FreeSetupPort();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        await using var host = await SetupHost(port, store, Setup(provider: "segment-core", mode: mode));
        var options = Options(host, Token("parent-a"));
        var model = ManagedRepositoryModel<IRemotePerson>.FromTcp(options);
        await using var managed = LocalRemoteRepositoryFactory.CreateFromServer(Authority(port), [model], Providers(),
            Path.Combine(_root, "cache"), "parent-a", new PersonMapper());
        await managed.SaveAsync(new RemotePerson { Name = "person", Score = 8 });
        var query = new MultiIndexQuery<IRemotePerson>().Exact(x => x.Name, "person").Exact(x => x.Score, 8);
        var page = await managed.SearchIndexesAsync(query).ToGroupsAsync();
        Assert.AreEqual(2, page.Exact.Single().Matches.Count);
        Assert.AreSame(page.Exact.Single(), page.Combined.Single());
        Assert.AreEqual("person", page.Combined.Single().Entity.Name);
        var matches = await managed.SearchIndexesAsync(query).ToSingleCollectionAsync(include: SearchIndexMode.Exact);
        Assert.AreEqual("person", matches.Single().Name);
        var scores = await managed.SearchIndexesAsync(query).ToDictionaryAsync(x => x.Score);
        Assert.AreEqual("person", scores[8].Name);
    }

    [TestMethod]
    [DataRow(RepositoryReadPreference.LocalFirst)]
    [DataRow(RepositoryReadPreference.RemoteFirst)]
    public async Task CompositionManagedSnapshot_ReleasesLeaseAndKeepsRowsPrivate(RepositoryReadPreference mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        var port = FreeSetupPort();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        await using var host = await SetupHost(port, store, Setup(provider: "segment-core", mode: mode));
        var model = ManagedRepositoryModel<IRemotePerson>.FromTcp(Options(host, Token("parent-a")));
        await using var managed = LocalRemoteRepositoryFactory.CreateFromServer(Authority(port), [model], Providers(),
            Path.Combine(_root, "cache"), "parent-a", new PersonMapper());
        await managed.SaveAsync(new RemotePerson { Name = "first", Score = 8 }, token);
        await managed.SaveAsync(new RemotePerson { Name = "second", Score = 9 }, token);

        await using var rows = managed.QueryManyAsync(x => x.Score >= 8, token).GetAsyncEnumerator();
        Assert.IsTrue(await rows.MoveNextAsync());
        var edited = rows.Current;
        edited.Score = -1;
        // A second operation must be allowed before the first reader completes.
        await managed.SaveAsync(new RemotePerson { Name = "third", Score = 10 }, token);
        Assert.IsTrue(await rows.MoveNextAsync());
        Assert.IsFalse(await rows.MoveNextAsync());
        var current = await managed.SearchManyAsync(x => x.Score >= 8, token).ToListAsync(token);
        CollectionAssert.AreEquivalent(new[] { 8, 9, 10 }, current.Select(x => x.Score).ToArray());
        Assert.AreNotSame(edited, current.Single(x => x.Name == edited.Name));
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface ISyncStory : IStoredContract<ISyncStory>
    {
        [SearchIndex] string Key { get; set; }
#pragma warning disable IDB008 // Verify the authorized local search path for an encrypted cache.
        [CompressedStorageField, EncryptedStorageField(AllowSearchIndex = true, CacheDecryptedString = true)]
        [SearchIndex(SearchIndexMode.FullText | SearchIndexMode.Vector)] string Text { get; set; }
#pragma warning restore IDB008
    }
    public sealed class SyncStory : ISyncStory
    {
        public string Key { get; set; } = "";
        public string Text { get; set; } = "";
        public IObjectEnvelope<ISyncStory>? Envelope { get; private set; }
    }

    private sealed class SyncStoryMapper : IResilientEntityMapper<ISyncStory>
    {
        public string GetStorageKey(ISyncStory entity) => entity.Key;
        public ISyncStory CreateDetachedCopy(ISyncStory source) => new SyncStory { Key = source.Key, Text = source.Text };
        public void CopyValues(ISyncStory source, ISyncStory target) { target.Key = source.Key; target.Text = source.Text; }
    }

    private sealed class CompositionModel : ITextEmbeddingProvider
    {
        internal int Count;
        public EmbeddingModel Model => new("Local", "1", 2);
        public bool SupportsProtectedInput => true;
        public ReadOnlyMemory<float> Embed(string text, CancellationToken token)
        {
            Interlocked.Increment(ref Count);
            return text == "bunny" || text.Contains("rabbit", StringComparison.Ordinal)
                ? new float[] { 1, 0 } : new float[] { 0, 1 };
        }
    }

    private sealed class CompositionCodec : IStorageCompressor
    {
        private readonly GZipStorageCompressor _gzip = new();
        internal int Count;
        public byte CodecId => _gzip.CodecId;
        public byte[] Compress(ReadOnlyMemory<byte> input) => _gzip.Compress(input);
        public void Decompress(ReadOnlyMemory<byte> input, Span<byte> output)
        {
            Interlocked.Increment(ref Count);
            _gzip.Decompress(input, output);
        }
    }

    private sealed record SearchConfig(string DataRoot) : IDbContractConfigDto<ISyncStory>
    {
        public string EnvelopeDICacheKey => "stories";
        public string ContractName => "SyncStory";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => ContractRepositoryType.SegmentCore;
        public StoragePolicy StoragePolicy => new() { RepositoryNotifications = new(), WatchStorageChanges = false };
    }
}
