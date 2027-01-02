// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories.Adapters.Embedded;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Repositories;

public static class BlockRepositoryExtensions
{
    /// <summary>
    /// Opt into this experimental provider. Existing providers and formats are unchanged.
    /// Register a custom keyed serializer or session factory before this method to replace it.
    /// </summary>
    public static IServiceCollection AddBlockRepository<T>(this IServiceCollection services,
        IDbContractConfigDto<T> contractConfig, BlockStoreOptions? options = null, StoragePolicy? storagePolicy = null,
        IEnvelopeStorageIdentityFactory<T>? storageIdentityFactory = null, IEncryptor? encryptor = null,
        StoredRuntimeTypeAllowlist<T>? runtimeTypeAllowlist = null)
        where T : class, IStoredContract<T>
    {
        options ??= new();
        options.Validate();
        return ExperimentalRegistration.Add<T, BlockStoreOptions, IBlockStore, BlockRecord>(
            services, contractConfig, options, storagePolicy, storageIdentityFactory, encryptor, runtimeTypeAllowlist,
            new(ContractRepositoryType.Blocks, "blocks", BlockStore.FileName, "blocks-v1"),
            static (files, reader) => new BlockStoreFactory(files, reader),
            static item => (item.Key, item.Payload));
    }
}
