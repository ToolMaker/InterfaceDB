using System.Buffers;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Migrations;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Encryption;
using MessagePack;
using MessagePack.Resolvers;

namespace Idb.Libraries.Implementation.Serialization;

internal static class ContractMigrationCodecs
{
    internal static ContractMigrationEnvelope ReadSource(this IContractMigrationCodec codec,
        ReadOnlyMemory<byte> payload)
    {
        var source = codec.ReadMigrationEnvelope(payload);
        Idb.Core.Revisions.CommittedRevisions.RequireStored(source.Revision);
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

public sealed partial class BinaryObjectSerializer<TContract> : IContractMigrationCodec
{
    private static readonly MessagePackSerializerOptions MigrationOptions = MessagePackSerializerOptions.Standard
        .WithResolver(ContractlessStandardResolver.Instance).WithSecurity(MessagePackSecurity.UntrustedData);

    ContractMigrationEnvelope IContractMigrationCodec.ReadMigrationEnvelope(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length > _maximumPayloadBytes)
            throw new InvalidDataException("Migration envelope exceeds the configured byte limit.");
        var revision = ReadRevisionHeader(payload);
        var reader = new MessagePackReader(payload[HeaderBytes..]);
        var version = reader.ReadString() ?? throw new InvalidDataException("Missing migration source version.");
        var key = reader.ReadString() ?? throw new InvalidDataException("Missing migration source key.");
        // The deployed application selects step types. A stored implementation name
        // is never a request to load or instantiate a type.
        _ = reader.ReadStringSequence() ?? throw new InvalidDataException("Missing source implementation identity.");
        _ = reader.ReadBoolean();
        var fields = MessagePackSerializer.Deserialize<Dictionary<string, EncryptedFieldValue>?>(ref reader, MigrationOptions);
        var metadata = reader.ReadBytes();
        if (metadata?.Length > EnvelopeExtensionMetadataLimits.MaximumByteLength)
            throw new InvalidDataException(
                $"Envelope extension metadata exceeds the {EnvelopeExtensionMetadataLimits.MaximumByteLength}-byte limit.");
        if (reader.End) throw new InvalidDataException("Missing migration body.");
        return new(version, key, revision, payload[(HeaderBytes + checked((int)reader.Consumed))..],
            fields, metadata?.ToArray());
    }

    IMigration IContractMigrationCodec.ReadMigrationStep(ReadOnlyMemory<byte> body, Type migrationType)
    {
        if (!typeof(IMigration).IsAssignableFrom(migrationType))
            throw new ArgumentException("A registered migration type is required.", nameof(migrationType));
        var reader = new MessagePackReader(body);
        var step = MessagePackSerializer.Deserialize(migrationType, ref reader, MigrationOptions) as IMigration;
        if (step is null || !reader.End) throw new InvalidDataException("Invalid migration body.");
        return step;
    }

    ReadOnlyMemory<byte> IContractMigrationCodec.WriteMigrationStep(IMigration step)
        => MessagePackSerializer.Serialize(step.GetType(), step, MigrationOptions);
}
