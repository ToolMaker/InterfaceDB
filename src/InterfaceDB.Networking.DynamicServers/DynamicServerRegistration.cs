// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Groups;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InterfaceDB.Networking.DynamicServers;

public static class DynamicServerRegistration
{
    /// <summary>Register server-only routing. Supply the approved IServerShell instances
    /// and a probe. Use one async DI scope per match and await its disposal.</summary>
    public static IServiceCollection AddInterfaceDbDynamicServers(this IServiceCollection services,
        DynamicServerOptions? options = null, GroupingOptions? grouping = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        options ??= new();
        options.Validate();
        NetworkManagerRegistration.AddSharedServices<ServerDirectory>(services, grouping);
        services.TryAddSingleton(options);
        services.TryAddSingleton<IShellOperations, ShellOperations>();
        services.TryAddScoped<ServerDirectory>();
        services.TryAddScoped<IServerDirectory>(sp => sp.GetRequiredService<ServerDirectory>());
        services.TryAddScoped<IPublicationPlanner>(sp => sp.GetRequiredService<ServerDirectory>());
        services.Replace(ServiceDescriptor.Scoped<INetworkManager>(sp => sp.GetRequiredService<ServerDirectory>()));
        services.TryAddScoped<IServerDemandCalculator, ServerDemandCalculator>();
        services.TryAddScoped<IServerFleet, ServerFleet>();
        services.TryAddScoped<IServerPlanner, ServerPlanner>();
        services.TryAddScoped<IServerRouteTester, ServerRouteTester>();
        services.TryAddScoped<IDynamicServerManager, DynamicServerManager>();
        return services;
    }
}
