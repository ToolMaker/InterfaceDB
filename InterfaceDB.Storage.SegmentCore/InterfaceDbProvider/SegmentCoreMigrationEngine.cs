// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Contracts.Migrations;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Adapters.Embedded;

// Provider-specific diagnostic identity. Both providers use the same contract migration pipeline.
internal sealed class SegmentCoreMigrationEngine<TContract>(
    IContractMigrationCodec codec, string activeVersion, IEncryptor encryptor,
    IEnumerable<IMigration> migrations, Func<string, byte[]>? encryptionContextFactory = null,
    StorageCompressionOptions? compression = null) : ILogMigration<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private readonly LogMigrationEngine<TContract> _engine = new("SegmentCore", codec, activeVersion, encryptor,
        migrations, encryptionContextFactory, compression);

    public (TContract Contract, byte[]? ExtensionMetadata, long Revision) Migrate(
        string physicalKey, string sourceVersion, byte[] storedPayload)
        => _engine.Migrate(physicalKey, sourceVersion, storedPayload);
}
