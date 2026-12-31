using System.Reflection;
using global::MessagePack;

namespace InterfaceDB.Serialization.MessagePack;

/// <summary>Field values have their own stored format, independent of the enclosing record.</summary>
internal sealed class BinaryValueCodec : IFieldValueCodec, ISerializedMemberPolicy
{
    internal static readonly BinaryValueCodec Instance = new();
    private static readonly MessagePackSerializerOptions ReadOptions =
        MessagePackSerializerOptions.Standard.WithSecurity(MessagePackSecurity.UntrustedData);

    public byte[] Encode(Type declaredType, object? value) =>
        MessagePackSerializer.Serialize(declaredType, value, MessagePackSerializerOptions.Standard);

    public object? Decode(Type declaredType, ReadOnlyMemory<byte> payload) =>
        MessagePackSerializer.Deserialize(declaredType, payload, ReadOptions);

    public void Validate(Type declaredType, ReadOnlyMemory<byte> payload)
    {
        var reader = new MessagePackReader(payload);
        _ = MessagePackSerializer.Deserialize(declaredType, ref reader, ReadOptions);
        if (!reader.End) throw new InvalidDataException("Trailing bytes in an encrypted field.");
    }

    public bool IsIgnored(MemberInfo member) => member.IsDefined(typeof(IgnoreMemberAttribute))
        || member.IsDefined(typeof(System.Runtime.Serialization.IgnoreDataMemberAttribute));
}
