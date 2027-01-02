// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InterfaceDB.Repositories;

public static class RepositoryWriteQueueExtensions
{
    /// <summary>
    /// Register after the keyed repository. The queue shares its lifetime and drains before
    /// that repository is released. Dispose the container or login scope asynchronously.
    /// Register a custom keyed IWriteSnapshotter first for non-scalar contracts.
    /// </summary>
    public static IServiceCollection AddRepositoryWriteQueue<T>(this IServiceCollection services,
        string databaseKey, RepositoryWriteQueueOptions? options = null) where T : class, IStoredContract<T>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseKey);
        var lifetime = services.LastOrDefault(d => d.IsKeyedService && Equals(databaseKey, d.ServiceKey)
            && d.ServiceType == typeof(IRepository<T>))?.Lifetime
            ?? throw new InvalidOperationException("Register the keyed repository before adding its write queue.");
        if (lifetime == ServiceLifetime.Transient)
            throw new InvalidOperationException("A write queue needs a scoped or singleton repository.");
        services.TryAdd(ServiceDescriptor.DescribeKeyed(typeof(IWriteSnapshotter<T>), databaseKey,
            static (_, _) => new ScalarWriteSnapshotter<T>(), lifetime));
        services.TryAdd(ServiceDescriptor.DescribeKeyed(typeof(IRepositoryWriteQueue<T>), databaseKey,
            (provider, key) => new RepositoryWriteQueue<T>(
                provider.GetRequiredKeyedService<IRepository<T>>(key),
                provider.GetRequiredKeyedService<IWriteSnapshotter<T>>(key),
                options ?? new()), lifetime));
        return services;
    }
}
