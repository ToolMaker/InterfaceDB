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
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Authentication;
using Microsoft.Extensions.DependencyInjection;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.Protobuf;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    private static ProtobufObjectSerializer<IRemotePerson> MappedPeople() =>
        new ProtobufSchema<IRemotePerson>().Map<RemotePerson>("person", (1, "Name"), (2, "Score"))
            .Build(supportsRetainedIndexValues: true);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SkipUnchanged_PreparedRevisionMatchesFreshEncodingAcrossWidthBoundaries(bool protobuf)
    {
        IRevisionObjectSerializer<IRemotePerson> serializer = protobuf ? MappedPeople() : PlainPeople();
        var writer = (IDeferredEnvelopeRevision)serializer;
        Assert.IsTrue(writer.CanDeferRevision(typeof(RemotePerson)));
        var item = new DecodedEnvelope<IRemotePerson>
        {
            EnvelopeCacheKey = new string('k', 257), VersionTag = "1.0.0",
            ObjectInstance = new RemotePerson { Name = new string('λ', 8192), Score = -1 },
            ExtensionMetadata = [3, 5, 2], CacheObjectInstance = true
        };
        foreach (var revision in new[] { 1L, 126, 127, 128, 16383, 16384, 1L << 40, long.MaxValue - 1 })
        {
            item.RevisionTimestampUtcMicroseconds = revision;
            var owned = serializer.Serialize(item);
            Assert.ThrowsExactly<InvalidDataException>(() => writer.WriteRevision(owned, revision + 1, revision + 2));
            item.RevisionTimestampUtcMicroseconds = revision + 1;
            CollectionAssert.AreEqual(serializer.Serialize(item), writer.WriteRevision(owned, revision, revision + 1));
        }
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(true, false, true)]
    [DataRow(true, true, false)]
    [DataRow(true, true, true)]
    public async Task SkipUnchanged_LeasedSavesKeepClockHistoryAndResultsConsistent(bool keyed, bool protobuf, bool concurrent)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var journal = new UpdateJournal(fixture.Data);
        var format = protobuf ? ProtobufObjectSerializer<IRemotePerson>.EnvelopeFormat : TcpRepositoryOptions<IRemotePerson>.EnvelopeFormat;
        var manifest = TcpRepositoryTests.Manifest() with { EnvelopeFormat = format };
        IRevisionObjectSerializer<IRemotePerson> Codec() => protobuf ? MappedPeople() : PlainPeople();
        var store = new TcpStoreRegistration("people", manifest, journal) { MaximumConcurrentUpdates = 8 }
            .WithServerSearch(new TcpRepositoryTests.PersonConfig(), Codec(), new() { UseScalarEnvelopeReads = keyed });
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, journal) with { Stores = [store] });
        var options = new TcpRepositoryOptions<IRemotePerson>
        {
            Connection = fixture.Client(host, "admin") with
            {
                Manifest = manifest, UseConnectionLogin = true, UseDiscoveryLogin = true, UseInlineReads = true
            },
            Contract = new TcpRepositoryTests.PersonConfig(), RuntimeTypes = new(typeof(RemotePerson)),
            UseChangeTrackingForKeyedOperations = keyed, UseScalarEnvelopeReads = keyed,
            BatchMutationReads = keyed, UseBatchCommitCursors = keyed, UseBatchWritePipeline = keyed,
            UseConcurrentUpdates = concurrent, Serializer = Codec(), SerializerEnvelopeFormat = format
        };
        await using var db = new TcpRepository<IRemotePerson>(options);
        await using var peer = new TcpRepository<IRemotePerson>(options with { Serializer = Codec() });
        long Revision(IRemotePerson person) => person.Envelope!.RevisionTimestampUtcMicroseconds;
        var seeds = await db.SaveManyAsync(Enumerable.Range(1, 6)
            .Select(i => new RemotePerson { Name = "row-" + i, Score = i }), token);
        var expected = seeds.Select(Revision).ToArray();
        var stale = await peer.SearchFirstAsync(p => p.Score == 2, token);
        journal.Attempts.Clear();
        var first = await db.SaveAsync(seeds[0], token);
        Assert.AreEqual(expected[0], Revision(first));
        Assert.IsTrue(EnvelopeWriteOutcome.IsNoChange(first.Envelope));
        seeds[1].Score += 5;
        seeds[1].Score -= 5;
        seeds[4].Name = new string(seeds[4].Name.ToCharArray());
        var unchanged = await db.SaveManyAsync(seeds, token);
        CollectionAssert.AreEqual(expected, unchanged.Select(Revision).ToArray());
        Assert.AreEqual(0, journal.Attempts.Count);
        unchanged[1].Score = 22;
        unchanged[4].Name = "changed";
        var saved = await db.SaveManyAsync(unchanged, token);
        CollectionAssert.AreEqual(new[] { 1, 22, 3, 4, 5, 6 }, saved.Select(x => x.Score).ToArray());
        Assert.AreEqual(3, journal.Attempts.Single().Length); // two rows and a clock
        for (int i = 0; i < saved.Count; i++)
        {
            Assert.AreEqual(i is 1 or 4, expected[i] < Revision(saved[i]));
            Assert.AreEqual(i is not (1 or 4), EnvelopeWriteOutcome.IsNoChange(saved[i].Envelope));
        }
        Assert.AreEqual("changed", (await peer.SearchFirstAsync(p => p.Score == 5, token))!.Name);
        Assert.IsNull(await peer.SearchFirstAsync(p => p.Score == 2, token));
        stale!.Score = 22;
        var single = await Assert.ThrowsAsync<WriteConflictException<IRemotePerson>>(() => peer.SaveAsync(stale, token).AsTask());
        Assert.AreEqual(Revision(saved[1]), single.CurrentRevision);
        saved[3].Score = 44;
        await Assert.ThrowsAsync<WriteConflictException<IRemotePerson>>(() =>
            peer.SaveManyAsync([saved[0], saved[3], stale], token).AsTask());
        Assert.IsNull(await db.SearchFirstAsync(p => p.Score == 44, token));
        Assert.AreEqual(1, journal.Attempts.Count);
        var duplicate = await db.GetByRecordIdAsync(first.Envelope!.EnvelopeCacheKey, token);
        await Assert.ThrowsAsync<ArgumentException>(() => db.SaveManyAsync([first, duplicate!], token).AsTask());
        var added = await db.SaveManyAsync([first, new RemotePerson { Name = "new", Score = 7 }, saved[2]], token);
        Assert.AreEqual(2, journal.Attempts.Last().Length);
        Assert.AreEqual(expected[0], Revision(added[0]));
        Assert.IsGreaterThan(0L, Revision(added[1]));
        Assert.AreEqual(expected[2], Revision(added[2]));
        await using var force = new TcpRepository<IRemotePerson>(options with
        {
            Serializer = Codec(), StoragePolicy = StoragePolicy.Default with { SkipUnchangedSaves = false }
        });
        var beforeTouch = Revision(added[1]);
        var touched = await force.SaveAsync(added[1], token);
        Assert.IsTrue(Revision(touched) > beforeTouch);
        Assert.IsFalse(EnvelopeWriteOutcome.IsNoChange(touched.Envelope));
        Assert.AreEqual(3, journal.Attempts.Count);

        var draft = (await db.GetByRecordIdAsync(touched.Envelope!.RecordId, token))!;
        Assert.IsFalse(draft.IsChanged);
        Assert.IsTrue((await draft.PersistChangesAsync(token)).WasSkipped);
        Assert.AreEqual(3, journal.Attempts.Count);
        var another = (await peer.GetByRecordIdAsync(draft.Envelope!.RecordId, token))!;
        another.Score = 73;
        await peer.SaveAsync(another, token);
        draft.Score = 74;
        var conflict = await draft.PersistChangesAsync(token);
        Assert.IsInstanceOfType<WriteConflictException<IRemotePerson>>(conflict.Exception);
        Assert.IsTrue(draft.IsChanged);
        var fresh = await draft.RejectChangesAsync(token);
        Assert.AreEqual(73, fresh.Score);
        fresh.Score++;
        var stored = await fresh.PersistChangesAsync(token);
        Assert.IsTrue(stored.WasStored, stored.Exception?.ToString());
        Assert.IsFalse(stored.Entity.IsChanged);
        Assert.AreEqual(74, (await peer.GetByRecordIdAsync(touched.Envelope.RecordId, token))!.Score);

        var services = new ServiceCollection();
        services.AddTcpRepository(options with { Serializer = Codec() }, "edit");
        services.AddObjectChangeTracking<IRemotePerson>(ChangeTrackingMode.Snapshot, "edit");
        await using var container = services.BuildServiceProvider();
        var byId = container.GetRequiredKeyedService<ITcpRecordReader<IRemotePerson>>("edit");
        var localUndo = (await byId.GetByRecordIdAsync(touched.Envelope.RecordId, token))!;
        localUndo.Score = 100;
        Assert.AreSame(localUndo, await localUndo.RejectChangesAsync(token));
        Assert.AreEqual(74, localUndo.Score);
        Assert.AreNotSame(localUndo, await localUndo.RejectChangesAsync(reloadFromStore: true, cancellationToken: token));
    }
}
