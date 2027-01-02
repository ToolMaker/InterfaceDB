// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    public async Task ContractPolicy_DeclaredCriterionAutomaticallyIndexesAtlasWithoutAuthentication()
    {
        var config = new TenantConfig(_root, ContractRepositoryType.AtlasCore);
        var collection = new ServiceCollection().AddAtlasCoreRepository(config, runtimeTypeAllowlist: new(typeof(TenantRecord)));
        await using var services = collection.BuildServiceProvider();
        var repository = services.GetRequiredKeyedService<IRepository<ITenantRecord>>("tenants");
        await repository.InitializeAsync();
        await repository.SaveAsync(new TenantRecord { TenantId = "a", Text = "first" });
        await repository.SaveAsync(new TenantRecord { TenantId = "b", Text = "second" });
        Assert.AreEqual("first", (await repository.SearchFirstAsync(r => r.TenantId == "a"))!.Text);
        Assert.IsTrue(services.GetRequiredKeyedService<IIndexManager<ITenantRecord>>("tenants").ExplainSearch(r => r.TenantId == "a").UsesIndexes);
        Assert.AreEqual("second", (await repository.SearchFirstAsync(r => r.TenantId == "b"))!.Text);
    }
}
