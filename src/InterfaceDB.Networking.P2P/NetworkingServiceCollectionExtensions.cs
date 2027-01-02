// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.P2P.Groups;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Groups;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InterfaceDB.Networking.P2P;

public static class NetworkingServiceCollectionExtensions
{
    /// <summary>Use a singleton adaptive routing table instead of direct routing. Register an
    /// IRouteProbe or IProbeChannel for the application's authorised transport. Start the
    /// controller explicitly with RefreshAllAsync or RunAsync.</summary>
    public static IServiceCollection AddInterfaceDbP2PNetworking(this IServiceCollection services,
        RoutingOptions? options = null, GroupingOptions? grouping = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        options ??= new();
        options.Validate();
        NetworkManagerRegistration.AddSharedServices<RoutingTable>(services, grouping);
        services.TryAddSingleton(options);
        services.TryAddSingleton<IPathDiscovery, RegionalPathDiscovery>();
        services.TryAddSingleton<INodeAdmissionPolicy, RegionAdmissionPolicy>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRoutePolicy, RealTimePolicy>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRoutePolicy, ApplicationPolicy>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRoutePolicy, BatchPolicy>());
        services.TryAddSingleton<RoutingTable>();
        services.TryAddSingleton<IRouteStore>(sp => sp.GetRequiredService<RoutingTable>());
        services.TryAddSingleton<INetworkTopology>(sp => sp.GetRequiredService<RoutingTable>());
        services.TryAddSingleton<IRelayBandwidthMonitor>(sp => sp.GetRequiredService<RoutingTable>());
        services.TryAddSingleton<IPublicationPlanner>(sp => sp.GetRequiredService<RoutingTable>());
        services.TryAddSingleton<IRouteController, RouteController>();
        services.Replace(ServiceDescriptor.Singleton<INetworkManager>(sp => sp.GetRequiredService<RoutingTable>()));
        services.TryAddScoped<IGroupPlanner, GroupPlanner>();
        services.TryAddScoped<IGroupCoordinator, GroupCoordinator>();
        return services;
    }
}
