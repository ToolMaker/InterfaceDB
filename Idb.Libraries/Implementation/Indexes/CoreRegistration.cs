// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage.Memory;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using InterfaceDB.Engine.Queries;

namespace InterfaceDB.Engine.Indexes;

// Only the factories are shared. The contract, each runtime type, a supplemental
// relationship and each authorized server partition own independent repositories.
internal sealed record SearchIndexServices(IPropertyIndexFactory Properties, IIndexRepositoryFactory Repositories,
    ITextEmbeddingProvider? Embeddings = null, ITextEmbeddingResolver? Resolver = null, IMultiIndexRanker? Ranker = null,
    IVectorIndexFactory? Vectors = null, PageServices? Paging = null, IOrderedPageIndexFactory? Ordered = null,
    IQueryAccessPolicy? Access = null, object? Store = null, IIndexStartupPolicy? StartupPolicy = null,
    IIndexRecoveryPolicy? RecoveryPolicy = null, IIndexStatistics? Statistics = null,
    IRuntimeSearchIndexStoreFactory? Stores = null)
{
    private IRuntimeSearchIndexStoreFactory Factory => Stores ?? RuntimeSearchIndexStoreFactory.Default;

    internal ITypedSearchIndex<T> Create<T>(SearchQueryPlannerOptions? planner,
        IReadOnlyList<SearchIndexDefinition>? definitions = null) where T : class
        => Factory.Create<T>(this, planner, definitions)
            ?? throw new InvalidOperationException("The index factory returned no store.");

    internal IRuntimeSearchIndexStore CreateRuntime(Type implementation, SearchQueryPlannerOptions planner)
        => Factory.CreateRuntime(implementation, this, planner)
            ?? throw new InvalidOperationException("The runtime index factory returned no store.");

    internal PageServices Pages => Paging ?? PageServices.Default;
    internal IOrderedPageIndexFactory OrderedFactory => Ordered ?? Properties as IOrderedPageIndexFactory ?? OrderedPageIndexFactory.Instance;
    internal IVectorIndexFactory VectorFactory => Vectors ?? Properties as IVectorIndexFactory ?? ExactVectorIndexFactory.Instance;
    internal static SearchIndexServices Default { get; } =
        new(ManagedPropertyIndexFactory.Instance, ResidentStoreFactory.Instance);
}

internal static class CoreRegistration
{
    internal static void AddCoreDefaults(this IServiceCollection services)
    {
        services.TryAddSingleton(typeof(IObjectChangeTrackerFactory<>), typeof(ObjectChangeTrackerFactory<>));
        services.TryAddSingleton<IIndexRecoveryPolicy>(SelfHealingIndexPolicy.Instance);
        services.TryAddSingleton<IRuntimeSearchIndexStoreFactory>(RuntimeSearchIndexStoreFactory.Default);
        services.TryAddSingleton(SearchIndexServices.Default.Properties);
        services.TryAddSingleton(SearchIndexServices.Default.Repositories);
    }

    internal static SearchIndexServices IndexFactory(this IServiceProvider services, object? databaseKey)
    {
        var properties = databaseKey is null ? null : services.GetKeyedService<IPropertyIndexFactory>(databaseKey);
        IPropertyIndexFactory? global = null;
        IPropertyIndexFactory? Global() => global ??= services.GetService<IPropertyIndexFactory>();
        return new(properties ?? (global = services.GetRequiredService<IPropertyIndexFactory>()),
            services.GetKeyedService<IIndexRepositoryFactory>(databaseKey)
                ?? services.GetRequiredService<IIndexRepositoryFactory>(),
            services.GetKeyedService<ITextEmbeddingProvider>(databaseKey) ?? services.GetService<ITextEmbeddingProvider>(),
            services.GetKeyedService<ITextEmbeddingResolver>(databaseKey) ?? services.GetService<ITextEmbeddingResolver>(),
            services.GetKeyedService<IMultiIndexRanker>(databaseKey) ?? services.GetService<IMultiIndexRanker>(),
            services.GetKeyedService<IVectorIndexFactory>(databaseKey)
                ?? properties as IVectorIndexFactory
                ?? services.GetService<IVectorIndexFactory>()
                ?? Global() as IVectorIndexFactory,
            PageServices.Resolve(services, databaseKey),
            services.GetKeyedService<IOrderedPageIndexFactory>(databaseKey)
                ?? properties as IOrderedPageIndexFactory
                ?? services.GetService<IOrderedPageIndexFactory>()
                ?? Global() as IOrderedPageIndexFactory,
            services.GetKeyedService<IQueryAccessPolicy>(databaseKey) ?? services.GetService<IQueryAccessPolicy>(),
            databaseKey,
            services.GetKeyedService<IIndexStartupPolicy>(databaseKey) ?? services.GetService<IIndexStartupPolicy>(),
            services.GetKeyedService<IIndexRecoveryPolicy>(databaseKey) ?? services.GetService<IIndexRecoveryPolicy>(),
            services.GetKeyedService<IIndexStatistics>(databaseKey) ?? services.GetService<IIndexStatistics>(),
            services.GetKeyedService<IRuntimeSearchIndexStoreFactory>(databaseKey)
                ?? services.GetService<IRuntimeSearchIndexStoreFactory>());
    }
}
