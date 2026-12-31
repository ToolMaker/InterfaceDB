namespace InterfaceDB.Serialization;

/// <summary>A typed value without a database envelope, revision or storage identity.</summary>
public interface IValueSerializer<T>
{
    byte[] Serialize(T value);
    T Deserialize(ReadOnlyMemory<byte> bytes);
}
