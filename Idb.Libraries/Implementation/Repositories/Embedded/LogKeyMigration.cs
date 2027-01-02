// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Repositories.Adapters.Embedded;

internal static class LogKeyMigration
{
    // Both log adapters use the same validated inventory and conditional replacement.
    internal static async ValueTask<EncryptionRotationResult> RunAsync<T>(
        StorageKeyMigration<T> migration, IEmbeddedSessionState session, RecordProtection<T>? protection,
        Func<string, byte[], byte[], CancellationToken, ValueTask> replace,
        EncryptionKeyMigrationChecks? checks, CancellationToken token)
        where T : class, IStoredContract<T>
    {
        var keys = await session.GetKeysSnapshotAsync(token).ConfigureAwait(false);
        return await migration.RunAsync(keys, Read, replace, token, checks).ConfigureAwait(false);

        async ValueTask<byte[]> Read(string key, CancellationToken cancellationToken)
        {
            var bytes = await session.GetAsync(key, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException("A record disappeared during key migration.");
            if (protection is not null)
                await protection.VerifyAsync(key, bytes, cancellationToken).ConfigureAwait(false);
            return bytes;
        }
    }
}
