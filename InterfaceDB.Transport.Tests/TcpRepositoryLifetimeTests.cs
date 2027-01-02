// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private sealed class LoginName
    {
        public required string Subject { get; set; }
    }

    [TestMethod]
    public async Task TcpLifetime_ScopedSerializerIsResolvedFromLoginAndAmbiguityIsRejected()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await Host(store);
        var options = Options(host, Token("parent-a"));
        var services = new ServiceCollection();
        services.AddKeyedScoped<IObjectSerializer<IRemotePerson>>("format", (_, _) => new MarkerSerializer(useMarker: false));
        services.AddScopedTcpRepository<IRemotePerson>("people", _ => options, serializerKey: "format");
        services.AddScopedTcpRepository<IRemotePerson>("ambiguous",
            _ => options with { Serializer = new MarkerSerializer() }, serializerKey: "format");
        services.AddScopedTcpRepository<IRemotePerson>("migration", _ => options, registerKeyMigration: true);
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var a = provider.CreateAsyncScope();
        await using var b = provider.CreateAsyncScope();
        var first = (MarkerSerializer)a.ServiceProvider.GetRequiredKeyedService<IObjectSerializer<IRemotePerson>>("format");
        var second = (MarkerSerializer)b.ServiceProvider.GetRequiredKeyedService<IObjectSerializer<IRemotePerson>>("format");
        await a.ServiceProvider.GetRequiredKeyedService<IRepository<IRemotePerson>>("people")
            .SaveAsync(new RemotePerson { Name = "written" });
        Assert.IsTrue(first.Writes > 0);
        Assert.AreEqual(0, second.Writes);
        Assert.ThrowsExactly<ArgumentException>(() =>
            a.ServiceProvider.GetRequiredKeyedService<IRepository<IRemotePerson>>("ambiguous"));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            a.ServiceProvider.GetRequiredKeyedService<IRepository<IRemotePerson>>("migration"));
    }

    [TestMethod]
    public async Task TcpLifetime_LoginOwnsOneRepositoryAndAccountAcrossAliases()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await Host(store);
        var created = 0;
        var services = new ServiceCollection()
            .AddScoped(_ => new LoginName { Subject = "parent-a" })
            .AddScoped<INetworkManager>(_ => new ObservingNetworkManager());
        services.AddScopedTcpRepository<IRemotePerson>("people", sp =>
        {
            created++;
            var user = sp.GetRequiredService<LoginName>().Subject;
            var options = Options(host, Token(user));
            var route = new TcpRouteBinding(new NetworkFlow(user, "service", "people"), new Dictionary<string, DnsEndPoint>());
            return options with { Connection = options.Connection with { Routing = route } };
        });
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await using var second = root.CreateAsyncScope();
        var bob = second.ServiceProvider;
        bob.GetRequiredService<LoginName>().Subject = "parent-b";
        var b = bob.GetRequiredService<IRepository<IRemotePerson>>();
        IRepository<IRemotePerson> a;
        await using (var first = root.CreateAsyncScope())
        {
            var alice = first.ServiceProvider;
            a = alice.GetRequiredService<IRepository<IRemotePerson>>();
            Assert.AreSame(a, alice.GetRequiredKeyedService<TcpRepository<IRemotePerson>>("people"));
            Assert.AreSame(a, alice.GetRequiredKeyedService<IEnvelopeMetadataRepository<IRemotePerson>>("people"));
            Assert.AreSame<object>(a, alice.GetRequiredService<ITcpRecordReader<IRemotePerson>>());
            Assert.AreNotSame(a, b);
            Assert.AreSame(alice.GetRequiredService<ITcpRepositoryFactory<IRemotePerson>>(),
                bob.GetRequiredService<ITcpRepositoryFactory<IRemotePerson>>());
            Assert.AreNotSame(alice.GetRequiredKeyedService<IObjectSerializer<IRemotePerson>>("people"),
                bob.GetRequiredKeyedService<IObjectSerializer<IRemotePerson>>("people"));
            var saved = await a.SaveAsync(new RemotePerson { Name = "private-a" });
            Assert.IsNull(await b.QueryFirstByStorageKeyAsync(saved.Envelope!.EnvelopeCacheKey));
            Assert.AreEqual(new NetworkFlow("parent-a", "service", "people"),
                ((ObservingNetworkManager)alice.GetRequiredService<INetworkManager>()).Last);
            Assert.AreEqual(new NetworkFlow("parent-b", "service", "people"),
                ((ObservingNetworkManager)bob.GetRequiredService<INetworkManager>()).Last);
        }
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await a.QueryFirstAsync(_ => true));
        await b.SaveAsync(new RemotePerson { Name = "private-b" });
        Assert.AreEqual("private-b", (await b.QuerySingleAsync(_ => true)).Name);
        Assert.AreEqual(2, created);
    }

    [TestMethod]
    public async Task TcpLifetime_RootCannotCaptureLoginEvenWithValidationOff()
    {
        var services = new ServiceCollection();
        var called = false;
        services.AddScopedTcpRepository<IRemotePerson>("people", _ =>
        {
            called = true;
            throw new InvalidOperationException();
        });
        await using var root = services.BuildServiceProvider(validateScopes: false);
        Assert.ThrowsExactly<InvalidOperationException>(() => root.GetRequiredService<IRepository<IRemotePerson>>());
        Assert.ThrowsExactly<InvalidOperationException>(() => root.GetRequiredKeyedService<IObjectSerializer<IRemotePerson>>("people"));
        Assert.IsFalse(called);
    }

    [TestMethod]
    public async Task TcpLifetime_SingleAccountProviderKeepsOneRepositoryPerKey()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await Host(store);
        var options = Options(host, Token("parent-a"));
        var services = new ServiceCollection().AddTcpRepository(options, "one").AddTcpRepository(options, "two");
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await using var scope = root.CreateAsyncScope();
        var first = root.GetRequiredService<IRepository<IRemotePerson>>();
        Assert.AreSame<object>(first, scope.ServiceProvider.GetRequiredKeyedService<ITcpRecordReader<IRemotePerson>>("one"));
        Assert.AreNotSame(first, scope.ServiceProvider.GetRequiredKeyedService<IRepository<IRemotePerson>>("two"));
    }

    [TestMethod]
    public async Task TcpLifetime_HostReusesOnlyStorageWithCompatiblePayloadLimit()
    {
        var codec = new BinaryObjectSerializer<IRemotePerson>(runtimeTypeAllowlist: new(typeof(RemotePerson)));
        var factory = new TcpRecordStorageFactory<IRemotePerson>("people", Manifest(), new PersonConfig(), codec, null);
        var alice = DataAccessScope.Partitioned(Issuer, "parent-a");
        var bob = DataAccessScope.Partitioned(Issuer, "parent-b");
        var first = await factory.ResolveAsync(alice, 65536, default);
        Assert.AreSame(first, await factory.ResolveAsync(bob, 65536, default));
        var bytes = first.Store("record", 1, null, new RemotePerson { Name = "larger-than-one-byte" }, null, out _);
        var small = await factory.ResolveAsync(bob, 1, default);
        Assert.AreNotSame(first, small);
        Assert.ThrowsExactly<InvalidDataException>(() => small.Read("record", bytes, 1));
        Assert.AreEqual("larger-than-one-byte", first.Read("record", bytes, 1).Name);
    }
}
