// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Managed;
using InterfaceDB.Networking.Tcp.Managed.Atlas;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.Protobuf;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    [DataRow(RepositoryReadPreference.LocalFirst, true, false, ContractRepositoryType.SegmentCore)]
    [DataRow(RepositoryReadPreference.RemoteFirst, true, false, ContractRepositoryType.SegmentCore)]
    [DataRow(RepositoryReadPreference.LocalFirst, false, false, ContractRepositoryType.SegmentCore)]
    [DataRow(RepositoryReadPreference.RemoteFirst, false, false, ContractRepositoryType.SegmentCore)]
    [DataRow(RepositoryReadPreference.LocalFirst, true, true, ContractRepositoryType.SegmentCore)]
    [DataRow(RepositoryReadPreference.RemoteFirst, true, true, ContractRepositoryType.SegmentCore)]
    [DataRow(RepositoryReadPreference.LocalFirst, true, false, ContractRepositoryType.AtlasCore)]
    [DataRow(RepositoryReadPreference.RemoteFirst, true, false, ContractRepositoryType.AtlasCore)]
    [DataRow(RepositoryReadPreference.LocalFirst, true, false, ContractRepositoryType.FileSystem)]
    [DataRow(RepositoryReadPreference.RemoteFirst, true, false, ContractRepositoryType.FileSystem)]
    public async Task Composition_SkipUnchangedRespectsBothEndpointsAndPendingReceipts(
        RepositoryReadPreference mode, bool skip, bool protobuf, ContractRepositoryType localType)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var probe = new BatchInventoryProbe(store);
        var manifest = protobuf
            ? Manifest() with { EnvelopeFormat = ProtobufObjectSerializer<IRemotePerson>.EnvelopeFormat }
            : Manifest();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(probe) with
        {
            Stores = [new("people", manifest, probe)]
        });
        var policy = StoragePolicy.Default with
        {
            SkipUnchangedSaves = skip, CaptureSerializedIndexValues = true,
            UseScalarEnvelopeReads = true, DurabilityMode = StorageDurabilityMode.Durable
        };
        var serializer = protobuf ? CreateProtobufSerializer(stableIndexes: true) : null;
        var options = serializer is null ? Options(host, Token("parent-a")) : WithSerializer(host, serializer, manifest);
        options = options with { StoragePolicy = policy, UseScalarEnvelopeReads = true, BatchMutationReads = true };
        await using var remote = new TcpRepository<IRemotePerson>(options);
        var services = new ServiceCollection();
        const string localKey = ManagedProviderContext<IRemotePerson>.ServiceKey;
        IManagedLocalRepositoryProvider<IRemotePerson> localProvider = localType switch
        {
            ContractRepositoryType.SegmentCore => new SegmentCoreManagedProvider<IRemotePerson>(),
            ContractRepositoryType.AtlasCore => new AtlasManagedProvider<IRemotePerson>(),
            ContractRepositoryType.FileSystem => new FileManagedProvider<IRemotePerson>(),
            _ => throw new ArgumentOutOfRangeException(nameof(localType))
        };
        var model = ManagedRepositoryModel<IRemotePerson>.FromTcp(options);
        services.AddKeyedSingleton<IObjectSerializer<IRemotePerson>>(localKey, model.Serializer);
        localProvider.Register(services, new(model, Path.Combine(_root, "cache")));
        services.AddKeyedSingleton<IRepository<IRemotePerson>>("tcp", remote);
        var mapper = new PersonMapper();
        services.AddLocalRemoteRepository("combined", localKey, "tcp", mapper, new()
        {
            DatasetId = "people", CacheScope = "parent-a", ReadPreference = mode,
            EnableBackgroundSynchronization = false
        });
        services.AddObjectChangeTracking<IRemotePerson>(ChangeTrackingMode.Property, "combined");
        services.AddRepositoryWriteQueue<IRemotePerson>("combined");
        await using var provider = services.BuildServiceProvider();
        var repo = provider.GetRequiredKeyedService<IResilientRepository<IRemotePerson>>("combined");
        Assert.AreSame(repo, provider.GetRequiredService<IRepository<IRemotePerson>>());
        var saved = await repo.SaveAsync(new RemotePerson { Name = "one", Score = 7 });
        var revision = saved.Envelope!.RevisionTimestampUtcMicroseconds;
        var endpoint = mode == RepositoryReadPreference.LocalFirst
            ? provider.GetRequiredKeyedService<IRepository<IRemotePerson>>(localKey) : remote;
        var before = await endpoint.QuerySingleAsync(x => x.Name == "one");
        var original = before.Envelope!.ExtensionMetadata!.ToArray();
        probe.Commits = 0;
        var queue = provider.GetRequiredKeyedService<IRepositoryWriteQueue<IRemotePerson>>("combined");
        Assert.IsTrue(queue.TrySubmit(saved, out var result));
        saved.Score = 100; // The queued logical copy is private.
        var same = await result;
        await queue.DrainAsync();
        Assert.AreEqual(7, same.Score);
        Assert.AreEqual(skip ? 1L : 0L, queue.Status.Unchanged);
        Assert.AreEqual(skip, EnvelopeWriteOutcome.IsNoChange(same.Envelope));
        Assert.AreEqual(skip, revision == same.Envelope!.RevisionTimestampUtcMicroseconds);
        var after = await endpoint.QuerySingleAsync(x => x.Name == "one");
        Assert.AreEqual(skip, original.AsSpan().SequenceEqual(after.Envelope!.ExtensionMetadata),
            "A skipped save must retain the exact pending or remote receipt.");
        Assert.AreEqual(!skip && mode == RepositoryReadPreference.RemoteFirst ? 1 : 0, probe.Commits);
        var initial = await repo.SynchronizeAsync();
        Assert.IsTrue(initial.IsSuccessful, FailureText(initial));
        Assert.AreEqual(mode == RepositoryReadPreference.LocalFirst ? 1 : 0, initial.PeerCommits);
        var current = await repo.QuerySingleAsync(x => x.Score == 7);
        var stale = await repo.QuerySingleAsync(x => x.Score == 7);
        probe.Commits = 0;
        var resaved = (await repo.SaveManyAsync([current])).Single();
        Assert.AreEqual(skip, EnvelopeWriteOutcome.IsNoChange(resaved.Envelope));
        var idle = await repo.SynchronizeAsync();
        Assert.IsTrue(idle.IsSuccessful, FailureText(idle));
        Assert.AreEqual(skip ? 0 : 1, probe.Commits);
        if (skip) Assert.AreEqual(0, idle.PendingMutationsExamined);

        current = await repo.QuerySingleAsync(x => x.Score == 7);
        current.Score = 9;
        mapper.Detaches = 0;
        var changed = await repo.SaveAsync(current);
        if (mode == RepositoryReadPreference.LocalFirst)
            Assert.IsTrue(mapper.Detaches <= 1, "Do not duplicate an isolated local row before replacing its values.");
        Assert.IsFalse(EnvelopeWriteOutcome.IsNoChange(changed.Envelope));
        Assert.IsTrue(changed.Envelope!.RevisionTimestampUtcMicroseconds > stale.Envelope!.RevisionTimestampUtcMicroseconds);
        stale.Score = 9;
        await Assert.ThrowsAsync<WriteConflictException<IRemotePerson>>(async () => await repo.SaveAsync(stale));
        var delivered = await repo.SynchronizeAsync();
        Assert.IsTrue(delivered.IsSuccessful, FailureText(delivered));
        Assert.AreEqual("one", (await remote.SearchManyAsync(x => x.Score == 9).SingleAsync()).Name);
        Assert.IsNull(await repo.QueryFirstAsync(x => x.Score == 7));
        Assert.AreEqual(9, (await repo.QueryManyAsync(x => x.Name == "one").Where(x => x.Score % 3 == 0).SingleAsync()).Score);
        var draft = await repo.QuerySingleAsync(x => x.Score == 9);
        Assert.IsFalse(draft.IsChanged);
        draft.Score = 10;
        Assert.IsTrue(draft.IsChanged);
        Assert.AreSame(draft, await draft.RejectChangesAsync());
        Assert.AreEqual(9, draft.Score);
        draft.Score = 11;
        var fresh = await draft.RejectChangesAsync(reloadFromStore: true);
        Assert.AreEqual(9, fresh.Score);
        fresh.Score = 12;
        var persisted = await fresh.PersistChangesAsync();
        Assert.IsTrue(persisted.WasStored, persisted.Exception?.ToString());
        var synchronized = await repo.SynchronizeAsync();
        Assert.IsTrue(synchronized.IsSuccessful, FailureText(synchronized));
        Assert.AreEqual(12, (await remote.QuerySingleAsync(x => x.Name == "one")).Score);
    }

    [TestMethod]
    public async Task ManagedModel_PreservesTcpTuningAndLocalPolicy()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await Host(store);
        var options = Options(host, Token("parent-a")) with
        {
            UseScalarEnvelopeReads = true, BatchMutationReads = true, UseBatchCommitCursors = true,
            UseChangeTrackingForSearches = true, UseServerSearch = false, UseSnapshotReadAhead = true,
            UseParallelSnapshotDecoding = true,
            StoragePolicy = StoragePolicy.Default with
            {
                UseScalarEnvelopeReads = true, CaptureSerializedIndexValues = true, SkipUnchangedSaves = false,
                ScalarSnapshotBudgetBytes = 65536
            }
        };
        var model = ManagedRepositoryModel<IRemotePerson>.FromTcp(options);
        var local = new ManagedProviderContext<IRemotePerson>(model, _root)
            .Configure(ContractRepositoryType.SegmentCore).StoragePolicy!;
        Assert.IsTrue(local.UseScalarEnvelopeReads && local.CaptureSerializedIndexValues);
        Assert.AreEqual(65536, local.ScalarSnapshotBudgetBytes);
        Assert.IsFalse(local.SkipUnchangedSaves);
        Assert.AreEqual(StorageDurabilityMode.Durable, local.DurabilityMode);
        Assert.AreEqual(options.Tuning, model.TcpTuning);
        Assert.IsTrue(model.TcpTuning.UseScalarEnvelopeReads);
        Assert.IsFalse(model.TcpTuning.UseServerSearch);
    }
}
