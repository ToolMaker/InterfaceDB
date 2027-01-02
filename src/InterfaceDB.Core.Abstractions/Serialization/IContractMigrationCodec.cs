// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Serialization;

namespace InterfaceDB.Contracts.Migrations;

/// <summary>
/// Optional capability of the registered object serializer for application schema migrations.
/// The caller decrypts the source first and supplies the registered migration type at every step.
/// Implementations must reject unsupported formats before invoking any user code.
/// </summary>
public interface IContractMigrationCodec
{
    ContractMigrationEnvelope ReadMigrationEnvelope(ReadOnlyMemory<byte> payload);
    IMigration ReadMigrationStep(ReadOnlyMemory<byte> body, Type migrationType);
    ReadOnlyMemory<byte> WriteMigrationStep(IMigration step);
}

/// <summary>A validated source envelope. Body may borrow memory for the duration of the migration.</summary>
public sealed record ContractMigrationEnvelope(
    string VersionTag, string CacheKey, long Revision, ReadOnlyMemory<byte> Body,
    IDictionary<string, EncryptedFieldValue>? EncryptedFields, byte[]? ExtensionMetadata);
