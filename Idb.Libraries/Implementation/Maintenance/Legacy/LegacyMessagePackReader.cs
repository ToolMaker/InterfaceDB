using System.Buffers;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Serialization;
using MessagePack;
using MessagePack.Resolvers;

namespace Idb.Libraries.Implementation.Maintenance;

/// <summary>
/// Reads a trusted legacy envelope as data. The outer type name is never activated.
/// Only an explicitly enrolled implementation may be decoded and the decoder is
/// the ordinary typed IDB reader, never the typeless runtime resolver.
/// </summary>
internal sealed class LegacyMessagePackReader<T>(
    StoredRuntimeTypeAllowlist<T> types, BinaryObjectSerializer<T> serializer)
    where T : class, IStoredContract<T>
{
    private const sbyte Typeless = 100;
    private static readonly MessagePackSerializerOptions Options = MessagePackSerializerOptions.Standard
        .WithResolver(ContractlessStandardResolver.Instance).WithSecurity(MessagePackSecurity.UntrustedData);

    public IObjectEnvelope<T> Read(ReadOnlyMemory<byte> payload)
    {
        var reader = new MessagePackReader(payload);
        if (reader.NextMessagePackType == MessagePackType.Extension)
        {
            var root = Unwrap(ref reader, out var name);
            if (!reader.End || !name.StartsWith(typeof(FileObjectEnvelope<>).FullName + "[[", StringComparison.Ordinal))
                throw new InvalidDataException();
            return ReadMap(ref root);
        }
        return ReadMap(ref reader);
    }

    private IObjectEnvelope<T> ReadMap(ref MessagePackReader reader)
    {
        var count = reader.ReadMapHeader();
        if (count is < 3 or > 64) throw new InvalidDataException();
        string? key = null, version = null, declared = null, embedded = null;
        long revision = 0;
        bool cache = false;
        ReadOnlySequence<byte> instance = default;
        byte[]? metadata = null;
        Dictionary<string, EncryptedFieldValue>? fields = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var property = reader.ReadString() ?? throw new InvalidDataException();
            if (!seen.Add(property)) throw new InvalidDataException();
            switch (property)
            {
                case "EnvelopeCacheKey": key = reader.ReadString(); break;
                case "VersionTag": version = reader.ReadString(); break;
                case "ImplementationTypeName": declared = reader.ReadString(); break;
                case "RevisionTimestampUtcMicroseconds": revision = reader.ReadInt64(); break;
                case "CacheObjectInstance": cache = reader.ReadBoolean(); break;
                case "ExtensionMetadata": metadata = reader.ReadBytes()?.ToArray(); break;
                case "EncryptedFields":
                    if (!reader.TryReadNil())
                    {
                        var raw = ReadValue(ref reader);
                        fields = MessagePackSerializer.Deserialize<Dictionary<string, EncryptedFieldValue>>(raw, Options);
                    }
                    break;
                case "ObjectInstance":
                    if (reader.NextMessagePackType == MessagePackType.Extension)
                    {
                        var inner = Unwrap(ref reader, out embedded);
                        instance = ReadValue(ref inner);
                        if (!inner.End) throw new InvalidDataException();
                    }
                    else instance = ReadValue(ref reader);
                    break;
                // Historical runtime and cache state, never part of a current record.
                case "ObjectInstanceWeakReference" or "Location" or "State" or "_commitOrder" or "_weak"
                    or "_encryptedFields" or "Idb.Libraries.Abstractions.Services.Serialization.IEnvelopeRuntimeState.CommitOrder"
                    or "Idb.Libraries.Abstractions.Services.Serialization.IEnvelopeCacheState<TContract>.CommittedSnapshot"
                    or "Idb.Libraries.Abstractions.Services.Serialization.IEnvelopeCacheState<TContract>.CachedOwner":
                    ReadValue(ref reader);
                    break;
                default: throw new InvalidDataException();
            }
        }

        if (!reader.End || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(version)
            || revision < 0 || instance.IsEmpty) throw new InvalidDataException();
        var identifier = embedded ?? declared;
        if (string.IsNullOrWhiteSpace(identifier) || !types.TryResolve(identifier, out var implementation)
            || (!string.IsNullOrEmpty(declared) && (!types.TryResolve(declared, out var explicitType) || explicitType != implementation)))
            throw new UnapprovedImplementationException();

        var buffer = new ArrayBufferWriter<byte>();
        buffer.Write("IDB6"u8);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buffer.GetSpan(8), revision);
        buffer.Advance(8);
        var writer = new MessagePackWriter(buffer);
        writer.Write(version);
        writer.Write(key);
        writer.Write(implementation.AssemblyQualifiedName);
        writer.Write(cache);
        MessagePackSerializer.Serialize(ref writer, fields ?? [], Options);
        writer.Write(metadata);
        writer.WriteRaw(instance);
        writer.Flush();

        var envelope = serializer.Deserialize(buffer.WrittenSpan.ToArray());
        // Reject a shape mismatch, including otherwise silently ignored private
        // or renamed members. Such a contract needs a dedicated mapping.
        if (!serializer.Serialize(envelope).AsSpan().SequenceEqual(buffer.WrittenSpan))
            throw new InvalidDataException("Legacy data does not round-trip with the enrolled implementation.");
        return envelope;
    }

    private static MessagePackReader Unwrap(ref MessagePackReader reader, out string typeName)
    {
        var extension = reader.ReadExtensionFormat();
        if (extension.TypeCode != Typeless) throw new InvalidDataException();
        var inner = new MessagePackReader(extension.Data);
        typeName = inner.ReadString() ?? throw new InvalidDataException();
        return inner;
    }

    // Bound traversal even for values ignored by the current envelope. In
    // particular never invoke a nested typeless extension's type resolver.
    private static ReadOnlySequence<byte> ReadValue(ref MessagePackReader reader, int depth = 0)
    {
        if (depth > 64) throw new InvalidDataException();
        var start = reader.Position;
        var children = reader.NextMessagePackType switch
        {
            MessagePackType.Map => checked(2 * reader.ReadMapHeader()),
            MessagePackType.Array => reader.ReadArrayHeader(),
            _ => -1
        };
        if (children < 0)
        {
            if (reader.NextMessagePackType == MessagePackType.Extension)
            {
                if (reader.ReadExtensionFormat().TypeCode == Typeless) throw new InvalidDataException();
            }
            else reader.Skip();
        }
        for (var i = 0; i < children; i++) ReadValue(ref reader, depth + 1);
        return reader.Sequence.Slice(start, reader.Position);
    }
}

internal sealed class UnapprovedImplementationException : Exception;
