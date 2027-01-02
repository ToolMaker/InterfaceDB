// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files.Segments;

namespace InterfaceDB.Repositories.Adapters.Embedded;

// A bounded, process-local rejection test. Only a difference is informative.
// A matching prefix, a collision or a missing hint always takes the full,
// validated storage comparison. Never use this value as proof of equality.
internal static class PayloadChangeHint
{
    internal static ushort Create(ReadOnlySpan<byte> bytes)
    {
        // Two bytes fit beside the envelope's existing flags. Bound the work
        // even when the body is very large. Reserve zero for unseeded entries.
        var prefix = bytes[..Math.Min(bytes.Length, 512)];
        var hint = unchecked((ushort)(Crc32C.Compute(prefix) ^ (uint)bytes.Length));
        return hint == 0 ? (ushort)1 : hint;
    }
}
