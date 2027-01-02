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
    private sealed class TwoRemoteItems : IPageStrategy
    {
        public string Name => "two-remote";
        public PageDelivery? Plan(PageRequest request) =>
            new(PageTraversal.RetainedResults, Math.Min(request.PageSize, 2)) { AllowAutomatic = false };
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task QueryPage_TcpReusesSelectionAcrossConnectionsAndFrames(bool protobuf)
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
            Connection = Options(host, Token("parent-a")).Connection with { Manifest = manifest, ReuseRepositoryConnections = false },
            Contract = config, RuntimeTypes = new(typeof(RemoteText)), SerializerEnvelopeFormat = format, Serializer = Codec(),
            UseChangeTrackingForSearches = true, StoragePolicy = new() { ObjectCacheMode = StorageObjectCacheMode.MetadataOnly }
        };
        await using var writer = new TcpRepository<IRemoteText>(options);
        var seed = await writer.SaveManyAsync(Enumerable.Range(0, 10).Select(i => new RemoteText
            { Title = "Item" + i, Body = i == 0 ? RemoteForest : "rabbit" }));
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        await using var session = new TcpRepository<IRemoteText>(options with
        {
            Embeddings = model, Connection = options.Connection with
            { Limits = new() { MaximumPageItems = 2, MaximumBatchItems = 3 } }
        });
        IRepository<IRemoteText> reader = session;
        var order = QueryOrder<IRemoteText>.By(p => p.Title);
        ValueTask<IMultiIndexPage<IRemoteText>> Page(string? token = null) =>
            reader.QueryPageAsync(branches: [p => p.Body.SimilarTo("woods", 10), p => p.Body.FullText("rabbit")],
                pageSize: 5, continuation: token, order: order);
        var first = await Page();
        Assert.AreEqual(PageTraversal.RetainedResults, first.Diagnostics.Traversal);
        Assert.IsGreaterThan(0L, first.Diagnostics.BytesTransferred);
        Assert.IsGreaterThan(2L, first.Diagnostics.Frames);
        Assert.IsTrue(first.HasMore);
        Assert.HasCount(5, first.Combined);
        Assert.AreEqual("Item0", first.Vector[0].Title);
        Assert.AreSame(first.FullText[0], first.Vector[0]);
        Assert.AreEqual(11, model.Count);
        calls.Clear();
        var last = await Page(first.NextToken);
        Assert.IsFalse(last.HasMore);
        Assert.AreEqual(11, model.Count);
        Assert.IsTrue(last.Diagnostics.Resumed);
        Assert.AreEqual(0, last.Diagnostics.RankerCalls);
        Assert.AreEqual(5, last.Diagnostics.EntitiesHydrated);
        Assert.IsGreaterThan(0L, last.Diagnostics.BytesTransferred);
        Assert.IsFalse(calls.Any(r => r.Command is EncodedStoreCommand.Enumerate or EncodedStoreCommand.Changes));
        Assert.IsTrue(calls.Count(r => r.Command == EncodedStoreCommand.GetMany) >= 2);
        CollectionAssert.AreEqual(Enumerable.Range(0, 10).Select(i => "Item" + i).ToArray(),
            first.Items.Concat(last.Items).Select(x => x.Title).ToArray());
        Assert.IsNotNull(last.PreviousToken);
        var back = await Page(last.PreviousToken);
        CollectionAssert.AreEqual(first.Items.Select(x => x.Title).ToArray(), back.Items.Select(x => x.Title).ToArray());
        Assert.AreEqual(11, model.Count);
        Assert.IsFalse(calls.Any(r => r.Command is EncodedStoreCommand.Enumerate or EncodedStoreCommand.Changes));
        var jump = await reader.QueryPageAsync(pageNumber: 2, pageSize: 5, order: order,
            pagination: p => p.CombinedResults().Prefer<PositionalStrategy>());
        Assert.IsTrue(jump.Diagnostics.CombinedFallback);
        Assert.IsFalse(jump.HasMore);
        Assert.IsNotNull(jump.PreviousToken);
        var head = await reader.QueryPageAsync(pageSize: 5, order: order, continuation: jump.PreviousToken,
            pagination: p => p.CombinedResults().Prefer<PositionalStrategy>());
        CollectionAssert.AreEqual(first.Items.Select(x => x.Title).ToArray(), head.Items.Select(x => x.Title).ToArray());
        Assert.IsNull(head.PreviousToken);
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await reader.QueryPageAsync(pageSize: 5, order: order, pagination: p => p.CombinedResults().Use<PositionalStrategy>()));
        await using (var di = new ServiceCollection()
            .AddKeyedSingleton<IPageStrategy, TwoRemoteItems>("paged")
            .ConfigurePagination<IRemoteText>("paged", p => p.CombinedResults().Use<TwoRemoteItems>())
            .AddTcpRepository(options with { Serializer = Codec() }, "paged").BuildServiceProvider())
        {
            var keyed = di.GetRequiredKeyedService<IRepository<IRemoteText>>("paged");
            var shorter = await keyed.QueryPageAsync(pageSize: 5, order: order);
            Assert.AreEqual("two-remote", shorter.Diagnostics.Strategy);
            Assert.HasCount(2, shorter.Items);
            var regular = await keyed.QueryPageAsync(pageSize: 5, order: order, pagination: p => p.CombinedResults().Auto());
            Assert.HasCount(5, regular.Items);
            var explicitSize = await keyed.QueryPageAsync(pageSize: 5, order: order,
                pagination: p => p.CombinedResults().Use<RetainedResultStrategy>());
            Assert.HasCount(5, explicitSize.Items);
            Assert.IsNotNull(explicitSize.NextToken);
            await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () =>
                await reader.QueryPageAsync(pageSize: 5, order: order, continuation: explicitSize.NextToken,
                    pagination: p => p.CombinedResults().Use<RetainedResultStrategy>()));
        }
        Console.WriteLine($"TCP {format} first {first.Diagnostics} next {last.Diagnostics}");
        var edited = seed[7];
        edited.Body = "new content";
        await writer.SaveAsync(edited);
        var stale = await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () => await Page(first.NextToken));
        Assert.AreEqual(ContinuationFailure.Stale, stale.Failure);
        calls.Clear();
        var narrowed = await reader.QueryPageAsync(filter: x => x.Title == "Item1",
            match: x => x.Body.SimilarTo("woods", 1));
        Assert.AreEqual("Item1", narrowed.Items.Single().Title);
        Assert.AreEqual(1, narrowed.Diagnostics.DistanceEvaluations);
        // The host handles Search above the raw encoded store. Check the successful
        // server reply and the result cost, not a command the store never receives.
        Assert.AreEqual("TCP / server eligibility and client selection", narrowed.Diagnostics.Location);
        Assert.AreEqual(1, narrowed.Diagnostics.EntitiesHydrated);
        var direct = await reader.QueryAsync(x => x.Body.SimilarTo("woods", 1));
        Assert.AreEqual("Item0", direct!.Title);
        await Assert.ThrowsExactlyAsync<RepositoryQueryCardinalityException>(async () =>
            await reader.QuerySingleOrDefaultAsync(x => x.Body.SimilarTo("woods", 2)));
    }

    [TestMethod]
    public async Task QueryPage_OpaqueSearchKeepsLiteralsLocalAndIsolatesAccounts()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        await using var host = await Host(adapter);
        var model = new TextFixture();
        TcpRepositoryOptions<IHiddenStory> Configure(string subject) => new()
        {
            Connection = Options(host, Token(subject)).Connection,
            Contract = new TestNoteConfig<IHiddenStory>(), RuntimeTypes = new(typeof(HiddenStory)),
            Encryptor = new AesGcmEncryptor(new SerializerKey()), UseChangeTrackingForSearches = true,
            Embeddings = model
        };
        await using var alice = new TcpRepository<IHiddenStory>(Configure("alice"));
        await using var bob = new TcpRepository<IHiddenStory>(Configure("bob"));
        await alice.SaveManyAsync([new HiddenStory { Title = "visible", Story = RemoteForest },
            new HiddenStory { Title = "other", Story = "lake" }]);
        await bob.SaveAsync(new HiddenStory { Title = "mine", Story = "woods" });
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        ValueTask<IPage<IHiddenStory>> Read(IRepository<IHiddenStory> user, string? next = null) =>
            user.QueryPageAsync(x => x.Story.SimilarTo("woods", 2), 1, next);
        var first = await Read(alice);
        Assert.AreEqual("visible", first.Items.Single().Title);
        Assert.IsNotNull(first.NextToken);
        Assert.AreEqual(2, first.Diagnostics.Candidates);
        Assert.AreEqual(3, model.Count);
        Assert.DoesNotContain("woods", first.Diagnostics.ToString());
        await Assert.ThrowsExactlyAsync<QueryContinuationException>(async () => await Read(bob, first.NextToken));
        var last = await Read(alice, first.NextToken);
        Assert.AreEqual("other", last.Items.Single().Title);
        Assert.AreEqual(3, model.Count);
        Assert.IsFalse(calls.Any(r => r.Command == EncodedStoreCommand.Search));
        Assert.AreEqual(1, calls.Count(r => r.Command == EncodedStoreCommand.Enumerate));
        Assert.IsGreaterThan(0L, last.Diagnostics.BytesTransferred);
        Console.WriteLine($"Opaque first {first.Diagnostics} next {last.Diagnostics}");
        await using var tiny = new TcpRepository<IHiddenStory>(Configure("alice") with { MaximumSnapshotBytes = 16 });
        await Assert.ThrowsExactlyAsync<QueryBudgetExceededException>(async () => await Read(tiny));
        await Assert.ThrowsExactlyAsync<QueryBudgetExceededException>(async () =>
            await alice.QueryPageAsync(x => x.Story.SimilarTo("woods", 1), maximumCandidates: 1));
        Assert.AreEqual(3, model.Count, "An over-budget snapshot must be rejected before embedding.");
        Assert.AreEqual("other", (await Read(alice, first.NextToken)).Items.Single().Title);
    }

    [TestMethod]
    public async Task QueryPage_OversizedRecordCannotReturnAnIncompleteStableSelection()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await Host(store);
        await using var writer = Client(host, "parent-a");
        await writer.SaveManyAsync([
            new RemotePerson { Name = "small", Score = 1 },
            new RemotePerson { Name = new string('x', 8192), Score = 2 }
        ]);
        var options = Options(host, Token("parent-a"));
        await using var reader = new TcpRepository<IRemotePerson>(options with
        {
            StoragePolicy = options.StoragePolicy with { MaximumStoredObjectBytes = 2048 }
        });
        var order = QueryOrder<IRemotePerson>.By(p => p.Score);
        // Even the first page needs a complete, valid inventory for this retained selection.
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await reader.QueryPageAsync(pageSize: 1, order: order, consistency: PageConsistency.Stable));
        var complete = await writer.QueryPageAsync(pageSize: 2, order: order, consistency: PageConsistency.Stable);
        Assert.IsFalse(complete.HasMore);
        CollectionAssert.AreEqual(new[] { 1, 2 }, complete.Items.Select(p => p.Score).ToArray());
    }

    [TestMethod]
    public async Task QueryPage_ProjectedFieldsAreValidatedOnSelectionAndResume()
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
        await client.SaveAsync(new ViewStory { Title = "one rabbit" });
        await client.SaveAsync(new ViewStory { Title = "two rabbits" });
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await client.QueryPageAsync(x => x.Hidden.FullText("rabbit")));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await client.QueryPageAsync(x => true, order: QueryOrder<IViewStory>.By(x => x.Hidden)));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await client.QueryPageAsync(filter: x => x.Hidden == null, match: x => x.Title.FullText("rabbit")));
        var first = await client.QueryPageAsync(x => x.Title.FullText("rabbit*"), 1);
        Assert.IsNull(first.Items.Single().Hidden);
        Assert.IsTrue(first.HasMore);
        var last = await client.QueryPageAsync(x => x.Title.FullText("rabbit*"), 1, first.NextToken);
        Assert.IsFalse(last.HasMore);
        Assert.IsNull(last.Items.Single().Hidden);
        Assert.AreNotEqual(first.Items.Single().Title, last.Items.Single().Title);
    }
}
