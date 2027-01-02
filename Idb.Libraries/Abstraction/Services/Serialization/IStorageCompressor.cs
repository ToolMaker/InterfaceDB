// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Serialization;

/// <summary>A thread-safe codec for independently readable fields. Zero denotes raw bytes.
/// Reserve 1 for GZip. A codec identifier must always describe the same representation.</summary>
public interface IStorageCompressor
{
    byte CodecId { get; }
    byte[] Compress(ReadOnlyMemory<byte> input);
    /// <summary>Fill the entire bounded destination. Reject both shorter and longer output.</summary>
    void Decompress(ReadOnlyMemory<byte> input, Span<byte> destination);
}

/// <summary>Per-repository limits for marked strings, including the field codec's encoding.</summary>
public sealed record StorageCompressionOptions
{
    public int MinimumBytes { get; init; } = 256;
    public int MaximumExpandedBytes { get; init; } = 16 * 1024 * 1024;
    /// <summary>Optional application-owned provider. Otherwise use the registered compressor or GZip.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IStorageCompressor? Compressor { get; init; }
}
