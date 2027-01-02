// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using InterfaceDB.Serialization.Binary;

namespace InterfaceDB.Serialization.MessagePack;

// This writer only exposes the schema's allowed primitives. It checks the budget before growing
// or copying, including aggregate batches whose individually valid payloads exceed a frame.
internal sealed class BoundedValueWriter(int maximum, int initialCapacity, ArrayPool<byte> pool,
    int headerBytes, Func<Exception> limit, Func<string, Exception> invalid) : IBoundedValueWriter
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly int _headerBytes = headerBytes;
    private byte[] _buffer = pool.Rent(initialCapacity);
    private int WrittenCount { get; set; } = headerBytes;
    public Memory<byte> Frame => _buffer.AsMemory(0, WrittenCount);
    Memory<byte> IMemoryOwner<byte>.Memory => Frame;

    public void Dispose()
    {
        var rental = _buffer;
        var written = WrittenCount;
        _buffer = [];
        WrittenCount = 0;
        if (rental.Length > 0)
        {
            rental.AsSpan(0, written).Clear();
            pool.Return(rental);
        }
    }

    // This closed codec knows the exact field size. Count all bytes before exposing
    // them so even a partial field is cleared when encoding fails.
    public int BeginNextFrame(int frameLimit)
    {
        int offset = WrittenCount;
        maximum = checked(offset + frameLimit);
        Reserve(_headerBytes);
        return offset;
    }

    private Span<byte> Reserve(int count)
    {
        if ((uint)count > (uint)(maximum - WrittenCount)) throw limit();
        if (count > _buffer.Length - WrittenCount) Grow(count);
        var field = _buffer.AsSpan(WrittenCount, count);
        WrittenCount += count;
        return field;
    }

    private void Grow(int count)
    {
        var required = WrittenCount + count;
        var growTo = Math.Min(maximum, Math.Max(required, Math.Min(_buffer.Length * 2, maximum)));
        var next = pool.Rent(growTo);
        Frame.Span.CopyTo(next);
        _buffer.AsSpan(0, WrittenCount).Clear();
        pool.Return(_buffer);
        _buffer = next;
    }

    private void Byte(byte value) { Reserve(1)[0] = value; }
    public void Nil() => Byte(0xc0);
    public void Boolean(bool value) => Byte(value ? (byte)0xc3 : (byte)0xc2);

    public void Integer(long value)
    {
        if (value < 0) throw invalid("Negative transport integer.");
        if (value <= 127) { Byte((byte)value); return; }
        if (value <= byte.MaxValue)
        {
            var span = Reserve(2); span[0] = 0xcc; span[1] = (byte)value; return;
        }
        if (value <= ushort.MaxValue)
        {
            var span = Reserve(3); span[0] = 0xcd;
            BinaryPrimitives.WriteUInt16BigEndian(span[1..], (ushort)value); return;
        }
        if (value <= uint.MaxValue)
        {
            var span = Reserve(5); span[0] = 0xce;
            BinaryPrimitives.WriteUInt32BigEndian(span[1..], (uint)value); return;
        }
        var wide = Reserve(9); wide[0] = 0xcf;
        BinaryPrimitives.WriteUInt64BigEndian(wide[1..], (ulong)value);
    }

    public void Array(int count)
    {
        if (count < 16) { Byte((byte)(0x90 | count)); return; }
        var span = Reserve(3); span[0] = 0xdc;
        BinaryPrimitives.WriteUInt16BigEndian(span[1..], checked((ushort)count));
    }

    public void String(string? value, int maxBytes)
    {
        if (value is null) { Nil(); return; }
        var count = Utf8.GetByteCount(value);
        if (count > maxBytes) throw limit();
        int headerLen = count < 32 ? 1 : count <= byte.MaxValue ? 2 : 3;
        var span = Reserve(headerLen + count);
        if (count < 32) span[0] = (byte)(0xa0 | count);
        else if (count <= byte.MaxValue) { span[0] = 0xd9; span[1] = (byte)count; }
        else { span[0] = 0xda; BinaryPrimitives.WriteUInt16BigEndian(span[1..], checked((ushort)count)); }
        if (count != 0) Utf8.GetBytes(value, span[headerLen..]);
    }

    public void Binary(byte[]? value, int maxBytes)
    {
        if (value is null) { Nil(); return; }
        var count = value.Length;
        if (count > maxBytes) throw limit();
        int headerLen = count <= byte.MaxValue ? 2 : count <= ushort.MaxValue ? 3 : 5;
        var span = Reserve(headerLen + count);
        if (count <= byte.MaxValue) { span[0] = 0xc4; span[1] = (byte)count; }
        else if (count <= ushort.MaxValue) { span[0] = 0xc5; BinaryPrimitives.WriteUInt16BigEndian(span[1..], (ushort)count); }
        else { span[0] = 0xc6; BinaryPrimitives.WriteUInt32BigEndian(span[1..], (uint)count); }
        if (count != 0) value.AsSpan().CopyTo(span[headerLen..]);
    }
}
