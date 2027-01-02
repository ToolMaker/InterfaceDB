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
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private sealed class CompositionAccess : IPropertyAccessPolicy
    {
        internal string? Deny;
        public bool IsAllowed(in QueryAccessRequest request) => request.PropertyPath != Deny;
    }

    [TestMethod]
    [DataRow(RepositoryReadPreference.LocalFirst)]
    [DataRow(RepositoryReadPreference.RemoteFirst)]
    public async Task QueryPage_ReconciledViewUsesApplicationKeysAndOmitsTombstones(RepositoryReadPreference mode)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        await using var host = await Host(store);
        var tokens = new SwitchingTokenProvider(Token("parent-a"));
        var model = new CompositionModel();
        var counter = new CompositionCodec();
        var access = new CompositionAccess();
        var config = new SearchConfig(Path.Combine(_root, "cache"));
        await using var remote = new TcpRepository<ISyncStory>(new()
        {
            Contract = config, RuntimeTypes = new(typeof(SyncStory)), QueryAccessPolicy = access,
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
        IRepository<ISyncStory> products = repo;
        ValueTask<IMultiIndexPage<ISyncStory>> Read(string? next = null) => products.QueryPageAsync(
            branches: [x => x.Text.SimilarTo("bunny", 2), x => x.Text.FullText("rabbit")], pageSize: 1, continuation: next);
        ValueTask<IMultiIndexPage<ISyncStory>> Jump(int size, int number) => products.QueryPageAsync(
            branches: [x => x.Text.SimilarTo("bunny", 2), x => x.Text.FullText("rabbit")],
            pageSize: size, pageNumber: number);
        var last = await Jump(1, 2);
        Assert.AreEqual("two", last.Combined.Single().Key);
        Assert.IsNull(last.NextToken);
        Assert.IsNotNull(last.PreviousToken);
        Assert.AreEqual("one", (await Read(last.PreviousToken)).Combined.Single().Key);
        var single = await Jump(2, 1);
        Assert.HasCount(2, single.Combined);
        Assert.IsNull(single.PreviousToken);
        Assert.IsNull(single.NextToken);
        Assert.IsEmpty((await Jump(1, 3)).Combined);

        var first = await Read();
        Assert.AreEqual("one", first.Combined.Single().Key);
        Assert.AreSame(first.Vector.Single(), first.FullText.Single());
        Assert.IsNull(first.Items[0].Envelope!.ExtensionMetadata);
        Assert.AreEqual("Reconciled local indexes", first.Diagnostics.Location);
        var calls = model.Count;
        var second = await Read(first.NextToken);
        Assert.IsEmpty(second.FullText);
        Assert.AreEqual("two", second.Vector.Single().Key);
        Assert.IsFalse(second.HasMore);
        Assert.IsNotNull(second.PreviousToken);
        var back = await Read(second.PreviousToken);
        Assert.AreEqual("one", back.Items.Single().Key);
        Assert.IsNull(back.PreviousToken);
        Assert.AreEqual(0L, back.Diagnostics.DistanceEvaluations);
        Assert.AreEqual(calls, model.Count);
        access.Deny = "Text";
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await Read(first.NextToken));
        Assert.AreEqual(calls, model.Count);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await products.QueryFirstByStorageKeyAsync("one"));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await products.QueryFirstAsync(_ => true));
        access.Deny = "Key";
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await products.QueryFirstAsync(x => x.Key == "one"));
        access.Deny = null;
        Assert.IsTrue(await repo.DeleteAsync(first.Items[0]));
        await repo.SynchronizeAsync();
        var live = await products.QueryPageAsync(x => x.Text.SimilarTo("bunny", 1));
        Assert.AreEqual("two", live.Items.Single().Key);
        Assert.AreEqual("two", (await products.QuerySingleAsync(x => x.Text.SimilarTo("bunny", 1))).Key);
        tokens.Token = Token("parent-b");
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Read(first.NextToken));
    }

    [TestMethod]
    [DataRow(RepositoryReadPreference.LocalFirst)]
    [DataRow(RepositoryReadPreference.RemoteFirst)]
    public async Task QueryPage_ManagedLeasePreservesAuthorizedPage(RepositoryReadPreference mode)
    {
        var port = FreeSetupPort();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "server"));
        await using var host = await SetupHost(port, store, Setup(provider: "segment-core", mode: mode));
        var options = Options(host, Token("parent-a"));
        var model = ManagedRepositoryModel<IRemotePerson>.FromTcp(options);
        await using var managed = LocalRemoteRepositoryFactory.CreateFromServer(Authority(port), [model], Providers(),
            Path.Combine(_root, "cache"), "parent-a", new PersonMapper());
        await managed.SaveAsync(new RemotePerson { Name = "person", Score = 8 });
        await managed.SaveAsync(new RemotePerson { Name = "second", Score = 9 });
        var first = await managed.QueryPageAsync(branches: [x => x.Score == 8, x => x.Score == 9], pageSize: 1);
        Assert.AreEqual("person", first.Items.Single().Name);
        Assert.IsTrue(first.HasMore);
        var second = await managed.QueryPageAsync(branches: [x => x.Score == 8, x => x.Score == 9], pageSize: 1,
            continuation: first.NextToken);
        Assert.AreEqual("second", second.Items.Single().Name);
        Assert.IsFalse(second.HasMore);
    }
}
