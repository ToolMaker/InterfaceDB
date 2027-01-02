// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.IO.Compression;
using System.Runtime.InteropServices;

namespace InterfaceDB.Serialization;

public sealed class GZipStorageCompressor : IStorageCompressor
{
    internal static GZipStorageCompressor Default { get; } = new();
    public byte CodecId => 1;

    public byte[] Compress(ReadOnlyMemory<byte> input)
    {
        using var output = new MemoryStream();
        using (var zip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            zip.Write(input.Span);
        return output.ToArray();
    }

    public void Decompress(ReadOnlyMemory<byte> input, Span<byte> destination)
    {
        using var bytes = MemoryMarshal.TryGetArray(input, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(input.ToArray(), writable: false);
        using var zip = new GZipStream(bytes, CompressionMode.Decompress);
        try { zip.ReadExactly(destination); }
        catch (EndOfStreamException e) { throw new InvalidDataException("Truncated compressed field.", e); }
        if (zip.ReadByte() != -1) throw new InvalidDataException("Expanded field exceeds its declared size.");
    }
}
