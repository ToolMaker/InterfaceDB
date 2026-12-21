using System.Globalization;
using Idb.Libraries.Abstractions.Services.Networking;
using Idb.Networking;
using Idb.Networking.Groups;
using InterfaceDB.Networking.Demo;
using Microsoft.Extensions.DependencyInjection;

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
