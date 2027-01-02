// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Queries;

namespace InterfaceDB.Engine.Indexes;

// Each result belongs exclusively to the requester and must be disposed by it.
// The factory is the only shared service. Definitions may be specific to a single
// relationship, principal, projection or anonymous authorized query.
internal interface IRuntimeSearchIndexStoreFactory
{
    ITypedSearchIndex<T> Create<T>(SearchIndexServices services, SearchQueryPlannerOptions? planner,
        IReadOnlyList<SearchIndexDefinition>? definitions) where T : class;
    IRuntimeSearchIndexStore CreateRuntime(Type implementation, SearchIndexServices services, SearchQueryPlannerOptions planner);
}

internal sealed class RuntimeSearchIndexStoreFactory : IRuntimeSearchIndexStoreFactory
{
    internal static RuntimeSearchIndexStoreFactory Default { get; } = new();

    public ITypedSearchIndex<T> Create<T>(SearchIndexServices services, SearchQueryPlannerOptions? planner,
        IReadOnlyList<SearchIndexDefinition>? definitions) where T : class
        => new SearchIndexStore<T>(planner, definitions ?? SearchIndexDiscovery.Discover(typeof(T)), services);

    public IRuntimeSearchIndexStore CreateRuntime(Type implementation, SearchIndexServices services, SearchQueryPlannerOptions planner)
    {
        var type = typeof(SearchIndexStore<>).MakeGenericType(implementation);
        return (IRuntimeSearchIndexStore?)Activator.CreateInstance(type, planner, services)
            ?? throw new InvalidOperationException($"Unable to create search index store for '{implementation.FullName}'.");
    }
}
