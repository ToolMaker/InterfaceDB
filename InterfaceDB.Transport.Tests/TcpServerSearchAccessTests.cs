// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Serialization.MessagePack;
using InterfaceDB.Serialization.Protobuf;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ServerSearch_ProviderSharesOnlyTheApprovedFamilyAndAlwaysReauthenticates(bool projected)
    {
        var directory = new DirectoryAuthentication();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var indexes = new SearchFactoryProbe();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            Stores = [projected ? ProfileRegistration(store).WithServerSearch(new()
                { ReuseStableProjectedIndexes = true, IndexFactory = indexes }) : SearchRegistration(store, new() { IndexFactory = indexes })],
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, AuthenticationProvider = directory,
            TokenValidator = null, AuthorizeIdentity = (identity, _, _) => identity.SecurityIdentity is not null,
            DefaultAccessPolicy = new DelegateDataAccessPolicy(ctx => ctx.Identity?.SecurityIdentity is { } actor
                ? DataAccessScope.Partitioned(actor.Authority, actor.Memberships["Family"].Single()) : null)
        });
        var options = Options(host, "unused");
        if (projected) options = options.WithRecordAccess(ProfileFields);
        TcpRepository<IRemotePerson> Open(DirectoryLogin login) => new(options with
        {
            Connection = options.Connection with { TokenProvider = null, AuthenticationMode = TcpStoreAuthenticationMode.Provider,
                CredentialsProvider = login, AccountSession = login }
        });
        var login = new DirectoryLogin("alice");
        await using var alice = Open(login);
        await using var bob = Open(new("bob"));
        await using var carol = Open(new("carol"));
        await alice.SaveAsync(new RemotePerson { Name = "North", Score = 5 });
        Assert.IsNotNull(await alice.SearchFirstAsync(p => p.Name == "North"));
        var created = indexes.Created.Count;
        Assert.IsTrue(created > 0);
        Assert.AreEqual(projected ? 42 : 5, (await bob.SearchFirstAsync(p => p.Name == "North"))!.Score);
        Assert.AreEqual(created, indexes.Created.Count, "Both logins read the same approved family.");
        Assert.IsNotNull(await alice.SearchFirstAsync(p => p.Name == "North"));
        Assert.AreEqual(created, indexes.Created.Count);
        Assert.IsNull(await carol.SearchFirstAsync(p => p.Name == "North"));
        Assert.IsTrue(indexes.Created.Count > created);
        login.User = "bob";
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await alice.SearchFirstAsync(p => p.Name == "North"));
        directory.Valid = false;
        await Rejected(RemoteErrorCode.Unauthorized, async () => await bob.SearchFirstAsync(p => p.Name == "North"));
    }

    [TestMethod]
    public async Task ServerSearch_ProtobufRequiresAnExplicitStableMapping()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var manifest = Manifest() with { EnvelopeFormat = ProtobufObjectSerializer<IRemotePerson>.EnvelopeFormat };
        var registration = new TcpStoreRegistration("people", manifest, store);
        Assert.ThrowsExactly<ArgumentException>(() => registration.WithServerSearch(new PersonConfig(), CreateProtobufSerializer()));
        var factory = new SearchFactoryProbe();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            Stores = [registration.WithServerSearch(new PersonConfig(), CreateProtobufSerializer(true), new() { IndexFactory = factory })]
        });
        await using var local = new TcpRepository<IRemotePerson>(WithSerializer(host, CreateProtobufSerializer(), manifest));
        await local.SaveAsync(new RemotePerson { Name = "Smith", Score = 7 });
        Assert.IsNotNull(await local.SearchFirstAsync(x => x.Name == "Smith"));
        Assert.IsTrue(factory.Created.IsEmpty);
        await using var indexed = new TcpRepository<IRemotePerson>(WithSerializer(host, CreateProtobufSerializer(true), manifest));
        Assert.AreEqual(7, (await indexed.SearchFirstAsync(x => x.Name == "Smith"))!.Score);
        Assert.IsFalse(factory.Created.IsEmpty);
        Assert.IsNull(await indexed.SearchFirstAsync(x => x.Score > 7));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ServerSearch_ProjectedFieldsUseTheConfiguredSerializerAndRespectOwnership(bool protobuf)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new RecordTestStore(storage);
        var factory = new SearchFactoryProbe();
        var manifest = Manifest() with
        {
            EnvelopeFormat = protobuf ? ProtobufObjectSerializer<IRemotePerson>.EnvelopeFormat : Manifest().EnvelopeFormat
        };
        var codec = CreateProtobufSerializer();
        var registration = protobuf
            ? new TcpStoreRegistration("people", manifest, store).WithRecordAccess(new PersonConfig(), codec, ProfileFields, new ProfileRules())
            : ProfileRegistration(store);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            Stores = [registration.WithServerSearch(new() { IndexFactory = factory })]
        });
        var options = protobuf ? WithSerializer(host, codec, manifest).WithRecordAccess(ProfileFields) : Profiles(host);
        await using var alice = new TcpRepository<IRemotePerson>(options);
        await using var bob = new TcpRepository<IRemotePerson>(options with
        {
            Connection = options.Connection with { TokenProvider = Options(host, Token("parent-b")).Connection.TokenProvider }
        });
        await alice.SaveAsync(new RemotePerson { Name = "  Amy  " });
        await bob.SaveAsync(new RemotePerson { Name = "Beth" });
        var rereads = 0;
        store.Completed = request =>
        {
            if (request.Command == EncodedStoreCommand.GetMany) Interlocked.Increment(ref rereads);
        };
        var match = await alice.SearchFirstAsync(x => x.Score == 42 && x.Name == "Amy");
        Assert.AreEqual("Amy", match!.Name);
        Assert.AreEqual(0, Volatile.Read(ref rereads), "Projected matches should be decoded and projected only once.");
        Assert.IsFalse(factory.Created.IsEmpty);
        Assert.IsNull(await bob.SearchFirstAsync(x => x.Name == "Amy"));
        match.Name = "Ann";
        await alice.SaveAsync(match);
        var mine = await alice.SearchManyAsync(x => x.Score >= 42).ToListAsync();
        Assert.AreEqual("Ann", mine.Single().Name);
        Assert.AreEqual(42, mine.Single().Score);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ServerSearch_RejectsUndeclaredFieldsBeforeStorageAndKeepsTheViewPrivate(bool reuse)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new RecordTestStore(storage);
        var fields = new TcpRecordFields<IRemotePerson>("name-only", () => new RemotePerson()).Editable(x => x.Name);
        var registration = new TcpStoreRegistration("people", Manifest(), store).WithRecordAccess(new PersonConfig(),
            new BinaryObjectSerializer<IRemotePerson>(runtimeTypeAllowlist: new(typeof(RemotePerson))), fields, new ProfileRules());
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            Stores = [registration.WithServerSearch(new() { ReuseStableProjectedIndexes = reuse })]
        });
        var options = Options(host, Token("alice")).WithRecordAccess(fields);
        await using (var db = new TcpRepository<IRemotePerson>(options))
        {
            await db.SaveAsync(new RemotePerson { Name = "Amy" });
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => db.SearchFirstAsync(p => p.Score == 42));
            Assert.AreEqual(0, (await db.SearchFirstAsync(p => p.Name == "Amy"))!.Score);
        }
        var calls = 0;
        await using var lease = await TcpEncodedEnvelopeStore.OpenRepositoryLeaseAsync(
            options.Connection with { NegotiateServerSearch = true }, null, (transport, _) => transport.Dispose(), default);
        store.Completed = _ => Interlocked.Increment(ref calls);
        var hidden = new TcpQueryTranslator<IRemotePerson>().Translate(p => p.Score == 42, false, new(100, 65_536, 2048), null);
        Assert.IsNotNull(hidden);
        await Rejected(RemoteErrorCode.InvalidRequest, async () => await lease.ExecuteAsync(new()
        {
            Command = EncodedStoreCommand.Search, PageSize = 1, Payload = hidden
        }));
        Assert.AreEqual(0, Volatile.Read(ref calls));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task ServerSearch_RechecksIndividualPermissionsBeforeReturningResults(bool revokeDuringRead, bool projected)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new RecordTestStore(storage);
        var baseline = HostOptions(store);
        var allowed = true;
        await using var host = await TcpStoreHost.StartAsync(baseline with
        {
            Stores = [projected ? ProfileRegistration(store).WithServerSearch(new() { ReuseStableProjectedIndexes = true })
                : SearchRegistration(store)],
            AuthorizeIdentity = (identity, alias, operations) => baseline.AuthorizeIdentity!(identity, alias, operations)
                && (operations != (projected ? EncodedStoreCapabilities.GetMany | EncodedStoreCapabilities.Read : EncodedStoreCapabilities.GetMany)
                    || Volatile.Read(ref allowed))
        });
        await using var db = projected ? new TcpRepository<IRemotePerson>(Profiles(host)) : Client(host, "alice");
        await db.SaveAsync(new RemotePerson { Name = "Amy" });
        Assert.IsNotNull(await db.SearchFirstAsync(p => p.Name == "Amy"));
        var calls = 0;
        Volatile.Write(ref allowed, revokeDuringRead);
        store.Completed = request =>
        {
            if (request.Command != EncodedStoreCommand.GetMany) return;
            Interlocked.Increment(ref calls);
            Volatile.Write(ref allowed, false);
        };
        await Rejected(RemoteErrorCode.Unauthorized, async () => await db.SearchFirstAsync(p => p.Name == "Amy"));
        Assert.AreEqual(revokeDuringRead ? 1 : 0, Volatile.Read(ref calls));
        store.Completed = null;
        Volatile.Write(ref allowed, true);
        Assert.IsNotNull(await db.SearchFirstAsync(p => p.Name == "Amy"));
    }

    [TestMethod]
    public async Task ServerSearch_ContinuationIsBoundToOneOperationWithinOneLease()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [SearchRegistration(store)] });
        await using (var db = Client(host, "alice"))
            await db.SaveManyAsync([new RemotePerson { Name = "Amy" }, new RemotePerson { Name = "Bob" }]);
        var options = Options(host, Token("alice")).Connection with { NegotiateServerSearch = true };
        var query = new TcpQueryTranslator<IRemotePerson>().Translate(p => p.Score == 0, false, new(100, 65_536, 2048), null);
        await using var lease = await TcpEncodedEnvelopeStore.OpenRepositoryLeaseAsync(
            options, null, (transport, _) => transport.Dispose(), default);
        var page = await lease.ExecuteAsync(new() { Command = EncodedStoreCommand.Search, PageSize = 1, Payload = query });
        Assert.IsNotNull(page.NextAfterKey);
        await lease.ExecuteAsync(new() { Command = EncodedStoreCommand.Ping });
        await Rejected(RemoteErrorCode.InvalidRequest, async () => await lease.ExecuteAsync(new()
        {
            Command = EncodedStoreCommand.Search, AfterKey = page.NextAfterKey, PageSize = 1
        }));
    }
}
