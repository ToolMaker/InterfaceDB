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
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using InterfaceDB.Serialization.Protobuf;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private static readonly string RemoteForest = string.Concat(Enumerable.Repeat("rabbit in the forest ", 80));

    [TestMethod]
    public async Task MultiIndexTcpRequiredFilterDenialStopsBeforeClientSelection()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var contract = new TestNoteConfig<IRemoteText>();
        var codec = new BinaryObjectSerializer<IRemoteText>(runtimeTypeAllowlist: new(typeof(RemoteText)));
        var clientPolicy = new FieldAccess { Allowed = 6 };
        var serverPolicy = new FieldAccess { Allowed = 1 };
        var registration = new TcpStoreRegistration("people", Manifest(), store)
            .WithServerSearch(contract, codec, new TcpSearchOptions { QueryAccessPolicy = serverPolicy });
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [registration] });
        var model = new TextFixture();
        await using var reader = new TcpRepository<IRemoteText>(new TcpRepositoryOptions<IRemoteText>
        {
            Connection = Options(host, Token("parent-a")).Connection, Contract = contract,
            RuntimeTypes = new(typeof(RemoteText)), Embeddings = model, QueryAccessPolicy = clientPolicy
        });
        await reader.SaveAsync(new RemoteText { Title = "A", Body = RemoteForest });
        var query = new MultiIndexQuery<IRemoteText>().Vector(x => x.Body, "woods", 1)
            .FullText(x => x.Body, "forest").Where(x => x.Title == "A");
        var found = await reader.SearchIndexesAsync(query).ToGroupsAsync();
        Assert.AreEqual("A", found.Vector.Single().Entity.Title);
        CollectionAssert.AreEquivalent(new[] { QueryAccessOperation.Filter, QueryAccessOperation.FullText,
            QueryAccessOperation.Vector }, clientPolicy.Requests.Select(r => r.Operation).ToArray());
        var check = serverPolicy.Requests.Single();
        Assert.AreEqual(nameof(IRemoteText.Title), check.PropertyPath);
        Assert.AreEqual(QueryAccessOperation.Filter, check.Operation);

        var count = model.Count;
        await Rejected(RemoteErrorCode.Unauthorized, async () =>
            await reader.SearchIndexesAsync(query).ToGroupsAsync());
        Assert.HasCount(2, serverPolicy.Requests);
        Assert.AreEqual(count, model.Count, "A denial must never fall back to a client snapshot.");
    }

    private sealed class RequireIndexFeatures(IPropertyIndexFactory factory) : IPropertyIndexFactory
    {
        public IPropertyIndex Create(Type valueType, IndexFeatures features)
            => features == IndexFeatures.None ? throw new NotSupportedException("A feature is required.")
                : factory.Create(valueType, features);
    }

    [TestMethod]
    public async Task MultiIndexTcpTemporaryPostingsKeepAllClausesAndPrefixLimits()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var contract = new TestNoteConfig<IRemoteText>();
        var codec = new BinaryObjectSerializer<IRemoteText>(runtimeTypeAllowlist: new(typeof(RemoteText)));
        var registration = new TcpStoreRegistration("people", Manifest(), store).WithServerSearch(contract, codec);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [registration] });
        var options = new TcpRepositoryOptions<IRemoteText>
        {
            Connection = Options(host, Token("parent-a")).Connection with { Limits = new() { MaximumPageItems = 2 } },
            Contract = contract, RuntimeTypes = new(typeof(RemoteText))
        };
        var factory = new SearchFactoryProbe();
        await using var services = new ServiceCollection()
            .AddKeyedSingleton<IPropertyIndexFactory>("words", new RequireIndexFeatures(factory))
            .AddTcpRepository(options, "words").BuildServiceProvider();
        var reader = services.GetRequiredKeyedService<IRepository<IRemoteText>>("words");
        await using var snapshot = new TcpRepository<IRemoteText>(options with { UseServerSearch = false });
        await snapshot.SaveManyAsync([new RemoteText { Title = "A", Body = "Café café castle trail" },
            new RemoteText { Title = "B", Body = "blue river" }, new RemoteText { Title = "C", Body = "elsewhere" },
            new RemoteText { Title = "hidden", Body = "blue trail" }]);
        var exact = new MultiIndexQuery<IRemoteText>().FullText(x => x.Body, "cafe\u0301 TRAIL")
            .FullText(x => x.Body, "blue absent", WordMatch.Any).Exact(x => x.Title, "C")
            .Where(x => x.Title != "hidden");
        var result = await reader.SearchIndexesAsync(exact).ToGroupsAsync();
        CollectionAssert.AreEqual(new[] { "A", "B", "C" }, result.Combined.Select(r => r.Entity.Title).ToArray());
        Assert.IsTrue(factory.Created.Any(p => p.Features == IndexFeatures.Exact));
        Assert.IsTrue(factory.Created.Any(p => p.Features == IndexFeatures.Prefix));
        Assert.IsFalse(factory.Created.Any(p => p.Features.HasFlag(IndexFeatures.Exact | IndexFeatures.Prefix)));

        // A prefix anywhere on the same property needs its complete vocabulary.
        foreach (var query in new[] { exact, exact.FullText(x => x.Body, "ca*"),
            new MultiIndexQuery<IRemoteText>().FullText(x => x.Body, "ri*").FullText(x => x.Body, "trail")
                .Where(x => x.Title != "hidden") })
        {
            var expected = (await snapshot.SearchIndexesAsync(query).ToGroupsAsync()).Combined;
            var actual = (await reader.SearchIndexesAsync(query).ToGroupsAsync()).Combined;
            Assert.AreEqual(expected.Count, actual.Count);
            for (int i = 0; i < expected.Count; i++)
            {
                Assert.AreEqual(expected[i].Entity.Title, actual[i].Entity.Title);
                CollectionAssert.AreEqual(expected[i].Matches.ToArray(), actual[i].Matches.ToArray());
            }
        }
        var bounded = new MultiIndexQuery<IRemoteText> { MaximumCandidates = 1, Limit = 1 }
            .FullText(x => x.Body, "ca*").Where(x => x.Title == "A");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await reader.SearchIndexesAsync(bounded).ToGroupsAsync());
    }

    [TestMethod]
    public async Task MultiIndexTcpDirectNarrowsByRequiredFilterBeforeLocalTopK()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var config = new TestNoteConfig<IRemoteText>();
        var codec = new BinaryObjectSerializer<IRemoteText>(runtimeTypeAllowlist: new(typeof(RemoteText)));
        var registration = new TcpStoreRegistration("people", Manifest(), store)
            .WithServerSearch(config, codec, new TcpSearchOptions { UseScalarEnvelopeReads = true });
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [registration] });
        var model = new TextFixture();
        var options = new TcpRepositoryOptions<IRemoteText>
        {
            Connection = Options(host, Token("parent-a")).Connection,
            Contract = config, RuntimeTypes = new(typeof(RemoteText)), Embeddings = model
        };
        await using var reader = new TcpRepository<IRemoteText>(options);
        await reader.SaveManyAsync([new RemoteText { Title = "A", Body = RemoteForest },
            new RemoteText { Title = "B", Body = "forest" }, new RemoteText { Title = "C", Body = "lake" }]);

        // Only B fits the snapshot budget. A is closer to the query vector.
        var branches = new MultiIndexQuery<IRemoteText> { MaximumCandidates = 1, Limit = 1 }
            .Vector(x => x.Body, "woods", 1).FullText(x => x.Body, "forest");
        var selected = "C";
        var query = branches.Where(x => x.Title == selected);
        var stream = reader.SearchIndexesAsync(query);
        selected = "B";
        model.OnEmbed = () => selected = "A";
        var first = await stream.ToGroupsAsync();
        Assert.AreEqual("B", first.Vector.Single().Entity.Title);
        Assert.AreSame(first.FullText.Single(), first.Vector.Single());
        model.OnEmbed = null;
        Assert.AreEqual("A", (await stream.ToGroupsAsync()).Vector.Single().Entity.Title);

        // A residual can reject the candidate. An OR with a local-only getter
        // cannot safely discard the records matching the other branch.
        var local = new RemoteText { Title = "A" };
        var residual = branches.Where(x => x.Title == "B" && x.Title == local.Title);
        Assert.IsEmpty((await reader.SearchIndexesAsync(residual).ToGroupsAsync()).Combined);
        var either = (branches with { MaximumCandidates = 3 }).Where(x => x.Title == "B" || x.Title == local.Title);
        Assert.AreEqual("A", (await reader.SearchIndexesAsync(either).ToGroupsAsync()).Vector.Single().Entity.Title);

        await using var snapshot = new TcpRepository<IRemoteText>(options with { UseServerSearch = false });
        selected = "B";
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await snapshot.SearchIndexesAsync(query).ToGroupsAsync());
        var full = await snapshot.SearchIndexesAsync(query with { MaximumCandidates = 3 }).ToGroupsAsync();
        Assert.AreEqual(first.Vector.Single().Entity.Title, full.Vector.Single().Entity.Title);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MultiIndexTcpRetainedPageVerifiesEachHitOnlyOnce(bool protobuf)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        var config = new TestNoteConfig<IRemoteText>();
        var model = new TextFixture();
        var format = protobuf ? ProtobufObjectSerializer<IRemoteText>.EnvelopeFormat : TcpRepositoryOptions<IRemoteText>.EnvelopeFormat;
        var manifest = Manifest() with { EnvelopeFormat = format };
        IRevisionObjectSerializer<IRemoteText> Codec() => protobuf ?
            new ProtobufSchema<IRemoteText>().Map<RemoteText>("text", (1, "Title"), (2, "Body")).Build(supportsRetainedIndexValues: true)
            : new BinaryObjectSerializer<IRemoteText>(runtimeTypeAllowlist: new(typeof(RemoteText)));
        var registration = new TcpStoreRegistration("people", manifest, adapter)
            .WithServerSearch(config, Codec(), new TcpSearchOptions { UseScalarEnvelopeReads = true });
        await using var host = await TcpStoreHost.StartAsync(HostOptions(adapter) with { Stores = [registration] });
        var options = new TcpRepositoryOptions<IRemoteText>
        {
            Connection = Options(host, Token("parent-a")).Connection with { Manifest = manifest },
            Contract = config, RuntimeTypes = new(typeof(RemoteText)), SerializerEnvelopeFormat = format, Serializer = Codec(),
            UseChangeTrackingForSearches = true, StoragePolicy = new() { ObjectCacheMode = StorageObjectCacheMode.MetadataOnly }
        };
        await using var writer = new TcpRepository<IRemoteText>(options);
        var seed = await writer.SaveManyAsync([new RemoteText { Title = "A", Body = RemoteForest },
            new RemoteText { Title = "B", Body = "rabbit" }, new RemoteText { Title = "C", Body = "forest" }]);
        var lookup = "rabbit";
        Assert.AreEqual("B", (await writer.SearchFirstAsync(x => x.Body == lookup))!.Title);
        await using var services = new ServiceCollection()
            .AddKeyedSingleton<ITextEmbeddingProvider>("stories", model)
            .AddTcpRepository(options, "stories").BuildServiceProvider();
        var reader = services.GetRequiredKeyedService<IRepository<IRemoteText>>("stories");
        var query = new MultiIndexQuery<IRemoteText>().Exact(x => x.Title, "A")
            .FullText(x => x.Body, "rabbit forest").Vector(x => x.Body, "woods", 1);
        var result = await reader.SearchIndexesAsync(query).ToGroupsAsync();
        Assert.AreEqual(3, result.Combined.Single().Matches.Count);
        Assert.AreEqual("A", result.Vector.Single().Entity.Title);
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        result.Combined.Single().Entity.Title = "detached";
        var second = await reader.SearchIndexesAsync(query).ToGroupsAsync();
        Assert.AreEqual("A", second.Combined.Single().Entity.Title);
        Assert.AreSame(second.FullText.Single(), second.Vector.Single());
        Assert.AreEqual(1, calls.Count(c => c.Command == EncodedStoreCommand.Changes));
        Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
        Assert.AreEqual(1, calls.Single(c => c.Command == EncodedStoreCommand.GetMany).Keys!.Length);
        Assert.AreEqual(5, model.Count, "Only the query vector should be regenerated on a current lease.");
        var hit = second.Combined.Single().Entity.Envelope!;
        var byId = await writer.GetByRecordIdAsync(hit.EnvelopeCacheKey);
        Assert.IsNotNull(byId);
        Assert.AreEqual("A", byId.Title);
        Assert.AreEqual(hit.RevisionTimestampUtcMicroseconds, byId.Envelope!.RevisionTimestampUtcMicroseconds);
        seed[1].Body = "a rabbit in a forest";
        await writer.SaveAsync(seed[1]);
        await writer.DeleteAsync(seed[0]);
        var latest = await reader.SearchIndexesAsync(query).ToGroupsAsync();
        Assert.IsEmpty(latest.Exact);
        Assert.AreEqual("B", latest.FullText.Single().Entity.Title);
        Assert.AreEqual(7, model.Count, "Only one row changed.");
        var filtered = query.Where(x => x.Title == "B");
        await reader.SearchIndexesAsync(filtered).ToGroupsAsync();
        calls.Clear();
        Assert.AreEqual("B", (await reader.SearchIndexesAsync(filtered).ToGroupsAsync()).Vector.Single().Entity.Title);
        Assert.IsTrue(calls.Any(c => c.Command == EncodedStoreCommand.Changes));
        Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
    }

    [TestMethod]
    public async Task MultiIndexTcpOpaqueFieldsAndPhysicalKeysStayWithinTheLease()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        await using var host = await Host(adapter);
        var compressor = new TcpGzipCounter();
        var model = new TextFixture();
        TcpRepositoryOptions<IHiddenStory> Configure(string subject) => new()
        {
            Connection = Options(host, Token(subject)).Connection,
            Contract = new TestNoteConfig<IHiddenStory>(), RuntimeTypes = new(typeof(HiddenStory)),
            Encryptor = new AesGcmEncryptor(new SerializerKey()), StorageIdentityFactory = new StoryKey(),
            UseChangeTrackingForSearches = true, Embeddings = model,
            StoragePolicy = new() { StringCompression = new() { Compressor = compressor } }
        };
        await using var alice = new TcpRepository<IHiddenStory>(Configure("alice"));
        await using var bob = new TcpRepository<IHiddenStory>(Configure("bob"));
        var a = await alice.SaveAsync(new HiddenStory { Title = "one", Story = RemoteForest });
        var b = await bob.SaveAsync(new HiddenStory { Title = "two", Story = "lake" });
        Assert.AreEqual(a.Envelope!.EnvelopeCacheKey, b.Envelope!.EnvelopeCacheKey);
        var read = await alice.QueryFirstByStorageKeyAsync(a.Envelope.EnvelopeCacheKey);
        Assert.AreEqual("one", read!.Title);
        read.Title = "edited";
        await alice.SaveAsync(read);
        await alice.InitializeAsync();
        Assert.AreEqual("edited", (await alice.QuerySingleAsync(x => x.Title == "edited")).Title);
        Assert.AreEqual("edited", (await alice.SearchFirstAsync(x => x.Title == "edited"))!.Title);
        Assert.AreEqual(0, model.Count);
        Assert.AreEqual(0, compressor.Opens, "Point reads, a title-only edit and ordinary title queries should preserve ciphertext.");
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        var secret = new MultiIndexQuery<IHiddenStory>().FullText(x => x.Story, "forest rabbit");
        var query = secret.Exact(x => x.Story, RemoteForest).Vector(x => x.Story, "woods", 1);
        var result = await alice.SearchIndexesAsync(query).ToGroupsAsync();
        Assert.AreEqual("edited", result.Combined.Single().Entity.Title);
        Assert.AreEqual(3, result.Combined.Single().Matches.Count);
        Assert.AreSame(result.FullText.Single().Entity, result.Vector.Single().Entity);
        Assert.AreSame(result.Combined.Single().Entity, result.ToSingleCollection(exclude: SearchIndexMode.Vector).Single());
        Assert.AreSame(result.Combined.Single().Entity, result.ToDictionary().Single().Value);
        Assert.AreEqual(RemoteForest, result.FullText.Single().Entity.Story);
        Assert.AreEqual(1, compressor.Opens);
        Assert.IsEmpty((await bob.SearchIndexesAsync(secret).ToGroupsAsync()).Combined);
        Assert.IsFalse(calls.Any(c => c.Command is EncodedStoreCommand.Search or EncodedStoreCommand.GetMany));
        Assert.AreEqual(2, calls.Count(c => c.Command == EncodedStoreCommand.Enumerate));
        var selected = await alice.SearchIndexesAsync(query).ToDictionaryAsync(exclude: SearchIndexMode.Vector);
        Assert.AreEqual("edited", selected.Single().Value.Title);
        Assert.AreEqual(3, calls.Count(c => c.Command == EncodedStoreCommand.Enumerate));
        Assert.IsEmpty(await bob.SearchIndexesAsync(query).ToSingleCollectionAsync(include: SearchIndexMode.Exact));
        Assert.AreEqual(4, calls.Count(c => c.Command == EncodedStoreCommand.Enumerate));
        var raw = (await store.EnumerateAsync(32)).Records!;
        Assert.IsFalse(raw.Any(r => r.Payload.AsSpan().IndexOf("forest"u8) >= 0));
        Assert.IsFalse(raw.Any(r => r.Payload.AsSpan().IndexOf("edited"u8) >= 0));
    }

    [TestMethod]
    public async Task MultiIndexTcpTrustedRecordAccessChecksEveryField()
    {
        var fields = new TcpRecordFields<IViewStory>("view-1", () => new ViewStory()).Editable(p => p.Title);
        var config = new TestNoteConfig<IViewStory>();
        var codec = new BinaryObjectSerializer<IViewStory>(runtimeTypeAllowlist: new(typeof(ViewStory)));
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var registration = new TcpStoreRegistration("people", Manifest(), store)
            .WithRecordAccess(config, codec, fields, new StoryPolicy(), new TestScopeKeys()).WithServerSearch();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
            { DefaultAccessPolicy = null, Stores = [registration] });
        var options = new TcpRepositoryOptions<IViewStory>
        {
            Connection = Options(host, Token("alice")).Connection,
            Contract = config, RuntimeTypes = new(typeof(ViewStory))
        }.WithRecordAccess(fields);
        await using var client = new TcpRepository<IViewStory>(options);
        var visible = await client.SaveAsync(new ViewStory { Title = "forest rabbit" });
        Assert.IsNull(visible.Hidden);
        var query = new MultiIndexQuery<IViewStory>().FullText(x => x.Title, "rabbit");
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => client.SearchIndexesAsync(query.FullText(x => x.Hidden, "rabbit")));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => client.SearchIndexesAsync(query.Where(x => x.Hidden == "forest")));
        var result = await client.SearchIndexesAsync(query.Where(x => x.Title == "forest rabbit")).ToGroupsAsync();
        Assert.AreEqual("forest rabbit", result.Combined.Single().Entity.Title);
        Assert.IsNull(result.FullText.Single().Entity.Hidden);
        Assert.AreEqual(0, result.Combined.Single().Entity.Envelope!.EncryptedFields.Count);
    }

    private sealed class TcpGzipCounter : IStorageCompressor
    {
        private readonly GZipStorageCompressor _gzip = new();
        internal int Opens;
        public byte CodecId => _gzip.CodecId;
        public byte[] Compress(ReadOnlyMemory<byte> data) => _gzip.Compress(data);
        public void Decompress(ReadOnlyMemory<byte> data, Span<byte> output)
        {
            Interlocked.Increment(ref Opens);
            _gzip.Decompress(data, output);
        }
    }

    private sealed class TextFixture : ITextEmbeddingProvider
    {
        internal int Count;
        internal Action? OnEmbed;
        public EmbeddingModel Model => new("Local", "1", 2);
        public bool SupportsProtectedInput => true;
        public ReadOnlyMemory<float> Embed(string text, CancellationToken token)
        {
            OnEmbed?.Invoke();
            Interlocked.Increment(ref Count);
            return text == "woods" || text.Contains("rabbit in", StringComparison.Ordinal)
                ? new float[] { 1, 0 } : new float[] { 0, 1 };
        }
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface IRemoteText : IStoredContract<IRemoteText>
    {
        [SearchIndex] string Title { get; set; }
        [CompressedStorageField, SearchIndex(SearchIndexMode.Exact | SearchIndexMode.FullText | SearchIndexMode.Vector)]
        string Body { get; set; }
    }
    public sealed class RemoteText : IRemoteText
    {
        public string Title { get; set; } = "";
        public string Body { get; set; } = "";
        public IObjectEnvelope<IRemoteText>? Envelope { get; private set; }
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface IHiddenStory : IStoredContract<IHiddenStory>
    {
        [SearchIndex] string Title { get; set; }
#pragma warning disable IDB008 // Exercise explicit authorization for indexing ciphertext on the client.
        [CompressedStorageField, EncryptedStorageField(AllowSearchIndex = true, CacheDecryptedString = true)]
        [SearchIndex(SearchIndexMode.Exact | SearchIndexMode.FullText | SearchIndexMode.Vector)]
        string Story { get; set; }
#pragma warning restore IDB008
    }
    public sealed class HiddenStory : IHiddenStory
    {
        public string Title { get; set; } = "";
        public string Story { get; set; } = "";
        public IObjectEnvelope<IHiddenStory>? Envelope { get; private set; }
    }
    private sealed class StoryKey : IEnvelopeStorageIdentityFactory<IHiddenStory>
    {
        public StorageObjectCardinality ObjectCardinality => StorageObjectCardinality.Single;
        public void InitEnvelope(IObjectEnvelope<IHiddenStory> envelope)
        {
            if (string.IsNullOrEmpty(envelope.EnvelopeCacheKey)) envelope.InitializeStorageKey("item");
            envelope.Location = envelope.EnvelopeCacheKey;
        }
    }

    [StorageAccess(StorageAccessMode.User)]
    [StorageScope(VersionTag = "1.0.0")]
    public interface IViewStory : IStoredContract<IViewStory>
    {
        [SearchIndex(SearchIndexMode.Exact | SearchIndexMode.FullText)] string Title { get; set; }
#pragma warning disable IDB008 // Test that explicit search cannot grant a hidden property.
        [CompressedStorageField, EncryptedStorageField(AllowSearchIndex = true)]
        [SearchIndex(SearchIndexMode.Exact | SearchIndexMode.FullText)] string? Hidden { get; set; }
#pragma warning restore IDB008
    }
    public sealed class ViewStory : IViewStory
    {
        public string Title { get; set; } = "";
        public string? Hidden { get; set; }
        public IObjectEnvelope<IViewStory>? Envelope { get; private set; }
    }
    private sealed class StoryPolicy : ITcpRecordWritePolicy<IViewStory>
    {
        public bool PrepareSave(DataAccessContext context, string recordId, IViewStory? current, IViewStory candidate)
        {
            candidate.Hidden = RemoteForest;
            return true;
        }
        public bool AllowDelete(DataAccessContext context, string recordId, IViewStory current) => false;
    }
}
