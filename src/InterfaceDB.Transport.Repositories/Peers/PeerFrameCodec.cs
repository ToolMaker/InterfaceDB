// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using InterfaceDB.Repositories.Peers;

namespace InterfaceDB.Networking.Tcp.Peers;

/// <summary>Bounded control framing plus an unmodified object payload. Never invokes an entity serializer.</summary>
internal static class PeerFrameCodec
{
    private const int MaximumHeaderBytes = 64 * 1024;
    private static readonly JsonSerializerOptions Json = new() { MaxDepth = 16, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    internal static async ValueTask WriteAsync(Stream stream, PeerMessage message, PeerLimits limits, CancellationToken token)
    {
        var payload = message.Payload;
        if (payload?.Length > limits.MaximumPayloadBytes) throw new PeerProtocolException(PeerError.LimitExceeded);
        const int inlineLimit = 16 * 1024;
        int inline = payload is { Length: <= inlineLimit } ? payload.Length : 0;
        using var frameWriter = new PooledFrameWriter(256 + inline);
        // Reserve 8-byte prefix (headerLength + payloadLength).
        frameWriter.Advance(8);
        using (var jsonWriter = new Utf8JsonWriter(frameWriter))
        {
            JsonSerializer.Serialize(jsonWriter, message, Json);
        }
        int headerLength = frameWriter.WrittenCount - 8;
        if (headerLength > MaximumHeaderBytes) throw new PeerProtocolException(PeerError.LimitExceeded);
        if (inline != 0)
        {
            payload!.AsSpan().CopyTo(frameWriter.GetSpan(inline));
            frameWriter.Advance(inline);
        }
        var prefix = frameWriter.PrefixSpan;
        BinaryPrimitives.WriteInt32BigEndian(prefix, headerLength);
        BinaryPrimitives.WriteInt32BigEndian(prefix[4..], payload?.Length ?? -1);
        await stream.WriteAsync(frameWriter.WrittenMemory, token).ConfigureAwait(false);
        if (payload is { Length: > inlineLimit }) await stream.WriteAsync(payload, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    internal static async ValueTask<PeerMessage> ReadAsync(Stream stream, PeerLimits limits, CancellationToken token)
    {
        var prefixRental = ArrayPool<byte>.Shared.Rent(8);
        int headerLength;
        int payloadLength;
        try
        {
            await stream.ReadExactlyAsync(prefixRental.AsMemory(0, 8), token).ConfigureAwait(false);
            headerLength = BinaryPrimitives.ReadInt32BigEndian(prefixRental);
            payloadLength = BinaryPrimitives.ReadInt32BigEndian(prefixRental.AsSpan(4));
        }
        finally
        {
            prefixRental.AsSpan(0, 8).Clear();
            ArrayPool<byte>.Shared.Return(prefixRental, clearArray: false);
        }
        if (headerLength is < 2 or > MaximumHeaderBytes || payloadLength < -1 || payloadLength > limits.MaximumPayloadBytes)
            throw new PeerProtocolException(PeerError.LimitExceeded);
        var headerRental = ArrayPool<byte>.Shared.Rent(headerLength);
        PeerMessage message;
        try
        {
            await stream.ReadExactlyAsync(headerRental.AsMemory(0, headerLength), token).ConfigureAwait(false);
            message = JsonSerializer.Deserialize<PeerMessage>(headerRental.AsSpan(0, headerLength), Json)
                ?? throw new InvalidDataException("Missing peer frame.");
        }
        finally
        {
            headerRental.AsSpan(0, headerLength).Clear();
            ArrayPool<byte>.Shared.Return(headerRental, clearArray: false);
        }
        if (!Enum.IsDefined(message.Command) || !Enum.IsDefined(message.Error)) throw new InvalidDataException("Unknown peer command.");
        byte[]? payload = payloadLength == 0 ? [] : null;
        if (payloadLength > 0)
        {
            payload = new byte[payloadLength];
            await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        }
        return message with { Payload = payload };
    }

    private sealed class PooledFrameWriter(int initialCapacity) : IBufferWriter<byte>, IDisposable
    {
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
        public int WrittenCount { get; private set; }
        public Span<byte> PrefixSpan => _buffer.AsSpan(0, 8);
        public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, WrittenCount);

        public void Advance(int count) => WrittenCount += count;

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            Ensure(sizeHint);
            return _buffer.AsMemory(WrittenCount);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            Ensure(sizeHint);
            return _buffer.AsSpan(WrittenCount);
        }

        private void Ensure(int sizeHint)
        {
            int required = Math.Max(1, sizeHint);
            if (required <= _buffer.Length - WrittenCount) return;
            var next = ArrayPool<byte>.Shared.Rent(Math.Max(WrittenCount + required, _buffer.Length * 2));
            _buffer.AsSpan(0, WrittenCount).CopyTo(next);
            // A failed UTF-8 write may have filled the exposed memory before Advance.
            ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
            _buffer = next;
        }

        public void Dispose()
        {
            var buffer = _buffer;
            _buffer = [];
            WrittenCount = 0;
            if (buffer.Length > 0) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
