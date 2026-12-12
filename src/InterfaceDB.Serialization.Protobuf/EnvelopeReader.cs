using System.Text;
using Idb.Libraries.Abstractions.Services.Serialization;
using ProtoBuf;
using ProtoBuf.Meta;

namespace Idb.Serialization.Protobuf;

// Keep field numbers in sync with EnvelopeMessage. The reader borrows the entity and
// skips ciphertext bodies on revision reads. Validate lengths before allocating objects.
internal sealed class EnvelopeReader
{
    internal const int MaximumEncryptedFields = 4096;
    internal const int MaximumTextBytes = 64 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    // Two small owned UTF-8 values per serializer. Keys and record bodies are never kept.
    private sealed record TextHint(byte[] Bytes, string Value);
    private TextHint? _version;
    private TextHint? _type;

    internal EnvelopeMessage Read(ReadOnlyMemory<byte> data, TypeModel model, bool revisionOnly, string? expectedKey)
    {
        var reader = ProtoReader.State.Create(data, model);
        try
        {
            var result = new EnvelopeMessage();
            var hasKey = false;
            var metadata = ReadOnlyMemory<byte>.Empty;
            int field;
            while ((field = reader.ReadFieldHeader()) > 0)
            {
                switch (field)
                {
                    case 1: result.FormatVersion = reader.ReadInt32(); break;
                    case 2:
                        var key = Bytes(ref reader, data);
                        hasKey = !key.IsEmpty;
                        if (revisionOnly)
                        {
                            // Revision callers need a nonempty, valid key, never its string value.
                            if (key.Length > MaximumTextBytes)
                                throw new InvalidDataException("Protobuf metadata string exceeds its limit.");
                            _ = Utf8.GetCharCount(key.Span);
                        }
                        else result.Key = expectedKey is not null && key.Length <= MaximumTextBytes && Ascii.Equals(key.Span, expectedKey)
                            ? expectedKey : DecodeText(key);
                        break;
                    case 3: result.ContractVersion = RepeatedText(ref reader, data, ref _version); break;
                    case 4: result.Revision = reader.ReadInt64(); break;
                    case 5: result.TypeId = RepeatedText(ref reader, data, ref _type); break;
                    case 6: result.CacheObject = reader.ReadBoolean(); break;
                    case 7: result.Payload = Bytes(ref reader, data); break;
                    case 8:
                        result.EncryptedFields ??= [];
                        if (result.EncryptedFields.Count >= MaximumEncryptedFields)
                            throw new InvalidDataException("Too many encrypted fields.");
                        result.EncryptedFields.Add(ReadField(Bytes(ref reader, data), model, revisionOnly));
                        break;
                    case 9: result.HasExtensionMetadata = reader.ReadBoolean(); break;
                    case 10: metadata = Bytes(ref reader, data); break;
                    default: reader.SkipField(); break;
                }
            }
            if (!hasKey) throw new InvalidDataException("Missing Protobuf storage key.");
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

    private static string RepeatedText(ref ProtoReader.State reader, ReadOnlyMemory<byte> data, ref TextHint? hint)
    {
        var bytes = Bytes(ref reader, data);
        var cached = Volatile.Read(ref hint);
        if (cached is not null && bytes.Span.SequenceEqual(cached.Bytes)) return cached.Value;
        var value = DecodeText(bytes);
        if (cached is null && bytes.Length is > 0 and <= 128)
            Interlocked.CompareExchange(ref hint, new TextHint(Utf8.GetBytes(value), value), null);
        return value;
    }

    private static string Text(ref ProtoReader.State reader, ReadOnlyMemory<byte> data)
        => DecodeText(Bytes(ref reader, data));

    private static string DecodeText(ReadOnlyMemory<byte> bytes)
    {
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
