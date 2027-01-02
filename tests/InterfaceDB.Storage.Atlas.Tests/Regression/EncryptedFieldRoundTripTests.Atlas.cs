// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class EncryptedFieldRoundTripTests
{
    static partial void RegisterAdditionalProvider(IServiceCollection services, Config config, string engine, ref bool handled)
    {
        if (engine != "atlas") return;
        services.AddAtlasCoreRepository(config with { RepositoryType = ContractRepositoryType.AtlasCore });
        handled = true;
    }

    [TestMethod]
    public Task AtlasBoundFields() => FieldsAreBoundOnFirstWriteAndReopen("atlas");

    [TestMethod]
    public Task AtlasConcreteQueriesMaterializeReadableIndependentValues()
        => ConcreteQueriesMaterializeReadableIndependentValues("atlas");

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public Task AtlasUpdatesPreserveEncryptedValuesAndExplicitNullsAfterReopen(bool proxy)
        => UpdatesPreserveEncryptedValuesAndExplicitNullsAfterReopen("atlas", proxy);
}
