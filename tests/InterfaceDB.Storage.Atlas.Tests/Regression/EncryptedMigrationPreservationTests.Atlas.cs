// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Repositories.Adapters.Embedded;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class EncryptedMigrationPreservationTests
{
    static partial void MigrateExternal(byte[] payload, byte[] context, IEncryptor encryptor, ref bool handled, ref ISecret? result)
    {
        handled = true;
        var engine = new AtlasCoreMigrationEngine<ISecret>(new BinaryObjectSerializer<ISecret>(), "3.0.0", encryptor, [new First(), new Second()], _ => context);
        var migrated = engine.Migrate("record", "1.0.0", payload);
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, migrated.ExtensionMetadata);
        Assert.AreEqual(937L, migrated.Revision);
        result = migrated.Contract;
    }
}
