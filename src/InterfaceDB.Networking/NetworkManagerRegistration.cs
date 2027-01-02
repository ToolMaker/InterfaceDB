// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Routing.Groups;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InterfaceDB.Networking.Routing;

/// <summary>Shared registration for manager implementations. A container owns one routing
/// profile. Different profiles can run in separate service providers.</summary>
public static class NetworkManagerRegistration
{
    private sealed record Profile(Type Manager);

    public static void AddSharedServices<TManager>(IServiceCollection services, GroupingOptions? grouping)
        where TManager : class, INetworkManager
    {
        ArgumentNullException.ThrowIfNull(services);
        grouping ??= new();
        grouping.Validate();
        var existing = services.FirstOrDefault(d => d.ServiceType == typeof(Profile))?.ImplementationInstance;
        if (existing is Profile other && other.Manager != typeof(TManager))
            throw new InvalidOperationException("Choose one InterfaceDB networking profile per service provider.");
        services.TryAddSingleton(new Profile(typeof(TManager)));
        services.TryAddSingleton(grouping);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IRouteProbe, EchoRouteProbe>();
        // The built-ins use immutable settings and keep all per-match data on the call.
        // A caller-supplied options factory can still be scoped to a match.
        var settings = services.Last(d => !d.IsKeyedService && d.ServiceType == typeof(GroupingOptions));
        if (settings.Lifetime == ServiceLifetime.Singleton)
        {
            services.TryAddSingleton<IInteractionGrouper, InteractionGrouper>();
            services.TryAddSingleton<IHostSelectionPolicy, HostSelectionPolicy>();
        }
        else
        {
            services.TryAddScoped<IInteractionGrouper, InteractionGrouper>();
            services.TryAddScoped<IHostSelectionPolicy, HostSelectionPolicy>();
        }
        if (!services.Any(d => !d.IsKeyedService && d.ServiceType == typeof(IGroupHandover)))
        {
            services.AddScoped<LocalGroupHandover>();
            services.AddScoped<IGroupHandover>(sp => sp.GetRequiredService<LocalGroupHandover>());
            services.TryAddScoped<ILocalGroupState>(sp => sp.GetRequiredService<LocalGroupHandover>());
        }
    }
}
