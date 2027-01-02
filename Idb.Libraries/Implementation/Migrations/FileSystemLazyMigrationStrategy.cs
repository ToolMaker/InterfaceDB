// Copyright (c) 2025-2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Contracts.Migrations;

/// <summary>
/// Lazy migration strategy that upgrades payloads on-demand.
/// </summary>
public sealed class FileSystemLazyMigrationStrategy<TContract> : FileSystemMigrationStrategyBase<TContract>
    where TContract : class, IStoredContract<TContract>
{
    public FileSystemLazyMigrationStrategy(
        IDbContractConfigDto<TContract> contractConfig,
        IObjectSerializer<TContract> serializer,
        IEnvelopeStorageIdentityFactory<TContract> storageIdentityFactory,
        IEnumerable<IMigration> migrations,
        IEncryptor encryptor,
        IFileWriteCoordinator fileWriteCoordinator,
        StoragePolicy storagePolicy,
        IObjectReader<TContract> reader,
        IObjectWriter<TContract> writer)
        : base(contractConfig, serializer, storageIdentityFactory, migrations, MigrationStrategyType.Lazy, encryptor, fileWriteCoordinator, storagePolicy, reader, writer)
    {
    }

    public override async IAsyncEnumerable<TContract> OnInitializeAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
        yield break;
    }
}
