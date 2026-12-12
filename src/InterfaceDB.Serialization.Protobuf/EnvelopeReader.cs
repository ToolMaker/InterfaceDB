using System.Text;
using Idb.Libraries.Abstractions.Services.Serialization;
using ProtoBuf;
using ProtoBuf.Meta;

namespace Idb.Serialization.Protobuf;

// Keep field numbers in sync with EnvelopeMessage. The reader borrows the entity and
// skips ciphertext bodies on revision reads. Validate lengths before allocating objects.
internal static class EnvelopeReader
{
    internal const int MaximumEncryptedFields = 4096;
    internal const int MaximumTextBytes = 64 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    internal static EnvelopeMessage Read(ReadOnlyMemory<byte> data, TypeModel model, bool revisionOnly)
    {
        var reader = ProtoReader.State.Create(data, model);
        try
        {
            var result = new EnvelopeMessage();
            var metadata = ReadOnlyMemory<byte>.Empty;
            int field;
            while ((field = reader.ReadFieldHeader()) > 0)
            {
                switch (field)
                {
                    case 1: result.FormatVersion = reader.ReadInt32(); break;
                    case 2: result.Key = Text(ref reader, data); break;
                    case 3: result.ContractVersion = Text(ref reader, data); break;
                    case 4: result.Revision = reader.ReadInt64(); break;
                    case 5: result.TypeId = Text(ref reader, data); break;
                    case 6: result.CacheObject = reader.ReadBoolean(); break;
                    case 7: result.Payload = Bytes(ref reader, data); break;
                    case 8:
                        if (result.EncryptedFields.Count >= MaximumEncryptedFields)
                            throw new InvalidDataException("Too many encrypted fields.");
                        result.EncryptedFields.Add(ReadField(Bytes(ref reader, data), model, revisionOnly));
                        break;
                    case 9: result.HasExtensionMetadata = reader.ReadBoolean(); break;
                    case 10: metadata = Bytes(ref reader, data); break;
                    default: reader.SkipField(); break;
                }
            }
            if (reader.GetPosition() != data.Length || metadata.Length > EnvelopeExtensionMetadataLimits.MaximumByteLength
                || (!result.HasExtensionMetadata && !metadata.IsEmpty))
                throw new InvalidDataException("Invalid Protobuf envelope or extension metadata.");
            if (!revisionOnly) result.ExtensionMetadata = metadata.ToArray();
            return result;
        }
        finally { reader.Dispose(); }
    }

    private static EncryptedFieldMessage ReadField(ReadOnlyMemory<byte> data, TypeModel model, bool revisionOnly)
    {
        var reader = ProtoReader.State.Create(data, model);
        try
        {
            var result = new EncryptedFieldMessage();
            ReadOnlyMemory<byte> body = default;
            int field;
            while ((field = reader.ReadFieldHeader()) > 0)
            {
                switch (field)
                {
                    case 1: result.Name = Text(ref reader, data); break;
                    case 2: result.ProfileName = Text(ref reader, data); break;
                    case 3: result.PropertyTypeName = Text(ref reader, data); break;
                    case 4: body = Bytes(ref reader, data); break;
                    default: reader.SkipField(); break;
                }
            }
            if (body.IsEmpty || reader.GetPosition() != data.Length)
                throw new InvalidDataException("Invalid encrypted Protobuf field.");
            if (!revisionOnly) result.Ciphertext = body.ToArray();
            return result;
        }
        finally { reader.Dispose(); }
    }

    private static string Text(ref ProtoReader.State reader, ReadOnlyMemory<byte> data)
    {
        var bytes = Bytes(ref reader, data);
        if (bytes.Length > MaximumTextBytes) throw new InvalidDataException("Protobuf metadata string exceeds its limit.");
        return Utf8.GetString(bytes.Span);
    }

    private static ReadOnlyMemory<byte> Bytes(ref ProtoReader.State reader, ReadOnlyMemory<byte> data)
    {
        if (reader.WireType != WireType.String) throw new InvalidDataException("Expected a length-delimited field.");
        long start = reader.GetPosition();
        reader.SkipField();
        long end = reader.GetPosition();
        if (end > data.Length || end <= start) throw new InvalidDataException("Invalid Protobuf field length.");
        // SkipField has validated the varint and the available bytes. Trim only its length prefix.
        while (start < end && (data.Span[(int)start++] & 0x80) != 0) { }
        return data[(int)start..(int)end];
    }
}
