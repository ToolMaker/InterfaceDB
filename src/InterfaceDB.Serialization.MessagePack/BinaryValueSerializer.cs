using global::MessagePack;

namespace InterfaceDB.Serialization.MessagePack;

/// <summary>Serializes a typed standalone value. Use BinaryObjectSerializer for storage envelopes.</summary>
public sealed class BinaryValueSerializer<T> : IValueSerializer<T>
{
    public byte[] Serialize(T value) => MessagePackSerializer.Serialize(value, BinarySequenceOptions.Untrusted);

    public T Deserialize(ReadOnlyMemory<byte> bytes) =>
        MessagePackSerializer.Deserialize<T>(bytes, BinarySequenceOptions.Untrusted);
}
