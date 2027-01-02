// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;

namespace InterfaceDB.Serialization.Protobuf;

// A serialization call owns the rental until protobuf-net has finished reading its memory.
internal sealed class BoundedBuffer(int maximumBytes) : Stream
{
    private byte[] _buffer = [];
    private int _length;
    internal ReadOnlyMemory<byte> Written => _buffer.AsMemory(0, _length);
    public override long Length => _length;
    public override long Position { get => _length; set => throw new NotSupportedException(); }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void WriteByte(byte value) => Write([value]);

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length > maximumBytes - _length)
            throw new InvalidDataException("The Protobuf envelope exceeds its configured byte limit.");
        if (_buffer.Length - _length < buffer.Length)
        {
            var next = ArrayPool<byte>.Shared.Rent(Math.Max(256, _length + buffer.Length));
            Written.Span.CopyTo(next);
            Release();
            _buffer = next;
        }
        buffer.CopyTo(_buffer.AsSpan(_length));
        _length += buffer.Length;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Release();
        base.Dispose(disposing);
    }

    private void Release()
    {
        if (_buffer.Length == 0) return;
        _buffer.AsSpan(0, _length).Clear();
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = [];
    }
}
