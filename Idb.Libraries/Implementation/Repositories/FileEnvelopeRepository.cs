// Copyright (c) 2025-2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Contracts.Migrations;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Relationships;

namespace InterfaceDB.Repositories.Adapters.Files;

/// <summary>
/// Flat file-system backed envelope repository.
/// </summary>
public sealed class FileEnvelopeRepository<TContract> : FileEnvelopeRepositoryBase<TContract>, IRelationshipFileSource<TContract>
    where TContract : class, IStoredContract<TContract>
{
    public FileEnvelopeRepository(
        IDbContractConfigDto<TContract> contractConfig,
        IReaderAndWriter<TContract> readerAndWriter,
        IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>> envelopes,
        IFileWriteCoordinator fileWriteCoordinator,
        StoragePolicy storagePolicy,
        Func<IObjectEnvelope<TContract>> envelopeFactory,
        IMigrationStrategy<TContract>? migrationStrategy = null,
        IEnvelopeStorageChangeSource<TContract>? storageChangeSource = null,
        IEnvelopeStorageChangeHandler<TContract>? storageChangeHandler = null)
        : this(contractConfig, readerAndWriter, envelopes, fileWriteCoordinator, storagePolicy, envelopeFactory, migrationStrategy, storageChangeSource, storageChangeHandler, null)
    {
    }

    public FileEnvelopeRepository(
        IDbContractConfigDto<TContract> contractConfig,
        IReaderAndWriter<TContract> readerAndWriter,
        IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>> envelopes,
        IFileWriteCoordinator fileWriteCoordinator,
        StoragePolicy storagePolicy,
        Func<IObjectEnvelope<TContract>> envelopeFactory,
        IMigrationStrategy<TContract>? migrationStrategy,
        IEnvelopeStorageChangeSource<TContract>? storageChangeSource,
        IEnvelopeStorageChangeHandler<TContract>? storageChangeHandler,
        IEnvelopeStorageIdentityFactory<TContract>? storageIdentityFactory)
        : this(contractConfig, readerAndWriter, envelopes, fileWriteCoordinator, storagePolicy, envelopeFactory,
            migrationStrategy, storageChangeSource, storageChangeHandler, storageIdentityFactory, null)
    {
    }

    public FileEnvelopeRepository(
        IDbContractConfigDto<TContract> contractConfig,
        IReaderAndWriter<TContract> readerAndWriter,
        IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>> envelopes,
        IFileWriteCoordinator fileWriteCoordinator,
        StoragePolicy storagePolicy,
        Func<IObjectEnvelope<TContract>> envelopeFactory,
        IMigrationStrategy<TContract>? migrationStrategy,
        IEnvelopeStorageChangeSource<TContract>? storageChangeSource,
        IEnvelopeStorageChangeHandler<TContract>? storageChangeHandler,
        IEnvelopeStorageIdentityFactory<TContract>? storageIdentityFactory,
        IFilePublication? publication)
        : base(
            contractConfig,
            readerAndWriter,
            envelopes,
            fileWriteCoordinator,
            storagePolicy,
            envelopeFactory,
            migrationStrategy,
            storageChangeSource,
            storageChangeHandler,
            storageIdentityFactory,
            publication)
    {
        _lease = fileWriteCoordinator as IRelationshipFileLease;
        BindFileIndexes();
    }

    private readonly IRelationshipFileLease? _lease;
    IRelationshipFileLease IRelationshipFileSource<TContract>.ReadLease
    {
        get
        {
            if (_lease is null || ReaderAndWriter.Reader is not ICoordinatedFileAccess reader
                || ReaderAndWriter.Writer is not ICoordinatedFileAccess writer
                || !ReferenceEquals(reader.Coordinator, _lease) || !ReferenceEquals(writer.Coordinator, _lease))
                throw new NotSupportedException("Use a common File coordinator for the reader, writer and relationship lease.");
            return _lease;
        }
    }
}
