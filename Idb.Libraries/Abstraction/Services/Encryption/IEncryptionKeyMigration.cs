// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Security.Encryption;

/// <summary>Additional application restrictions. ValidateMetadata receives the committed revision and
/// authenticated extension bytes during preflight, before any record can be rewritten.</summary>
public sealed record EncryptionKeyMigrationChecks(
    Func<CancellationToken, ValueTask>? ValidateAccessAsync = null,
    Action<long, ReadOnlyMemory<byte>>? ValidateMetadata = null);

/// <summary>Explicit maintenance of the current live records. Stop ordinary writers before starting.
/// Supply previousKeys only for a controlled transition from an existing context-bound AES-GCM store.
/// Omit it for subsequent rotation within the approved scope's key ring. The optional access
/// guard can impose further restrictions and is rechecked before every replacement.</summary>
public interface IEncryptionKeyMigration<TContract> where TContract : class, IStoredContract<TContract>
{
    ValueTask<EncryptionRotationResult> MigrateKeysAsync(
        IKeyProvider? previousKeys = null, EncryptionKeyMigrationChecks? checks = null,
        CancellationToken cancellationToken = default);
}
