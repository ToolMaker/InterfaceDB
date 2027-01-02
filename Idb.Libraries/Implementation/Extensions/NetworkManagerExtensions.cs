// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InterfaceDB.Networking.Routing;

public static class NetworkManagerExtensions
{
    /// <summary>Register direct routing unless a network manager was already supplied.</summary>
    public static IServiceCollection AddInterfaceDbNetworking(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<INetworkManager, BasicNetworkManager>();
        return services;
    }
}
