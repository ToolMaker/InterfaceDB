// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using System.Text;
using InterfaceDB.Contracts;
using InterfaceDB.Serialization;

namespace InterfaceDB.Engine.Indexes;

// A rebuildable checkpoint has its own fixed codec. It neither retains another
// copy on live rows nor invokes an application's record codec on every checkpoint.
// Compress one opted-in scalar at a time, never a mixture of different records.
internal sealed record CompressedIndexDocument(SearchDocument Document, byte[]? Text)
{
    // Limit the additional decoded UTF-8 text per catalog. Once the budget is
    // used, the writer leaves subsequent values in their ordinary representation.
    internal const long ExpansionBudget = 128L * 1024 * 1024;
    private static readonly StringFieldCodec Codec = new();
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static bool Applies(SearchIndexDefinition field) => field.StoreProjection
        && (field.Mode & SearchIndexMode.All) != 0
        && field.Accessors.Count == 1 && field.Accessors[0].IsDefined(typeof(CompressedStorageFieldAttribute), false);

    internal static CompressedIndexDocument ForStorage(SearchDocument source, ref long remaining)
    {
        if (source.Scalar is not { } scalar) return new(source, null);
        int length = Utf8.GetByteCount(scalar);
        if (length < 256 || length > remaining) return new(source, null);
        var bytes = Utf8.GetBytes(scalar);
        try
        {
            var frame = Codec.Pack(bytes);
            // The JSON table encodes byte arrays as base64. Include its overhead.
            if (4L * ((frame.Length + 2) / 3) + 12 >= length)
            {
                CryptographicOperations.ZeroMemory(frame);
                return new(source, null);
            }
            remaining -= length;
            return new(source with { Scalar = null }, frame);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal SearchDocument Open(ref long remaining)
    {
        if (Document is null || (Text is not null && Document.Scalar is not null))
            throw new InvalidDataException("Invalid compressed index data.");
        if (Text is null) return Document;
        var bytes = Codec.Unpack(Text);
        try
        {
            if ((remaining -= bytes.Length) < 0) throw new InvalidDataException("Expanded index text exceeds the checkpoint limit.");
            return Document with { Scalar = Utf8.GetString(bytes.Span) };
        }
        finally
        {
            if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(bytes, out var data))
                CryptographicOperations.ZeroMemory(data.AsSpan());
        }
    }
}
