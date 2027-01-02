// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using global::MessagePack;
using SerializerFoundation;

namespace InterfaceDB.Serialization.MessagePack;

internal static class EnvelopeFormat
{
    // The IDB6 schema allows omitted members during migrations and null placeholders for
    // separately encoded fields, including non-nullable properties. Keep those v3 semantics
    // local to stored objects. Leave v4's depth, hash and type restrictions in place.
    internal static readonly MessagePackSerializerOptions Objects = new(
        new MessagePackFormatterResolver([new EnvelopeFactory(), MessagePackFormatterFactory.Default.WithContractless()])
        {
            ValidateNullableAnnotations = false,
            ValidateRequiredMembers = false
        });

    // A contract's back-reference must never recursively serialize its own envelope.
    private sealed class EnvelopeFactory : MessagePackFormatterFactory
    {
        public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type) =>
            CreateFormatter(typeof(TWriteBuffer), typeof(TReadBuffer), type);

        public override object? CreateFormatter(Type writeBufferType, Type readBufferType, Type valueType) =>
            valueType.IsGenericType && valueType.GetGenericTypeDefinition() == typeof(IObjectEnvelope<>)
                ? Activator.CreateInstance(typeof(EnvelopeNull<,,>).MakeGenericType(writeBufferType, readBufferType, valueType))
                : null;
    }

    private sealed class EnvelopeNull<TWriteBuffer, TReadBuffer, TValue> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, TValue>
        where TWriteBuffer : struct, IWriteBuffer, allows ref struct
        where TReadBuffer : struct, IReadBuffer, allows ref struct
    {
        public void Initialize(MessagePackFormatterResolver resolver) { }

        public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, TValue value) => buffer.WriteNil();

        public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref TValue value)
        {
            buffer.Skip();
            value = default!;
        }
    }

    internal static bool IsEmptyMap(this ref ReadOnlySpanReadBuffer reader) =>
        reader.TryPeek(out var code) && code == MessagePackCode.MinFixMap;

    internal static bool TryReadStringSpan(this ref ReadOnlySpanReadBuffer reader, out ReadOnlySpan<byte> bytes)
    {
        bytes = default;
        if (!reader.TryPeek(out var code) || MessagePackCode.ToMessagePackType(code) != MessagePackType.String)
            return false;
        bytes = reader.ReadPayload(reader.ReadStringHeader());
        return true;
    }

    // Read a view over the caller's bounded input. Only copy data that outlives this call.
    internal static ReadOnlySpan<byte> ReadPayload(this ref ReadOnlySpanReadBuffer reader, int length)
    {
        if ((uint)length > (ulong)reader.BytesRemaining)
            throw new MessagePackSerializationException("Truncated MessagePack value.");
        var bytes = reader.GetUnreadSpan()[..length];
        reader.Advance(length);
        return bytes;
    }

    internal static byte[]? ReadMetadata(this ref ReadOnlySpanReadBuffer reader)
    {
        if (reader.TryReadNil()) return null;
        var length = reader.ReadBinHeader();
        if (length > EnvelopeExtensionMetadataLimits.MaximumByteLength)
            throw new MessagePackSerializationException(
                $"Envelope extension metadata cannot exceed {EnvelopeExtensionMetadataLimits.MaximumByteLength} bytes.");
        return reader.ReadPayload(length).ToArray();
    }
}
