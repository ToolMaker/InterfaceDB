// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text;
using System.Text.Unicode;
using InterfaceDB.Contracts;
using global::ProtoBuf;

namespace InterfaceDB.Serialization.Protobuf;

public sealed partial class ProtobufObjectSerializer<TContract> : IScalarEnvelopeReaderFactory<TContract>, IDeferredEnvelopeMetadata
    where TContract : class, IStoredContract<TContract>
{
    // Only ProtobufSchema owns every tag and member. A borrowed RuntimeTypeModel
    // can have custom conversions, callbacks, subtypes or default handling.
    internal Dictionary<Type, (int Number, string Member)[]>? ScalarMappings { get; init; }
    private readonly record struct ScalarField(int Tag, Type Type, int Slot);

    private HashSet<Type>? _revisionIndependent;
    bool IDeferredEnvelopeRevision.CanDeferRevision(Type implementation)
    {
        var types = Volatile.Read(ref _revisionIndependent);
        if (types is null)
        {
            types = ScalarLayouts([], forRevision: true).Keys.ToHashSet();
            Volatile.Write(ref _revisionIndependent, types);
        }
        return types.Contains(implementation);
    }

    byte[] IDeferredEnvelopeRevision.WriteRevision(byte[] owned, long expectedRevision, long newRevision)
    {
        // Only freshly encoded v1 envelopes come through here. Never assume a fixed
        // offset or width for a varint and never re-encode the application object.
        if (expectedRevision <= 0 || newRevision <= expectedRevision || owned.Length > _maximumBytes)
            throw new InvalidDataException("Invalid prepared Protobuf envelope.");
        int start, end;
        var reader = ProtoReader.State.Create(owned.AsMemory(), EnvelopeModel);
        try
        {
            for (int field = 1; field <= 3; field++)
            {
                if (reader.ReadFieldHeader() != field)
                    throw new InvalidDataException("Unexpected prepared Protobuf header.");
                reader.SkipField();
            }
            if (reader.ReadFieldHeader() != 4 || reader.WireType != WireType.Varint)
                throw new InvalidDataException("Missing prepared Protobuf revision.");
            start = checked((int)reader.GetPosition());
            if (reader.ReadInt64() != expectedRevision)
                throw new InvalidDataException("Unexpected prepared Protobuf revision.");
            end = checked((int)reader.GetPosition());
        }
        finally { reader.Dispose(); }

        Span<byte> bytes = stackalloc byte[9];
        int length = 0;
        while (newRevision >= 128)
        {
            bytes[length++] = (byte)((newRevision & 127) | 128);
            newRevision >>= 7;
        }
        bytes[length++] = (byte)newRevision;
        if (length != end - start)
        {
            int size = checked(owned.Length - (end - start) + length);
            if (size > _maximumBytes) throw new InvalidDataException("The revised envelope exceeds the payload limit.");
            var resized = new byte[size];
            owned.AsSpan(0, start).CopyTo(resized);
            owned.AsSpan(end).CopyTo(resized.AsSpan(start + length));
            owned = resized;
        }
        bytes[..length].CopyTo(owned.AsSpan(start));
        return owned;
    }

    byte[] IDeferredEnvelopeMetadata.WriteRevisionAndMetadata(byte[] owned, long expectedRevision,
        long newRevision, byte[] metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        // The envelope reader slices field 7 as ReadOnlyMemory. Neither the
        // application model nor any of its member accessors are invoked again.
        var message = ReadMessage(owned, out _);
        if (expectedRevision <= 0 || newRevision <= expectedRevision || message.Revision != expectedRevision)
            throw new InvalidDataException("Unexpected revision in the prepared Protobuf envelope.");
        message.Revision = newRevision;
        message.HasExtensionMetadata = true;
        message.ExtensionMetadata = metadata;
        Validate(message, writing: true);
        using var output = new BoundedBuffer(_maximumBytes);
        EnvelopeModel.Serialize(output, message);
        return output.Written.ToArray();
    }

    IScalarEnvelopeReader? IScalarEnvelopeReaderFactory<TContract>.BindScalarReader(IReadOnlyList<string> properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        var layouts = ScalarLayouts(properties);
        return layouts.Count == 0 ? null : new ScalarReader(this, layouts, properties.Count);
    }

    private readonly record struct ScalarLayout(string? TypeName, ScalarField[] Fields);

    private Dictionary<Type, ScalarLayout> ScalarLayouts(IReadOnlyList<string> properties, bool forRevision = false)
    {
        var layouts = new Dictionary<Type, ScalarLayout>();
        if ((!forRevision && !SupportsRetainedIndexValues) || ScalarMappings is null || !_useRuntimeType) return layouts;
        foreach (var (type, tags) in ScalarMappings)
        {
            if (ScalarPropertyMap<TContract>.Bind(type, properties, forRevision) is not { } fields ||
                tags.Length != fields.Length) continue;
            var lookup = fields.ToDictionary(f => f.Member.Name, StringComparer.Ordinal);
            if (tags.Any(t => !lookup.ContainsKey(t.Member))) continue;
            layouts.Add(type, new(type.AssemblyQualifiedName, tags.Select(t =>
            {
                var field = lookup[t.Member];
                return new ScalarField(t.Number, field.Member.PropertyType, field.Slot);
            }).ToArray()));
        }
        return layouts;
    }

    private sealed class ScalarReader(ProtobufObjectSerializer<TContract> owner,
        Dictionary<Type, ScalarLayout> layouts, int count) : IScalarEnvelopeIndexReader
    {
        public bool TryRead(ReadOnlyMemory<byte> payload, string expectedKey, string expectedVersion,
            out long revision, out object?[] values)
        {
            bool success = TryReadIndex(payload, expectedKey, expectedVersion, out var row);
            revision = row.Revision;
            values = success ? row.Values : [];
            return success;
        }

        public bool TryReadIndex(ReadOnlyMemory<byte> payload, string expectedKey, string expectedVersion,
            out ScalarEnvelopeIndexRow row)
        {
            row = default;
            try
            {
                var message = owner.ReadMessage(payload, out var type, expectedKey: expectedKey);
                if (message.Key != expectedKey || message.ContractVersion != expectedVersion ||
                    message.HasExtensionMetadata || message.EncryptedFields is { Count: > 0 } ||
                    !layouts.TryGetValue(type, out var layout)) return false;
                var reader = ProtoReader.State.Create(message.Payload, owner._model);
                try
                {
                    var result = count == 0 ? Array.Empty<object?>() : new object?[count];
                    foreach (var field in layout.Fields)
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
                    row = new(type, layout.TypeName, message.CacheObject, message.Revision, result);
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
