// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;

namespace InterfaceDB.Serialization;

internal sealed class PooledByteBufferWriter : IBufferWriter<byte>, IDisposable
{
    private byte[] _buffer;
    private int _written;

    public PooledByteBufferWriter() : this(1024) { }

    internal PooledByteBufferWriter(int initialCapacity)
        => _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);

    internal int WrittenCount => _written;
    internal ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);
    internal ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _written);

    public void Advance(int count)
    {
        if (count < 0 || count > _buffer.Length - _written)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }
        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsSpan(_written);
    }

    private void EnsureCapacity(int sizeHint)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        ObjectDisposedException.ThrowIf(_buffer.Length == 0, this);
        sizeHint = Math.Max(1, sizeHint);
        if (sizeHint <= _buffer.Length - _written)
        {
            return;
        }
        var replacement = ArrayPool<byte>.Shared.Rent(checked(_written + Math.Max(sizeHint, _buffer.Length)));
        _buffer.AsSpan(0, _written).CopyTo(replacement);
        // A producer can write past the committed count before throwing or calling Advance.
        ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
        _buffer = replacement;
    }

    public void Dispose()
    {
        var buffer = _buffer;
        _buffer = [];
        _written = 0;
        if (buffer.Length != 0)
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
