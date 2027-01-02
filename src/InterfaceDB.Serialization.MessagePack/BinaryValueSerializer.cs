// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using global::MessagePack;

namespace InterfaceDB.Serialization.MessagePack;

/// <summary>Serializes a typed standalone value. Use BinaryObjectSerializer for storage envelopes.</summary>
public sealed class BinaryValueSerializer<T> : IValueSerializer<T>
{
    public byte[] Serialize(T value) => MessagePackSerializer.Serialize(value, BinarySequenceOptions.Untrusted);

    public T Deserialize(ReadOnlyMemory<byte> bytes) =>
        MessagePackSerializer.Deserialize<T>(bytes.Span, BinarySequenceOptions.Untrusted);
}
