// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace InterfaceDB.Serialization;

// The frame sits INSIDE the authenticated ciphertext for a protected string.
// For a plain string the checksum detects accidental corruption, not tampering.
internal sealed class StringFieldCodec
{
    private const int Header = 6;
    private const int Check = 8;
    private readonly IStorageCompressor _compressor;
    private readonly int _minimum, _maximum;

    internal StringFieldCodec(StorageCompressionOptions? options = null)
    {
        options ??= new();
        _compressor = options.Compressor ?? GZipStorageCompressor.Default;
        _minimum = options.MinimumBytes;
        _maximum = options.MaximumExpandedBytes;
        if (_minimum < 0 || _maximum <= 0 || _maximum > Array.MaxLength - Header - Check || _compressor.CodecId == 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Invalid string codec or size bounds.");
    }

    internal byte[] Pack(ReadOnlyMemory<byte> input)
    {
        if (input.Length > _maximum) throw new InvalidDataException("String exceeds the configured expansion limit.");
        var payload = input;
        byte codec = 0;
        if (input.Length >= _minimum && !input.IsEmpty)
        {
            var compressed = _compressor.Compress(input);
            if (compressed.Length == 0) throw new InvalidDataException("The string compressor returned no data.");
            if (compressed.Length < input.Length)
            {
                payload = compressed;
                codec = _compressor.CodecId;
            }
        }
        byte[] frame = new byte[Header + payload.Length + Check];
        frame[0] = 1;
        frame[1] = codec;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(2), input.Length);
        payload.Span.CopyTo(frame.AsSpan(Header));
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(frame.AsSpan(0, frame.Length - Check), digest);
        digest[..Check].CopyTo(frame.AsSpan(frame.Length - Check));
        return frame;
    }

    internal ReadOnlyMemory<byte> Unpack(ReadOnlyMemory<byte> frame)
    {
        if (frame.Length < Header + Check || frame.Length > _maximum + Header + Check || frame.Span[0] != 1)
            throw new InvalidDataException("Invalid or unsupported stored string frame.");
        var length = BinaryPrimitives.ReadInt32LittleEndian(frame.Span[2..]);
        if ((uint)length > (uint)_maximum) throw new InvalidDataException("String expansion exceeds the configured limit.");
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(frame.Span[..^Check], digest);
        if (!digest[..Check].SequenceEqual(frame.Span[^Check..]))
            throw new InvalidDataException("Stored string checksum mismatch.");
        var payload = frame[Header..^Check];
        var codec = frame.Span[1];
        if (codec == 0) return length == payload.Length ? payload : throw new InvalidDataException("Invalid raw string length.");
        if (codec != _compressor.CodecId) throw new NotSupportedException("The stored string codec is unavailable.");
        if (payload.IsEmpty || payload.Length >= length) throw new InvalidDataException("Invalid compressed string length.");
        byte[] output = new byte[length];
        _compressor.Decompress(payload, output);
        return output;
    }
}
