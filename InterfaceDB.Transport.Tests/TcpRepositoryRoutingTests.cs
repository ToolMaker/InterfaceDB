// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    public async Task RoutingIsOptionalAndResolvesThroughTheContainerAtConnectionTime()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await Host(store);
        var options = Options(host, Token("parent-a"));
        var flow = new NetworkFlow("a", "service", "people");
        var binding = new TcpRouteBinding(flow, new Dictionary<string, DnsEndPoint>());
        var configured = options with { Connection = options.Connection with { Routing = binding } };
        var manager = new ObservingNetworkManager();
        var services = new ServiceCollection().AddSingleton<INetworkManager>(manager);
        services.AddTcpRepository(configured, "managed");
        services.AddTcpRepository(options, "unchanged");
        await using var provider = services.BuildServiceProvider();
        var managed = provider.GetRequiredKeyedService<IRepository<IRemotePerson>>("managed");
        var unchanged = provider.GetRequiredKeyedService<IRepository<IRemotePerson>>("unchanged");
        Assert.IsNull(manager.Last);
        await unchanged.SaveAsync(new RemotePerson { Name = "direct" });
        Assert.IsNull(manager.Last);
        Assert.AreEqual("direct", (await managed.QuerySingleAsync(_ => true)).Name);
        Assert.AreEqual(flow, manager.Last);
        Assert.IsNull(binding.Manager);
    }

    private sealed class ObservingNetworkManager : INetworkManager
    {
        public NetworkFlow? Last { get; private set; }
        public NetworkRoute GetRoute(NetworkFlow flow)
        {
            Last = flow;
            return new(flow);
        }
    }
}
