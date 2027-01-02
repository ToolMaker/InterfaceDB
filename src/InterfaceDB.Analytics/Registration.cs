// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Analytics;

/// <summary>Key for an alternative executor serving one named data source.</summary>
public readonly record struct AnalyticsExecutorKey(string? DatabaseKey, string Name);

public sealed class AnalyticsOptions<T> where T : class
{
    internal readonly Dictionary<string, (AnalyticsQuery<T> Query, string? Executor)> Reports = new(StringComparer.Ordinal);
    public AnalyticsLimits Limits { get; set; } = new();

    /// <summary>Maintain this report on the default engine or a named executor for this store.</summary>
    public AnalyticsOptions<T> Maintain(string name, AnalyticsQuery<T> query, string? executor = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (executor is not null) ArgumentException.ThrowIfNullOrWhiteSpace(executor);
        AnalyticsModel<T>.Validate(query);
        if (!Reports.TryAdd(name, (query, executor)))
            throw new ArgumentException($"Report '{name}' is already registered.", nameof(name));
        return this;
    }
}

public static class AnalyticsRegistration
{
    public static IServiceCollection AddAnalytics<T>(this IServiceCollection services, string databaseKey,
        Action<AnalyticsOptions<T>>? configure = null) where T : class, IStoredContract<T>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseKey);
        return Register(services, databaseKey.Trim(), configure);
    }

    public static IServiceCollection AddAnalytics<T>(this IServiceCollection services,
        Action<AnalyticsOptions<T>>? configure = null) where T : class, IStoredContract<T>
        => Register(services, null, configure);

    private static IServiceCollection Register<T>(IServiceCollection services, string? key,
        Action<AnalyticsOptions<T>>? configure) where T : class, IStoredContract<T>
    {
        ArgumentNullException.ThrowIfNull(services);
        AnalyticsModel<T>.ValidateContract();
        var options = new AnalyticsOptions<T>();
        configure?.Invoke(options);
        var limits = options.Limits ?? throw new ArgumentNullException(nameof(options.Limits));
        if (limits.MaximumRows < 1 || limits.MaximumGroups < 1)
            throw new ArgumentOutOfRangeException(nameof(configure), "Analytics limits must be positive.");
        var reports = options.Reports.ToArray();
        if (services.Any(d => d.ServiceType == typeof(IAnalyticsRepository<T>) && Equals(d.ServiceKey, key)))
            throw new InvalidOperationException("Analytics is already registered for this store.");

        // Resolve named executors at composition time. Only the report itself opens lazily.
        static Lazy<IAnalyticsReport> Defer(IAnalyticsExecutor<T> selected, AnalyticsQuery<T> query, AnalyticsLimits bounds)
            => new(() => selected.Open(query, bounds, maintain: true));

        IAnalyticsRepository<T> Create(IServiceProvider provider)
        {
            var executor = provider.GetKeyedService<IAnalyticsExecutor<T>>(key)
                ?? new LocalAnalyticsExecutor<T>(provider.GetKeyedService<IAnalyticsIndexSource<T>>(key)
                    ?? new IndexedAnalyticsSource<T>(provider.GetRequiredKeyedService<IRepository<T>>(key)));
            var named = new Dictionary<string, Lazy<IAnalyticsReport>>(reports.Length, StringComparer.Ordinal);
            foreach (var (reportName, definition) in reports)
            {
                var selected = definition.Executor is { } name
                    ? provider.GetRequiredKeyedService<IAnalyticsExecutor<T>>(new AnalyticsExecutorKey(key, name))
                    : executor;
                named.Add(reportName, Defer(selected, definition.Query, limits));
            }
            return new AnalyticsRepository<T>(executor, named, limits);
        }

        return key is null ? services.AddSingleton(Create)
            : services.AddKeyedSingleton<IAnalyticsRepository<T>>(key, (provider, _) => Create(provider));
    }
}
