using System.Buffers;
using InterfaceDB.Serialization.Binary;
using global::MessagePack;

namespace InterfaceDB.Serialization.MessagePack;

// Stack-only value cursors for the fixed protocol. The transport owns its schema,
// limits and permissions. No serializer-library type crosses the boundary.
internal ref struct BinarySequenceReader(ReadOnlyMemory<byte> source) : ISequenceReader
{
    private MessagePackReader _reader = new(source);
    public bool End => _reader.End;
    public void Skip() => _reader.Skip();
    public long Consumed => _reader.Consumed;
    public bool IsBinaryOrNil => _reader.NextMessagePackType is MessagePackType.Nil or MessagePackType.Binary;
    public bool TryReadNil() => _reader.TryReadNil();
    public bool TryReadArrayHeader(out int count) => _reader.TryReadArrayHeader(out count);
    public int ReadArrayHeader() => _reader.ReadArrayHeader();
    public ReadOnlySequence<byte>? ReadBytes() => _reader.ReadBytes();
    public ReadOnlySequence<byte>? ReadStringSequence() => _reader.ReadStringSequence();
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
    public T ReadValue<T>() => MessagePackSerializer.Deserialize<T>(ref _reader, BinarySequenceOptions.Untrusted);
}

internal ref struct BinarySequenceWriter(IBufferWriter<byte> destination) : ISequenceWriter
{
    private MessagePackWriter _writer = new(destination);
    public void Flush() => _writer.Flush();
    public void WriteArrayHeader(int count) => _writer.WriteArrayHeader(count);
    public void WriteNil() => _writer.WriteNil();
    public void Write(bool value) => _writer.Write(value);
    public void Write(byte value) => _writer.Write(value);
    public void Write(sbyte value) => _writer.Write(value);
    public void Write(short value) => _writer.Write(value);
    public void Write(int value) => _writer.Write(value);
    public void Write(long value) => _writer.Write(value);
    public void Write(ushort value) => _writer.Write(value);
    public void Write(uint value) => _writer.Write(value);
    public void Write(ulong value) => _writer.Write(value);
    public void Write(float value) => _writer.Write(value);
    public void Write(double value) => _writer.Write(value);
    public void Write(string? value) => _writer.Write(value);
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
        MessagePackSerializerOptions.Standard.WithSecurity(MessagePackSecurity.UntrustedData);
}
