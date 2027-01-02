// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Contracts.Migrations;
using global::MessagePack;
using SerializerFoundation;

namespace InterfaceDB.Serialization.MessagePack;

public sealed partial class BinaryObjectSerializer<TContract> : IContractMigrationCodec
{
    ContractMigrationEnvelope IContractMigrationCodec.ReadMigrationEnvelope(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length > _maximumPayloadBytes)
            throw new InvalidDataException("Migration envelope exceeds the configured byte limit.");
        var revision = ReadRevisionHeader(payload);
        var reader = new ReadOnlySpanReadBuffer(payload.Span[HeaderBytes..]);
        var version = reader.ReadString() ?? throw new InvalidDataException("Missing migration source version.");
        var key = reader.ReadString() ?? throw new InvalidDataException("Missing migration source key.");
        // The deployed application selects step types. A stored implementation name
        // is never a request to load or instantiate a type.
        if (!reader.TryReadStringSpan(out _)) throw new InvalidDataException("Missing source implementation identity.");
        _ = reader.ReadBoolean();
        var fields = MessagePackSerializer.Deserialize<ReadOnlySpanReadBuffer, Dictionary<string, EncryptedFieldValue>?>(ref reader, EnvelopeFormat.Objects);
        byte[]? metadata;
        try { metadata = reader.ReadMetadata(); }
        catch (MessagePackSerializationException error)
        {
            throw new InvalidDataException(error.Message, error);
        }
        if (reader.BytesRemaining == 0) throw new InvalidDataException("Missing migration body.");
        return new(version, key, revision, payload[(HeaderBytes + checked((int)reader.BytesConsumed))..],
            fields, metadata);
    }

    IMigration IContractMigrationCodec.ReadMigrationStep(ReadOnlyMemory<byte> body, Type migrationType)
    {
        if (!typeof(IMigration).IsAssignableFrom(migrationType))
            throw new ArgumentException("A registered migration type is required.", nameof(migrationType));
        var reader = new ReadOnlySpanReadBuffer(body.Span);
        var step = MessagePackSerializer.Deserialize(migrationType, ref reader, EnvelopeFormat.Objects) as IMigration;
        if (step is null || reader.BytesRemaining != 0) throw new InvalidDataException("Invalid migration body.");
        return step;
    }

    ReadOnlyMemory<byte> IContractMigrationCodec.WriteMigrationStep(IMigration step)
        => MessagePackSerializer.Serialize(step.GetType(), step, EnvelopeFormat.Objects);
}
