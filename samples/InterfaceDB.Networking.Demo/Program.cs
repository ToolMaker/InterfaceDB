// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Globalization;
using InterfaceDB.Networking.P2P;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Groups;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Samples.Networking;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args is ["--measure-loopback"])
        {
            await LoopbackBandwidth.RunAsync();
            return;
        }

        Console.WriteLine("InterfaceDB.Networking | Synthetic network trace, no external connections");
        using var provider = new ServiceCollection()
            .AddSingleton<IRouteProbe, TraceProbe>()
            .AddInterfaceDbP2PNetworking(grouping: new() { InteractionRadius = 15 })
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var topology = provider.GetRequiredService<INetworkTopology>();
        var controller = provider.GetRequiredService<IRouteController>();
        var manager = provider.GetRequiredService<INetworkManager>();

        using var average = new ServiceCollection().AddInterfaceDbP2PNetworking(grouping: new()
        {
            InteractionRadius = 15,
            Objective = PlacementObjective.LowestMeanRtt
        }).BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        using (var averageMatch = average.CreateScope())
        using (var match = provider.CreateScope())
        {
            await ClosingCircle.RunAsync(topology, controller,
                match.ServiceProvider.GetRequiredService<IGroupCoordinator>(),
                match.ServiceProvider.GetRequiredService<ILocalGroupState>(),
                averageMatch.ServiceProvider.GetRequiredService<IGroupCoordinator>());
        }
        await PeerHub.RunAsync(topology, controller, manager);
        await MemoryHub.RunAsync();
    }
}
