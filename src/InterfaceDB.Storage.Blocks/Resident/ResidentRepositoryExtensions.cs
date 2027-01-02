// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Resident;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories.Adapters.Embedded;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Repositories;

public static class ResidentRepositoryExtensions
{
    public static IServiceCollection AddResidentBlockRepository<T>(this IServiceCollection services,
        IDbContractConfigDto<T> contractConfig, BlockStoreOptions? options = null, ResidentOptions? resident = null,
        StoragePolicy? storagePolicy = null, IEnvelopeStorageIdentityFactory<T>? storageIdentityFactory = null,
        IEncryptor? encryptor = null, StoredRuntimeTypeAllowlist<T>? runtimeTypeAllowlist = null)
        where T : class, IStoredContract<T>
    {
        options ??= new();
        ResidentStorage.Limits(options);
        resident?.Validate();
        return ExperimentalRegistration.Add<T, BlockStoreOptions, IResidentStore, ResidentRecord>(
            services, contractConfig, options, storagePolicy, storageIdentityFactory, encryptor, runtimeTypeAllowlist,
            new(ContractRepositoryType.Blocks, "blocks", BlockStore.FileName, "blocks-v1"),
            (files, reader) => ResidentStorage.ForBlocks(resident, files, reader),
            static item => (item.Key, item.Payload));
    }

    public static IServiceCollection AddResidentOrderedTreeRepository<T>(this IServiceCollection services,
        IDbContractConfigDto<T> contractConfig, OrderedTreeStoreOptions? options = null, ResidentOptions? resident = null,
        StoragePolicy? storagePolicy = null, IEnvelopeStorageIdentityFactory<T>? storageIdentityFactory = null,
        IEncryptor? encryptor = null, StoredRuntimeTypeAllowlist<T>? runtimeTypeAllowlist = null)
        where T : class, IStoredContract<T>
    {
        options ??= new();
        ResidentStorage.Limits(options);
        resident?.Validate();
        return ExperimentalRegistration.Add<T, OrderedTreeStoreOptions, IResidentStore, ResidentRecord>(
            services, contractConfig, options, storagePolicy, storageIdentityFactory, encryptor, runtimeTypeAllowlist,
            new(ContractRepositoryType.OrderedTree, "ordered-tree", OrderedTreeStore.FileName, "ordered-tree-v1"),
            (files, reader) => ResidentStorage.ForOrderedTree(resident, files, reader),
            static item => (item.Key, item.Payload));
    }
}
