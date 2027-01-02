// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private static TcpStoreRegistration SearchRegistration(IEncodedEnvelopeStore store, TcpSearchOptions? options = null)
        => new TcpStoreRegistration("people", Manifest(), store).WithServerSearch(new PersonConfig(),
            new BinaryObjectSerializer<IRemotePerson>(runtimeTypeAllowlist: new(typeof(RemotePerson))), options);

    [TestMethod]
    public async Task ServerSearch_ExactUsesTheHostIndexAndASecondClientSeesAnEdit()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new RecordTestStore(storage);
        var factory = new SearchFactoryProbe();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            Stores = [SearchRegistration(store, new() { IndexFactory = factory })]
        });
        await using var alice = Client(host, "alice");
        await using var other = Client(host, "alice");
        var saved = await alice.SaveAsync(new RemotePerson { Name = "Smith", Score = 1 });
        await alice.SaveAsync(new RemotePerson { Name = "Jones", Score = 2 });
        var result = await other.SearchFirstAsync(person => person.Name == "Smith");
        Assert.AreEqual(1, result!.Score);
        Assert.AreEqual(saved.Envelope!.RevisionTimestampUtcMicroseconds, result.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.IsFalse(factory.Created.IsEmpty, "A real host-side index must be used.");
        saved.Name = "Brown";
        await alice.SaveAsync(saved);
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        store.Completed = calls.Enqueue;
        Assert.IsNull(await other.SearchFirstAsync(p => p.Name == "Smith"));
        var rows = await other.SearchManyAsync(p => p.Name == "Brown").ToListAsync();
        Assert.AreEqual(1, rows.Single().Score);
        Assert.IsTrue(calls.Any(c => c.Command == EncodedStoreCommand.Changes));
        Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.Enumerate));
        Assert.AreEqual(1, calls.Single(c => c.Command == EncodedStoreCommand.GetMany).Keys!.Length);
    }
}
