// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using InterfaceDB.Serialization.Binary;
using global::MessagePack;
using SerializerFoundation;
using SerializerFoundation.CodeAnalysis;

namespace InterfaceDB.Serialization.MessagePack;

// Stack-only value cursors for the fixed protocol. The transport owns its schema,
// limits and permissions. No serializer-library type crosses the boundary.
[NonCopyable]
internal ref struct BinarySequenceReader(ReadOnlyMemory<byte> source) : ISequenceReader
{
    private ReadOnlySpanReadBuffer _reader = new(source.Span);
    public bool End => _reader.BytesRemaining == 0;
    public void Skip() => _reader.Skip();
    public long Consumed => _reader.BytesConsumed;
    public bool IsBinaryOrNil => _reader.TryPeek(out byte code)
        && MessagePackCode.ToMessagePackType(code) is MessagePackType.Nil or MessagePackType.Binary;
    public bool TryReadNil() => _reader.TryReadNil();
    public bool TryReadArrayHeader(out int count)
    {
        // The schema checks the count against its collection budget before consuming
        // elements. Decode only the header so an over-limit count keeps its wire error.
        if (MessagePackPrimitives.TryReadArrayHeader(_reader.GetUnreadSpan(), out count, out var length)
            != DecodeResult.Success) return false;
        _reader.Advance(length);
        return true;
    }
    public int ReadArrayHeader() => _reader.ReadArrayHeader();
    public ReadOnlySequence<byte>? ReadBytes() => _reader.TryReadNil() ? null : ReadSlice(_reader.ReadBinHeader());
    public ReadOnlySequence<byte>? ReadStringSequence() => _reader.TryReadNil() ? null : ReadSlice(_reader.ReadStringHeader());

    private ReadOnlySequence<byte> ReadSlice(int length)
    {
        // Validate against the frame before advancing, without copying a field or allocating
        // from the declared length. The schema enforces its own limits on the borrowed slice.
        var start = checked((int)_reader.BytesConsumed);
        _reader.ReadPayload(length);
        return new ReadOnlySequence<byte>(source.Slice(start, length));
    }

    public bool ReadBoolean() => _reader.ReadBoolean();
    public byte ReadByte() => _reader.ReadByte();
    public sbyte ReadSByte() => _reader.ReadSByte();
    public short ReadInt16() => _reader.ReadInt16();
    public int ReadInt32() => _reader.ReadInt32();
    public long ReadInt64() => _reader.ReadInt64();
    public ushort ReadUInt16() => _reader.ReadUInt16();
    public uint ReadUInt32() => _reader.ReadUInt32();
    public ulong ReadUInt64() => _reader.ReadUInt64();
    public float ReadSingle() => _reader.ReadSingle();
    public double ReadDouble() => _reader.ReadDouble();
    public string? ReadString() => _reader.ReadString();
    public T ReadValue<T>() => MessagePackSerializer.Deserialize<ReadOnlySpanReadBuffer, T>(ref _reader, BinarySequenceOptions.Untrusted);
}

[NonCopyable]
internal ref struct BinarySequenceWriter(IBufferWriter<byte> destination) : ISequenceWriter
{
    private BufferWriterWriteBuffer _writer = new(destination);
    public void Flush() => _writer.Flush();
    public void WriteArrayHeader(int count) => _writer.WriteArrayHeader(count);
    public void WriteNil() => _writer.WriteNil();
    public void Write(bool value) => _writer.WriteBoolean(value);
    public void Write(byte value) => _writer.WriteByte(value);
    public void Write(sbyte value) => _writer.WriteSByte(value);
    public void Write(short value) => _writer.WriteInt16(value);
    public void Write(int value) => _writer.WriteInt32(value);
    public void Write(long value) => _writer.WriteInt64(value);
    public void Write(ushort value) => _writer.WriteUInt16(value);
    public void Write(uint value) => _writer.WriteUInt32(value);
    public void Write(ulong value) => _writer.WriteUInt64(value);
    public void Write(float value) => _writer.WriteSingle(value);
    public void Write(double value) => _writer.WriteDouble(value);
    public void Write(string? value) => _writer.WriteString(value);
    public void WriteValue<T>(T value) => MessagePackSerializer.Serialize(ref _writer, value, BinarySequenceOptions.Untrusted);
}

internal sealed class BinarySequenceCodec : IBinarySequenceCodec, IBoundedValueWriterFactory
{
    internal static readonly BinarySequenceCodec Instance = new();

    public bool IsMalformed(Exception error) => error is MessagePackSerializationException;

    public TResult Read<TSchema, TResult>(ReadOnlyMemory<byte> source, TSchema schema)
        where TSchema : ISequenceDecoder<TResult>
    {
        var reader = new BinarySequenceReader(source);
        return schema.Decode(ref reader);
    }

    public void Write<TSchema>(IBufferWriter<byte> destination, TSchema schema) where TSchema : ISequenceEncoder
    {
        var writer = new BinarySequenceWriter(destination);
        schema.Encode(ref writer);
        writer.Flush();
    }

    public IBoundedValueWriter Rent(int maximum, int initialCapacity, ArrayPool<byte> pool,
        int headerBytes, Func<Exception> limit, Func<string, Exception> invalid)
        => new BoundedValueWriter(maximum, initialCapacity, pool, headerBytes, limit, invalid);
}

internal static class BinarySequenceOptions
{
    public static readonly MessagePackSerializerOptions Untrusted =
        MessagePackSerializerOptions.Default;
}
