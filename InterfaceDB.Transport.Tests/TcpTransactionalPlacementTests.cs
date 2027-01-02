// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Memory;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Repositories;
using InterfaceDB.Serialization.MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    [DataRow(IndexLocation.Remote)]
    [DataRow(IndexLocation.Synchronized)]
    public async Task PlacedIndex_TransactionalTcpWritesArriveBeforeAnySearch(IndexLocation location)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "remote"));
        var adapter = new TestJournal(store);
        await using var host = await PlacementHostAsync(adapter, location);
        await using var db = TransactionalPlacement(host, location);
        var source = db.GetRequiredKeyedService<IRepository<IRemotePerson>>("source");
        var entries = db.GetRequiredKeyedService<IRepository<IRemoteEntry>>("target");
        var saved = await source.SaveManyAsync([new RemotePerson { Name = "One" }, new RemotePerson { Name = "Two" }]);
        Assert.AreEqual(2, await entries.QueryManyAsync(_ => true).CountAsync());
        saved[0].Name = "Changed";
        await source.SaveAsync(saved[0]);
        Assert.IsTrue(await source.DeleteAsync(saved[1]));
        var entry = await entries.QuerySingleAsync(_ => true);
        Assert.AreEqual("Changed", entry.Label);
        Assert.AreEqual(saved[0].Envelope!.EnvelopeCacheKey, entry.SourceRecordId);

        var names = db.GetRequiredKeyedService<IPlacedIndex<IRemotePerson, IRemoteEntry>>("names");
        adapter.Calls.Clear();
        Assert.AreEqual(1, (await names.SearchAsync(e => e.Label == "Changed")).Count);
        Assert.IsEmpty(await names.SearchAsync(e => e.Label == "Two"));
        Assert.IsFalse(adapter.Calls.Any(r => r.IsMutation), "The first search must not have to send the prepared updates again.");
    }

    [TestMethod]
    public async Task PlacedIndex_TransactionalLostTcpAcknowledgementLeavesOwnerUnchangedAndRepairsDestination()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "remote"));
        var adapter = new TestJournal(store);
        await using var host = await PlacementHostAsync(adapter, IndexLocation.Synchronized);
        await using var db = TransactionalPlacement(host, IndexLocation.Synchronized);
        var source = db.GetRequiredKeyedService<IRepository<IRemotePerson>>("source");
        await source.SaveAsync(new RemotePerson { Name = "Committed" });
        adapter.Calls.Clear();
        adapter.Intercept = _ => throw new IOException("Drop the reply after storing the private entries.");
        await Assert.ThrowsExactlyAsync<RemoteRepositoryCommitOutcomeUnknownException>(async () =>
            await source.SaveManyAsync([new RemotePerson { Name = "Rejected" }, new RemotePerson { Name = "Also rejected" }]));
        adapter.Intercept = null;
        Assert.AreEqual(1, adapter.Calls.Count(c => c.CaptureCommitCursors));
        Assert.AreEqual("Committed", (await source.QuerySingleAsync(_ => true)).Name);
        var names = db.GetRequiredKeyedService<IPlacedIndex<IRemotePerson, IRemoteEntry>>("names");
        Assert.IsEmpty(await names.SearchAsync(e => e.Label == "Rejected"));
        var entries = db.GetRequiredKeyedService<IRepository<IRemoteEntry>>("target");
        Assert.AreEqual("Committed", (await entries.QuerySingleAsync(_ => true)).Label);
        await source.SaveAsync(new RemotePerson { Name = "Next" });
        Assert.AreEqual(2, await entries.QueryManyAsync(_ => true).CountAsync());
    }

    [TestMethod]
    public async Task PlacedIndex_TransactionalTargetDriftRejectsDeleteAndRevalidatesBeforeNextWrite()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "remote"));
        await using var host = await PlacementHostAsync(store, IndexLocation.Remote);
        await using var db = TransactionalPlacement(host, IndexLocation.Remote);
        var source = db.GetRequiredKeyedService<IRepository<IRemotePerson>>("source");
        var entries = db.GetRequiredKeyedService<IRepository<IRemoteEntry>>("target");
        var saved = await source.SaveAsync(new RemotePerson { Name = "Kept" });
        var entry = await entries.QuerySingleAsync(_ => true);
        entry.Label = "Unexpected change";
        await entries.SaveAsync(entry);
        await Assert.ThrowsExactlyAsync<IndexChangedException>(async () => await source.DeleteAsync(saved));
        Assert.AreEqual("Kept", (await source.QuerySingleAsync(_ => true)).Name);
        await source.SaveAsync(new RemotePerson { Name = "Next" });
        Assert.AreEqual("Kept", (await entries.QuerySingleAsync(e => e.Label == "Kept")).Label);
        Assert.IsTrue(await source.DeleteAsync(saved));
        Assert.AreEqual("Next", (await entries.QuerySingleAsync(_ => true)).Label);
    }

    private sealed class PausePrivateDelete(IEncodedEnvelopeStore store) : IEncodedEnvelopeStore
    {
        internal TaskCompletionSource Prepared { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public EncodedStoreCapabilities Capabilities => store.Capabilities;

        public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken token = default)
        {
            var result = await store.ExecuteAsync(request, token);
            if (request.Command == EncodedStoreCommand.ApplyBatch && request.Mutations!.Any(x => x.Payload is null)
                && Prepared.TrySetResult())
            {
                await Reply.Task.WaitAsync(token);
                throw new IOException("The private delete succeeded, but its reply was lost.");
            }
            return result;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestMethod]
    public async Task PlacedIndex_TransactionalPendingTcpDeleteKeepsPreviousOwnerReadableAndRepairsLostReply()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "remote"));
        var gate = new PausePrivateDelete(store);
        await using var host = await PlacementHostAsync(gate, IndexLocation.Synchronized);
        await using var db = TransactionalPlacement(host, IndexLocation.Synchronized);
        var source = db.GetRequiredKeyedService<IRepository<IRemotePerson>>("source");
        var names = db.GetRequiredKeyedService<IPlacedIndex<IRemotePerson, IRemoteEntry>>("names");
        var saved = await source.SaveAsync(new RemotePerson { Name = "Still visible" });
        var deletion = source.DeleteAsync(saved).AsTask();
        try
        {
            await gate.Prepared.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(deletion.IsCompleted);
            Assert.IsNotNull(await source.SearchFirstAsync(p => p.Name == "Still visible"));
            await Assert.ThrowsExactlyAsync<IndexChangedException>(async () =>
                await names.SearchAsync(e => e.Label == "Still visible"));
        }
        finally { gate.Reply.TrySetResult(); }
        await Assert.ThrowsExactlyAsync<RemoteRepositoryCommitOutcomeUnknownException>(async () => await deletion);
        Assert.AreEqual(1, (await names.SearchAsync(e => e.Label == "Still visible")).Count);
        Assert.IsTrue(await source.DeleteAsync(saved));
        Assert.IsEmpty(await names.SearchAsync(e => e.Label == "Still visible"));
    }

    private static CompatibilityManifest PlacementManifest(PlacementConfig config)
        => Manifest() with { ContractIdentity = config.ContractName, IndexDefinitionHash = "label-and-source" };

    private ValueTask<TcpStoreHost> PlacementHostAsync(IEncodedEnvelopeStore store, IndexLocation location)
    {
        var config = new PlacementConfig();
        var registration = new TcpStoreRegistration("people", PlacementManifest(config), store);
        if (location == IndexLocation.Remote)
            registration = registration.WithServerSearch(config,
                new BinaryObjectSerializer<IRemoteEntry>(runtimeTypeAllowlist: new(typeof(RemoteEntry))), new TcpSearchOptions());
        return TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [registration] });
    }

    private ServiceProvider TransactionalPlacement(TcpStoreHost host, IndexLocation location)
    {
        var config = new PlacementConfig();
        var options = new TcpRepositoryOptions<IRemoteEntry>
        {
            Contract = config, RuntimeTypes = new(typeof(RemoteEntry)),
            Connection = Options(host, Token("parent-a")).Connection with { Manifest = PlacementManifest(config) },
            StoragePolicy = StoragePolicy.Default with { ObjectCacheMode = StorageObjectCacheMode.MetadataOnly },
            UseServerSearch = location == IndexLocation.Remote,
            UseChangeTrackingForSearches = location == IndexLocation.Synchronized,
            UseBatchCommitCursors = true
        };
        return new ServiceCollection()
            .AddMemoryRepository<IRemotePerson>("source")
            .AddTcpRepository(options, "target")
            .AddPlacedIndex<IRemotePerson, IRemoteEntry>("names", "source", "target",
                p => new RemoteEntry { Label = p.Name }, new()
                {
                    Location = location, Startup = IndexStartupStrategy.ValidateAndRepair,
                    Consistency = IndexConsistency.Transactional, JournalDirectory = Path.Combine(_root, "journal")
                })
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
