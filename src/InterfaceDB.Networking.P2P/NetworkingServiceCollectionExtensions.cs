using Idb.Libraries.Abstractions.Services.Networking;
using Idb.Networking.Groups;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Idb.Networking;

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

    /// <summary>Source-compatible alias for applications using the earlier P2P preview.</summary>
    public static IServiceCollection AddInterfaceDbAdaptiveNetworking(this IServiceCollection services,
        RoutingOptions? options = null, GroupingOptions? grouping = null) =>
        services.AddInterfaceDbP2PNetworking(options, grouping);
}
