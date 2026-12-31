using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Text.Unicode;
using InterfaceDB.Contracts;
using global::MessagePack;

namespace InterfaceDB.Serialization.MessagePack;

public sealed partial class BinaryObjectSerializer<TContract> : IScalarEnvelopeReaderFactory<TContract>, IDeferredEnvelopeRevision
    where TContract : class, IStoredContract<TContract>
{
    // Accept only the contractless map actually written for simple, explicitly
    // allowed classes. Alternate layouts and migrations keep the ordinary decoder.
    private sealed record ScalarField(byte[] Name, Type Type, int Slot);

    private HashSet<Type>? _revisionIndependent;
    bool IDeferredEnvelopeRevision.CanDeferRevision(Type implementation)
    {
        var types = Volatile.Read(ref _revisionIndependent);
        if (types is null)
        {
            types = ScalarLayouts([], forRevision: true).Select(layout => layout.Type).ToHashSet();
            Volatile.Write(ref _revisionIndependent, types);
        }
        return types.Contains(implementation);
    }

    byte[] IDeferredEnvelopeRevision.WriteRevision(byte[] owned, long expectedRevision, long newRevision)
    {
        if (expectedRevision <= 0 || newRevision <= expectedRevision || ReadRevisionHeader(owned) != expectedRevision)
            throw new InvalidDataException("Unexpected revision in the prepared MessagePack envelope.");
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(owned.AsSpan(4), newRevision);
        return owned;
    }

    private IEnumerable<(Type Type, ScalarPropertyMap<TContract>.Field[] Fields)> ScalarLayouts(
        IReadOnlyList<string> properties, bool forRevision = false)
    {
        foreach (var type in _runtimeTypeAllowlist.RuntimeTypes)
        {
            // Restamping changes only the fixed envelope header. An explicitly keyed
            // plain MessagePack object is eligible when its envelope is excluded.
            // Direct field reads and capture still require the contractless layout.
            var attributed = type.IsDefined(typeof(MessagePackObjectAttribute));
            if (!((IScalarSnapshotPolicy)this).CanCopyScalars(type) ||
                (attributed && !forRevision) || type.IsDefined(typeof(DataContractAttribute)) ||
                type.GetConstructors().Any(c => c.IsDefined(typeof(SerializationConstructorAttribute))) ||
                ScalarPropertyMap<TContract>.Bind(type, properties, forRevision) is not { } fields ||
                fields.Any(f => f.Member.IsDefined(typeof(IgnoreDataMemberAttribute)) || f.Member.IsDefined(typeof(DataMemberAttribute)) ||
                    f.Member.IsDefined(typeof(IgnoreMemberAttribute)) || (!forRevision && f.Member.IsDefined(typeof(KeyAttribute)))))
                continue;
            var shell = type.GetProperty(nameof(IStoredContract<TContract>.Envelope))!;
            if (attributed && !shell.IsDefined(typeof(IgnoreMemberAttribute))) continue;
            if (!forRevision && !shell.IsDefined(typeof(IgnoreDataMemberAttribute)) && !shell.IsDefined(typeof(IgnoreMemberAttribute)))
                continue;
            yield return (type, fields);
        }
    }

    IScalarEnvelopeReader? IScalarEnvelopeReaderFactory<TContract>.BindScalarReader(IReadOnlyList<string> properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        if (!SupportsRetainedIndexValues) return null;
        var layouts = ScalarLayouts(properties).ToDictionary(e => e.Type, e => e.Fields.Select(f =>
            new ScalarField(Encoding.UTF8.GetBytes(f.Member.Name), f.Member.PropertyType, f.Slot)).ToArray());
        return layouts.Count == 0 ? null : new ScalarReader(this, layouts, properties.Count);
    }

    private sealed class ScalarReader(BinaryObjectSerializer<TContract> owner,
        Dictionary<Type, ScalarField[]> layouts, int count) : IScalarEnvelopeReader
    {
        public bool TryRead(ReadOnlyMemory<byte> payload, string expectedKey, string expectedVersion,
            out long revision, out object?[] values)
        {
            revision = 0;
            values = [];
            if (payload.Length > owner._maximumPayloadBytes) return false;
            try
            {
                var stamp = ReadRevisionHeader(payload);
                var reader = new MessagePackReader(payload[HeaderBytes..]);
                if (owner.ReadVersion(ref reader) != expectedVersion || ReadKey(ref reader, expectedKey) != expectedKey)
                    return false;
                owner.ReadTypeName(ref reader, out var type, out _);
                if (!layouts.TryGetValue(type, out var fields)) return false;
                reader.ReadBoolean();
                if (reader.NextCode != MessagePackCode.MinFixMap || reader.ReadMapHeader() != 0 ||
                    !reader.TryReadNil() || reader.ReadMapHeader() != fields.Length) return false;

                var result = count == 0 ? Array.Empty<object?>() : new object?[count];
                foreach (var field in fields)
                {
                    if (!reader.TryReadStringSpan(out var name) || !name.SequenceEqual(field.Name)) return false;
                    int slot = field.Slot;
                    if (field.Type == typeof(string))
                    {
                        if (reader.TryReadNil()) continue;
                        if (!reader.TryReadStringSpan(out var text) || !Utf8.IsValid(text)) return false;
                        if (slot >= 0) result[slot] = Encoding.UTF8.GetString(text);
                    }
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
                    else if (field.Type == typeof(byte[]) && slot < 0) reader.ReadBytes();
                    else return false;
                }
                if (!reader.End) return false;
                values = result;
                revision = stamp;
                return true;
            }
            catch (Exception e) when (e is InvalidDataException or MessagePackSerializationException
                or EndOfStreamException or OverflowException or ArgumentException)
            {
                // Let the full decoder provide the ordinary error or compatibility behavior.
                return false;
            }
        }
    }
}
