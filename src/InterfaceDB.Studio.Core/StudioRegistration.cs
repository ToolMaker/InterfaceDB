// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InterfaceDB.Tools.Designer.Workspace;

public static class StudioRegistration
{
    public static IServiceCollection AddInterfaceDbStudio(this IServiceCollection services, StudioAccessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.TryAddSingleton<IStudioAccessPolicy, StudioAccessPolicy>();
        services.TryAddScoped<IStudioHost, StudioHost>();
        services.TryAddScoped(sp => sp.GetRequiredService<IStudioHost>() as IStudioLayerHost
            ?? throw new NotSupportedException("The configured Studio host does not offer layer operations."));
        services.TryAddSingleton<IGroup, StreamingGroup>();
        services.TryAddSingleton<IStudioCacheFills, StudioCacheFills>();
        services.TryAddSingleton(sp => StudioCaches.Pages(sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(sp => StudioCaches.Reports(sp.GetRequiredService<TimeProvider>()));
        return services;
    }

    /// <summary>Only return an authorized repository for the validated caller. Return null to omit its metadata too.
    /// Do not open a raw store or switch accounts as a side effect of this callback.</summary>
    public static IServiceCollection AddStudioRepository<T>(this IServiceCollection services, StudioStoreOptions options,
        Func<IServiceProvider, AuthenticatedIdentity, StudioRepository<T>?> resolve)
        where T : class, IStoredContract<T>
    {
        ArgumentNullException.ThrowIfNull(resolve);
        ArgumentNullException.ThrowIfNull(options);
        if (!StudioLimits.ValidAlias(options.Alias)) throw new ArgumentException("Invalid Studio alias.");
        var alias = options.Alias;
        var key = options.RepositoryKey ?? alias;
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (options.Fields is null || options.Fields.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Studio fields must be named properties.");
        var fields = options.Fields.ToArray();
        var types = options.Implementations?.ToArray();
        if (options.Layers is { Dimensions: null } or { Measures: null })
            throw new ArgumentException("Studio layer field lists cannot be null.");
        var layer = options.Layers is { } candidate
            ? candidate with { Dimensions = [.. candidate.Dimensions], Measures = [.. candidate.Measures] }
            : null;
        services.AddKeyedSingleton<StudioSchema<T>>(alias, (sp, _) =>
        {
            var registered = sp.GetKeyedService<StoredRuntimeTypeAllowlist<T>>(key);
            var runtimeTypes = types is null ? registered ?? StoredRuntimeTypeAllowlist<T>.Default
                : new StoredRuntimeTypeAllowlist<T>(types);
            if (registered is not null && runtimeTypes.RuntimeTypes.Except(registered.RuntimeTypes).Any())
                throw new InvalidOperationException("Studio cannot add implementations to the repository's allowlist.");
            return new StudioSchema<T>(alias, key, fields, runtimeTypes.RuntimeTypes, layer);
        }).AddScoped<IStudioSource>(sp =>
        {
            // A duplicate alias must fail rather than select the last registration.
            var schema = sp.GetKeyedServices<StudioSchema<T>>(alias).Single();
            return new StudioSource<T>(schema, id => resolve(sp, id), layer,
                sp.GetRequiredService<IGroup>(), sp.GetRequiredService<ICache<StudioPage>>(),
                sp.GetRequiredService<ICache<GroupResult>>(), sp.GetRequiredService<IStudioCacheFills>(),
                sp.GetRequiredService<TimeProvider>());
        });
        return services;
    }

    /// <summary>Use only for an explicitly shared, application-owned repository with no user or membership restriction.</summary>
    public static IServiceCollection AddSharedStudioRepository<T>(this IServiceCollection services,
        StudioStoreOptions options, string authority, Func<AuthenticatedIdentity, bool> authorize)
        where T : class, IStoredContract<T>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authority);
        ArgumentNullException.ThrowIfNull(authorize);
        return services.AddStudioRepository<T>(options, (sp, identity) =>
            identity.SecurityIdentity?.Authority == authority && authorize(identity)
                ? StudioRepository<T>.Shared(sp.GetRequiredKeyedService<IRepository<T>>(options.RepositoryKey ?? options.Alias), authority)
                : null);
    }
}
