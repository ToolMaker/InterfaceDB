// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Queries;
using Microsoft.Extensions.DependencyInjection;
using static InterfaceDB.Development.Tests.Repositories.IndexStatisticsTests;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class IndexStoreFactoryTests
{
    [TestMethod]
    public void RuntimeAndTypedIndexesUseTheSelectedFactoryAndOwnSeparateRows()
    {
        var keyed = new RecordingFactory();
        var global = new RecordingFactory();
        var services = new ServiceCollection();
        services.AddSingleton<IRuntimeSearchIndexStoreFactory>(global);
        services.AddKeyedSingleton<IRuntimeSearchIndexStoreFactory>("local", keyed);
        services.AddCoreDefaults();
        using var provider = services.BuildServiceProvider();
        var local = provider.IndexFactory("local");
        var other = provider.IndexFactory("other");
        using var first = local.Create<IRow>(null);
        using var second = local.Create<IRow>(null);
        using var globalStore = other.Create<IRow>(null);
        using var runtime = local.CreateRuntime(typeof(IRow), SearchQueryPlannerOptions.MetadataOnly);

        first.Upsert("one", new Row { Id = 7, Shifted = 17 });
        Assert.IsNotNull(first.GetValues("one"));
        Assert.IsNull(second.GetValues("one"));
        Assert.IsNull(globalStore.GetValues("one"));
        Assert.IsNull(runtime.GetValues("one"));
        Assert.AreEqual(2, keyed.Typed);
        Assert.AreEqual(1, keyed.Runtime);
        Assert.AreEqual(1, global.Typed);
        Assert.AreEqual(0, global.Runtime);
    }

    private sealed class RecordingFactory : IRuntimeSearchIndexStoreFactory
    {
        internal int Typed;
        internal int Runtime;

        public ITypedSearchIndex<T> Create<T>(SearchIndexServices services, SearchQueryPlannerOptions? planner,
            IReadOnlyList<SearchIndexDefinition>? definitions) where T : class
        {
            Typed++;
            return RuntimeSearchIndexStoreFactory.Default.Create<T>(services, planner, definitions);
        }

        public IRuntimeSearchIndexStore CreateRuntime(Type implementation, SearchIndexServices services,
            SearchQueryPlannerOptions planner)
        {
            Runtime++;
            return RuntimeSearchIndexStoreFactory.Default.CreateRuntime(implementation, services, planner);
        }
    }
}
