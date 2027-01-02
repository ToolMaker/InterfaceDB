// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;

namespace InterfaceDB.Serialization.Binary;

// The codec owns the lifetime of the cursor. A schema reads or writes typed values
// directly on the stack without boxing the cursor or materializing a second buffer.
internal interface IBinarySequenceCodec
{
    TResult Read<TSchema, TResult>(ReadOnlyMemory<byte> source, TSchema schema)
        where TSchema : ISequenceDecoder<TResult>;
    void Write<TSchema>(IBufferWriter<byte> destination, TSchema schema) where TSchema : ISequenceEncoder;
    bool IsMalformed(Exception exception);
}

internal interface ISequenceDecoder<out TResult>
{
    TResult Decode<TReader>(ref TReader reader) where TReader : ISequenceReader, allows ref struct;
}

internal interface ISequenceEncoder
{
    void Encode<TWriter>(ref TWriter writer) where TWriter : ISequenceWriter, allows ref struct;
}

internal interface ISequenceReader
{
    bool End { get; }
    void Skip();
    long Consumed { get; }
    bool IsBinaryOrNil { get; }
    bool TryReadNil();
    bool TryReadArrayHeader(out int count);
    int ReadArrayHeader();
    ReadOnlySequence<byte>? ReadBytes();
    ReadOnlySequence<byte>? ReadStringSequence();
    bool ReadBoolean();
    byte ReadByte();
    sbyte ReadSByte();
    short ReadInt16();
    int ReadInt32();
    long ReadInt64();
    ushort ReadUInt16();
    uint ReadUInt32();
    ulong ReadUInt64();
    float ReadSingle();
    double ReadDouble();
    string? ReadString();
    T ReadValue<T>();
}

internal interface ISequenceWriter
{
    void WriteArrayHeader(int count);
    void WriteNil();
    void Write(bool value);
    void Write(byte value);
    void Write(sbyte value);
    void Write(short value);
    void Write(int value);
    void Write(long value);
    void Write(ushort value);
    void Write(uint value);
    void Write(ulong value);
    void Write(float value);
    void Write(double value);
    void Write(string? value);
    void WriteValue<T>(T value);
}

// The fixed frame budget is enforced before reserving or copying a value.
internal interface IBoundedValueWriterFactory
{
    IBoundedValueWriter Rent(int maximum, int initialCapacity, ArrayPool<byte> pool,
        int headerBytes, Func<Exception> limit, Func<string, Exception> invalid);
}

internal interface IBoundedValueWriter : IMemoryOwner<byte>
{
    Memory<byte> Frame { get; }
    int BeginNextFrame(int frameLimit);
    void Array(int count);
    void Integer(long value);
    void Boolean(bool value);
    void String(string? value, int maxBytes);
    void Binary(byte[]? value, int maxBytes);
    void Nil();
}
