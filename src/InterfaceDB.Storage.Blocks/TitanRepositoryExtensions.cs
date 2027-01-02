// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Repositories;

public static class TitanRepositoryExtensions
{
    /// <summary>Registers the Titan block store with the supplied limits, batching and durability policy.</summary>
    public static IServiceCollection AddTitanRepository<T>(this IServiceCollection services,
        IDbContractConfigDto<T> contractConfig,
        BlockStoreOptions? options = null, StoragePolicy? storagePolicy = null,
        IEnvelopeStorageIdentityFactory<T>? storageIdentityFactory = null, IEncryptor? encryptor = null,
        StoredRuntimeTypeAllowlist<T>? runtimeTypeAllowlist = null)
        where T : class, IStoredContract<T>
        => services.AddBlockRepository(contractConfig, options,
            storagePolicy, storageIdentityFactory, encryptor, runtimeTypeAllowlist);
}
