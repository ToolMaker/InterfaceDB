// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using global::MessagePack;
using SerializerFoundation;

namespace InterfaceDB.Serialization.MessagePack;

/// <summary>Field values have their own stored format, independent of the enclosing record.</summary>
internal sealed class BinaryValueCodec : IFieldValueCodec, ISerializedMemberPolicy
{
    internal static readonly BinaryValueCodec Instance = new();
    private static readonly MessagePackSerializerOptions ReadOptions =
        MessagePackSerializerOptions.Default;

    public byte[] Encode(Type declaredType, object? value) =>
        MessagePackSerializer.Serialize(declaredType, value, MessagePackSerializerOptions.Default);

    public object? Decode(Type declaredType, ReadOnlyMemory<byte> payload) =>
        MessagePackSerializer.Deserialize(declaredType, payload.Span, ReadOptions);

    public void Validate(Type declaredType, ReadOnlyMemory<byte> payload)
    {
        var reader = new ReadOnlySpanReadBuffer(payload.Span);
        _ = MessagePackSerializer.Deserialize(declaredType, ref reader, ReadOptions);
        if (reader.BytesRemaining != 0) throw new InvalidDataException("Trailing bytes in an encrypted field.");
    }

    public bool IsIgnored(MemberInfo member) => member.IsDefined(typeof(IgnoreMemberAttribute))
        || member.IsDefined(typeof(System.Runtime.Serialization.IgnoreDataMemberAttribute));
}
