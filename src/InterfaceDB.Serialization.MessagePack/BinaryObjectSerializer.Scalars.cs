// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Text.Unicode;
using InterfaceDB.Contracts;
using global::MessagePack;
using SerializerFoundation;

namespace InterfaceDB.Serialization.MessagePack;

public sealed partial class BinaryObjectSerializer<TContract> : IScalarEnvelopeReaderFactory<TContract>, IDeferredEnvelopeMetadata
    where TContract : class, IStoredContract<TContract>
{
    // Bind only the string-keyed maps of simple, explicitly allowed classes.
    // Alternate layouts and migrations keep the ordinary decoder.
    private sealed record ScalarField(byte[] Name, Type Type, int Slot);

    private HashSet<Type>? _revisionIndependent;
    bool IDeferredEnvelopeRevision.CanDeferRevision(Type implementation)
    {
        var types = Volatile.Read(ref _revisionIndependent);
        if (types is null)
        {
            types = ScalarLayouts([], LayoutUse.Compare).Select(layout => layout.Type).ToHashSet();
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

    byte[] IDeferredEnvelopeMetadata.WriteRevisionAndMetadata(byte[] owned, long expectedRevision,
        long newRevision, byte[] metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ValidateExtensionMetadataForWrite(metadata);
        // IDB6 keeps the application payload after the six envelope fields.
        // Only walk the fixed header. A resized receipt moves opaque bytes once.
        if (expectedRevision <= 0 || newRevision <= expectedRevision || ReadRevisionHeader(owned) != expectedRevision)
            throw new InvalidDataException("Unexpected revision in the prepared MessagePack envelope.");
        var reader = new ReadOnlySpanReadBuffer(owned.AsSpan(12));
        for (int i = 0; i < 5; i++) reader.Skip();
        var start = checked(12 + (int)reader.BytesConsumed);
        int prior = reader.TryReadNil() ? -1 : reader.ReadPayload(reader.ReadBinHeader()).Length;
        var end = checked(12 + (int)reader.BytesConsumed);
        if (prior == metadata.Length)
            metadata.CopyTo(owned, end - metadata.Length);
        else
        {
            using var buffer = new PooledByteBufferWriter();
            var writer = new BufferWriterWriteBuffer(buffer);
            writer.WriteBinary(metadata);
            writer.Flush();
            var receipt = buffer.WrittenSpan;
            var resized = new byte[checked(owned.Length - (end - start) + receipt.Length)];
            owned.AsSpan(0, start).CopyTo(resized);
            receipt.CopyTo(resized.AsSpan(start));
            owned.AsSpan(end).CopyTo(resized.AsSpan(start + receipt.Length));
            owned = resized;
        }
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(owned.AsSpan(4), newRevision);
        return owned;
    }

    private enum LayoutUse { Capture, Project, Compare }

    private IEnumerable<(Type Type, ScalarPropertyMap<TContract>.Field[] Fields)> ScalarLayouts(
        IReadOnlyList<string> properties, LayoutUse use = LayoutUse.Capture)
    {
        bool forRevision = use == LayoutUse.Compare;
        foreach (var type in _runtimeTypeAllowlist.RuntimeTypes)
        {
            // Restamping changes only the fixed envelope header. An explicitly keyed
            // plain MessagePack object is eligible when its envelope is excluded.
            // Projection verifies every map key and field in order. Capture must
            // reproduce the ordinary writer byte for byte, so remains contractless.
            var attribute = type.GetCustomAttribute<MessagePackObjectAttribute>();
            if (!((IScalarSnapshotPolicy)this).CanCopyScalars(type) ||
                (attribute is not null && !forRevision && (use == LayoutUse.Capture || !attribute.KeyAsPropertyName)) ||
                type.IsDefined(typeof(DataContractAttribute)) ||
                type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .Any(c => c.IsDefined(typeof(SerializationConstructorAttribute))) ||
                ScalarPropertyMap<TContract>.Bind(type, properties, forRevision) is not { } fields ||
                fields.Any(f => f.Member.IsDefined(typeof(IgnoreDataMemberAttribute)) || f.Member.IsDefined(typeof(DataMemberAttribute)) ||
                    f.Member.IsDefined(typeof(IgnoreMemberAttribute)) || (!forRevision && f.Member.IsDefined(typeof(KeyAttribute)))))
                continue;
            var shell = type.GetProperty(nameof(IStoredContract<TContract>.Envelope))!;
            if (attribute is not null && !shell.IsDefined(typeof(IgnoreMemberAttribute))) continue;
            if (!forRevision && !shell.IsDefined(typeof(IgnoreDataMemberAttribute)) && !shell.IsDefined(typeof(IgnoreMemberAttribute)))
                continue;
            yield return (type, fields);
        }
    }

    IScalarEnvelopeReader? IScalarEnvelopeReaderFactory<TContract>.BindScalarReader(IReadOnlyList<string> properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        if (!SupportsRetainedIndexValues) return null;
        var layouts = ScalarLayouts(properties, LayoutUse.Project).ToDictionary(e => e.Type, e => e.Fields.Select(f =>
            new ScalarField(Encoding.UTF8.GetBytes(f.Member.Name), f.Member.PropertyType, f.Slot)).ToArray());
        return layouts.Count == 0 ? null : new ScalarReader(this, layouts, properties.Count);
    }

    private sealed class ScalarReader(BinaryObjectSerializer<TContract> owner,
        Dictionary<Type, ScalarField[]> layouts, int count) : IScalarEnvelopeIndexReader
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
            if (payload.Length > owner._maximumPayloadBytes) return false;
            try
            {
                var stamp = ReadRevisionHeader(payload);
                var reader = new ReadOnlySpanReadBuffer(payload.Span[HeaderBytes..]);
                if (owner.ReadVersion(ref reader) != expectedVersion || ReadKey(ref reader, expectedKey) != expectedKey)
                    return false;
                var typeName = owner.ReadTypeName(ref reader, out var type, out _);
                if (!layouts.TryGetValue(type, out var fields)) return false;
                var cache = reader.ReadBoolean();
                if (!reader.IsEmptyMap() || reader.ReadMapHeader() != 0 ||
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
                    else if (field.Type == typeof(byte[]) && slot < 0)
                    {
                        if (!reader.TryReadNil()) reader.ReadPayload(reader.ReadBinHeader());
                    }
                    else return false;
                }
                if (reader.BytesRemaining != 0) return false;
                row = new(type, typeName, cache, stamp, result);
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
