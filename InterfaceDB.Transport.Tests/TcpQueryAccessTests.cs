// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB


using System.Collections.Concurrent;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private sealed class Visibility(string hidden) : IPropertyAccessPolicy
    {
        internal readonly ConcurrentQueue<QueryAccessRequest> Requests = new();
        public bool IsAllowed(in QueryAccessRequest request)
        {
            Requests.Enqueue(request);
            return request.Operation != QueryAccessOperation.Read || request.PropertyPath != hidden;
        }
    }

    [TestMethod]
    public async Task PropertyAccessChecksAuthenticatedResultFieldsBeforeAnyIndexLookup()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var fields = new Visibility(nameof(IRemotePerson.Score));
        var indexes = new SearchFactoryProbe();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            Stores = [SearchRegistration(store, new() { QueryAccessPolicy = fields, IndexFactory = indexes })]
        });
        await using var client = Client(host, "alice");
        await client.SaveAsync(new RemotePerson { Name = "Alice", Score = 3 });
        await Rejected(RemoteErrorCode.Unauthorized, async () => await client.SearchFirstAsync(x => x.Name == "Alice"));
        Assert.IsTrue(indexes.Created.IsEmpty);
        var check = fields.Requests.Single(x => x.PropertyPath == nameof(IRemotePerson.Score));
        Assert.AreEqual(QueryAccessOperation.Read, check.Operation);
        Assert.AreEqual("alice", check.Identity?.UserId);
        Assert.AreEqual("people", check.Store);
        Assert.IsFalse(string.IsNullOrEmpty(check.Scope));

        await using var restricted = new TcpRepository<IRemotePerson>(Options(host, Token("alice")) with { QueryAccessPolicy = fields });
        fields.Requests.Clear();
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await restricted.QueryFirstByStorageKeyAsync("missing"));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await restricted.QueryManyAsync(_ => true).ToListAsync());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await restricted.QueryFirstAsync(x => x.Score > 0));
        Assert.IsTrue(fields.Requests.All(x => x.Identity is null));
    }

    [TestMethod]
    public async Task PropertyAccessReadsOnlyApprovedRecordViewFieldsOnBothSides()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var fields = new Visibility(nameof(ITcpSearchCustomer.Active));
        var registration = new TcpStoreRegistration("people", Customers, new RecordTestStore(storage))
            .WithRecordAccess(new CustomerConfig(),
                new BinaryObjectSerializer<ITcpSearchCustomer>(runtimeTypeAllowlist: new(typeof(TcpSearchCustomer))),
                CustomerView, new CustomerWrites()).WithServerSearch(new() { QueryAccessPolicy = fields });
        await using var host = await TcpStoreHost.StartAsync(HostOptions(storage) with { Stores = [registration] });
        await using var client = new TcpRepository<ITcpSearchCustomer>(CustomerOptions(host).WithRecordAccess(CustomerView)
            with { QueryAccessPolicy = fields });
        await client.SaveAsync(new TcpSearchCustomer { Name = "Alice", Score = 5, Note = "Hello" });
        var person = await client.SearchFirstAsync(x => x.Score == 5);
        Assert.IsNotNull(person);
        Assert.AreEqual("Alice", person.Name);
        Assert.IsTrue(fields.Requests.Any(x => x.Identity is not null && x.Operation == QueryAccessOperation.Read));
        Assert.IsTrue(fields.Requests.Any(x => x.Identity is null && x.Operation == QueryAccessOperation.Read));
        Assert.IsFalse(fields.Requests.Any(x => x.PropertyPath == nameof(ITcpSearchCustomer.Active)));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await client.QueryFirstAsync(x => x.Active));
    }

    private sealed class FieldAccess : IQueryAccessPolicy
    {
        internal readonly ConcurrentQueue<QueryAccessRequest> Requests = new();
        internal int Allowed;
        public bool IsAllowed(in QueryAccessRequest request)
        {
            Requests.Enqueue(request);
            return Interlocked.Decrement(ref Allowed) >= 0;
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ServerSearch_ChecksTheAuthenticatedAccountBeforeLookupAndAgainOnContinuation(bool directory)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var fields = new FieldAccess();
        var indexes = new SearchFactoryProbe();
        var server = HostOptions(store) with
        {
            Stores = [SearchRegistration(store, new() { QueryAccessPolicy = fields, IndexFactory = indexes })]
        };
        if (directory) server = server with
        {
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, TokenValidator = null,
            AuthenticationProvider = new DirectoryAuthentication(),
            AuthorizeIdentity = (id, _, _) => id.SecurityIdentity is not null,
            DefaultAccessPolicy = new DelegateDataAccessPolicy(ctx => ctx.Identity?.SecurityIdentity is { } actor
                ? DataAccessScope.Partitioned(actor.Authority, actor.Memberships["Family"].Single()) : null)
        };
        await using var host = await TcpStoreHost.StartAsync(server);
        var options = Options(host, Token("alice"));
        var connection = options.Connection with { Limits = new() { MaximumPageItems = 1 } };
        var login = new DirectoryLogin("alice");
        if (directory) connection = connection with
        {
            TokenProvider = null, AuthenticationMode = TcpStoreAuthenticationMode.Provider,
            CredentialsProvider = login, AccountSession = login
        };
        await using var client = new TcpRepository<IRemotePerson>(options with { Connection = connection });
        await client.SaveManyAsync(Enumerable.Range(1, 3).Select(n => new RemotePerson { Name = "Smith", Score = n }));
        await Rejected(RemoteErrorCode.Unauthorized, async () => await client.SearchFirstAsync(x => x.Name == "Smith"));
        Assert.IsTrue(indexes.Created.IsEmpty);
        var check = fields.Requests.Single();
        Assert.AreEqual("people", check.Store);
        Assert.IsFalse(string.IsNullOrEmpty(check.Scope));
        Assert.AreEqual("alice", check.Identity?.UserId);
        Assert.AreEqual("Name", check.PropertyPath);
        if (directory) Assert.AreEqual("north", check.Identity!.Value.Memberships["Family"].Single());
        fields.Requests.Clear();
        fields.Allowed = 1;
        await Rejected(RemoteErrorCode.Unauthorized, async () =>
        {
            await foreach (var item in client.SearchManyAsync(x => x.Name == "Smith")) Assert.Fail("Partial result.");
        });
        Assert.HasCount(2, fields.Requests);
        fields.Allowed = 10;
        Assert.IsNotNull(await client.SearchFirstAsync(x => x.Name == "Smith"));
    }

    private sealed class CombinedAccess : IDataAccessPolicy, IQueryAccessPolicy
    {
        private readonly SubjectDataAccessPolicy _subjects = new();
        public DataAccessScope? Authorize(DataAccessContext context) => _subjects.Authorize(context);
        public bool IsAllowed(in QueryAccessRequest request) =>
            request.Identity?.UserId == "alice" && request.PropertyPath == nameof(IRemotePerson.Name);
    }

    [TestMethod]
    public async Task ServerSearch_ComposesStorePolicyWithSeparateQueryRule()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var additional = new FieldAccess { Allowed = 1 };
        var registration = SearchRegistration(store, new() { QueryAccessPolicy = additional }) with
        {
            AccessPolicy = new CombinedAccess()
        };
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [registration] });
        await using var client = Client(host, "alice");
        await client.SaveAsync(new RemotePerson { Name = "North", Score = 12 });
        await Rejected(RemoteErrorCode.Unauthorized, async () => await client.SearchFirstAsync(x => x.Score == 12));
        Assert.IsTrue(additional.Requests.IsEmpty);
        Assert.IsNotNull(await client.SearchFirstAsync(x => x.Name == "North"));
        await Rejected(RemoteErrorCode.Unauthorized, async () => await client.SearchFirstAsync(x => x.Name == "North"));
        Assert.HasCount(2, additional.Requests);
    }

    [TestMethod]
    public async Task ServerSearch_ClientGateAndProjectionRejectBeforeNetwork()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store));
        var access = new FieldAccess();
        await using var client = new TcpRepository<IRemotePerson>(Options(host, Token("alice")) with { QueryAccessPolicy = access });
        var stream = client.SearchManyAsync(x => x.Name == "Smith");
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await stream.ToListAsync());
        Assert.IsNull(access.Requests.Single().Identity);
        await using var projected = new TcpRepository<ITcpSearchCustomer>(CustomerOptions(host).WithRecordAccess(CustomerView));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => projected.QueryManyAsync(x => x.Score > 2 || x.Active));
    }
}
