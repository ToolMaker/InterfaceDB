// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage.Memory;

namespace InterfaceDB.Engine.Storage.Files;

public class FlatFileNameFactory<TContract> :
    FlatFileStorageIdentityFactory<TContract, Guid>
    where TContract : class, IStoredContract<TContract>
{
    public FlatFileNameFactory(IDbContractConfigDto<TContract> config)
        : base(config, new InMemoryGuidV7EnvelopeKeyFactory<TContract>())
    {
    }
}
