// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Repositories;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod, DoNotParallelize]
    public Task BatchMutationReads_TitanLargeEdit()
        => VerifyLargeEditAsync("Titan", async limits =>
            await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(new BlockStoreFactory().Journal,
                _root, new BlockStoreOptions(), limits));

    [TestMethod, DoNotParallelize]
    public Task BatchMutationReads_OrionLargeEdit()
        => VerifyLargeEditAsync("Orion", async limits =>
            await JournaledEncodedEnvelopeStore<OrderedTreeRecord, long>.OpenAsync(
                new OrderedTreeStoreFactory().Journal, _root, new OrderedTreeStoreOptions(), limits));
}
