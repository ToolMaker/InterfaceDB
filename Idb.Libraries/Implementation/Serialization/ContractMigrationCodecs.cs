// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Contracts.Migrations;

internal static class ContractMigrationCodecs
{
    internal static ContractMigrationEnvelope ReadSource(this IContractMigrationCodec codec,
        ReadOnlyMemory<byte> payload)
    {
        var source = codec.ReadMigrationEnvelope(payload);
        InterfaceDB.Engine.Revisions.CommittedRevisions.RequireStored(source.Revision);
        return source;
    }

    internal static IContractMigrationCodec Resolve<T>(IObjectSerializer<T> serializer)
        where T : class, IStoredContract<T>
    {
        var plain = serializer is IKeyMigrationCodec<T> encrypted ? encrypted.PlainSerializer : serializer;
        return plain as IContractMigrationCodec
            ?? throw new NotSupportedException("The registered serializer must implement IContractMigrationCodec to migrate application schemas.");
    }
}
