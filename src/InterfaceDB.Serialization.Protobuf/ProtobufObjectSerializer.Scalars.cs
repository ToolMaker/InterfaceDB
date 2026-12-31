using System.Text;
using System.Text.Unicode;
using InterfaceDB.Contracts;
using global::ProtoBuf;

namespace InterfaceDB.Serialization.Protobuf;

public sealed partial class ProtobufObjectSerializer<TContract> : IScalarEnvelopeReaderFactory<TContract>
    where TContract : class, IStoredContract<TContract>
{
    // Only ProtobufSchema owns every tag and member. A borrowed RuntimeTypeModel
    // can have custom conversions, callbacks, subtypes or default handling.
    internal Dictionary<Type, (int Number, string Member)[]>? ScalarMappings { get; init; }
    private readonly record struct ScalarField(int Tag, Type Type, int Slot);

    IScalarEnvelopeReader? IScalarEnvelopeReaderFactory<TContract>.BindScalarReader(IReadOnlyList<string> properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        if (!SupportsRetainedIndexValues || ScalarMappings is null || !_useRuntimeType) return null;
        var layouts = new Dictionary<Type, ScalarField[]>();
        foreach (var (type, tags) in ScalarMappings)
        {
            if (ScalarPropertyMap<TContract>.Bind(type, properties) is not { } fields ||
                tags.Length != fields.Length) continue;
            var lookup = fields.ToDictionary(f => f.Member.Name, StringComparer.Ordinal);
            if (tags.Any(t => !lookup.ContainsKey(t.Member))) continue;
            layouts.Add(type, tags.Select(t =>
            {
                var field = lookup[t.Member];
                return new ScalarField(t.Number, field.Member.PropertyType, field.Slot);
            }).ToArray());
        }
        return layouts.Count == 0 ? null : new ScalarReader(this, layouts, properties.Count);
    }

    private sealed class ScalarReader(ProtobufObjectSerializer<TContract> owner,
        Dictionary<Type, ScalarField[]> layouts, int count) : IScalarEnvelopeReader
    {
        public bool TryRead(ReadOnlyMemory<byte> payload, string expectedKey, string expectedVersion,
            out long revision, out object?[] values)
        {
            revision = 0;
            values = [];
            try
            {
                var message = owner.ReadMessage(payload, out var type, expectedKey: expectedKey);
                if (message.Key != expectedKey || message.ContractVersion != expectedVersion ||
                    message.HasExtensionMetadata || message.EncryptedFields is { Count: > 0 } ||
                    !layouts.TryGetValue(type, out var fields)) return false;
                var reader = ProtoReader.State.Create(message.Payload, owner._model);
                try
                {
                    var result = count == 0 ? Array.Empty<object?>() : new object?[count];
                    foreach (var field in fields)
                    {
                        // Missing values can depend on the constructor. Let the model
                        // handle omitted defaults, duplicates and unknown fields.
                        if (reader.ReadFieldHeader() != field.Tag) return false;
                        int slot = field.Slot;
                        if (field.Type == typeof(string))
                        {
                            var text = EnvelopeReader.Bytes(ref reader, message.Payload);
                            if (!Utf8.IsValid(text.Span)) return false;
                            if (slot >= 0) result[slot] = Encoding.UTF8.GetString(text.Span);
                        }
                        else if (field.Type == typeof(byte[]) && slot < 0)
                            _ = EnvelopeReader.Bytes(ref reader, message.Payload);
                        else if (reader.WireType != WireType.Varint) return false;
                        else if (field.Type == typeof(int))
                        {
                            var value = reader.ReadInt32();
                            if (slot >= 0) result[slot] = value;
                        }
                        else if (field.Type == typeof(long))
                        {
                            var value = reader.ReadInt64();
                            if (slot >= 0) result[slot] = value;
                        }
                        else if (field.Type == typeof(bool))
                        {
                            var value = reader.ReadBoolean();
                            if (slot >= 0) result[slot] = value;
                        }
                        else return false;
                    }
                    if (reader.GetPosition() != message.Payload.Length) return false;
                    values = result;
                    revision = message.Revision;
                    return true;
                }
                finally { reader.Dispose(); }
            }
            catch (Exception error) when (error is InvalidDataException or ProtoException or OverflowException
                or ArgumentException or FormatException or InvalidOperationException or EndOfStreamException)
            {
                return false;
            }
        }
    }
}
