// Copyright (c) 2025-2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Reflection;
using System.Text;
using InterfaceDB.Contracts;
using InterfaceDB.Security.Encryption;
using global::MessagePack;
using SerializerFoundation;

namespace InterfaceDB.Serialization.MessagePack;

/// <summary>
/// Binary serializer (MessagePack-backed) that produces compact payloads compatible across contract versions.
/// </summary>
public sealed partial class BinaryObjectSerializer<TContract> : IBoundedRevisionObjectSerializer<TContract>, ICanonicalObjectSerializer<TContract>,
    IScalarSnapshotPolicy, IFieldValueCodecProvider, IStorageFieldTableSerializer,
    IParallelEnvelopeDecoder, IStableIndexValueDecoder, IKeyAwareEnvelopeDecoder<TContract>, IFieldCiphertextEditor<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private const string DefaultExtension = ".mpk";
    private const int HeaderBytes = 12;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, TypeSerializationInfo> TypeSerializationCache = new();
    private readonly int _maximumPayloadBytes;
    private readonly StoredRuntimeTypeAllowlist<TContract> _runtimeTypeAllowlist;
    private CachedTypeName? _cachedReadTypeName;
    private CachedVersion? _cachedReadVersion;

    // One bounded, owned UTF-8 header per serializer. Never retain a slice of an entity payload.
    private sealed record CachedTypeName(byte[] Utf8, string Value, Type RuntimeType, TypeSerializationInfo TypeInfo);
    private sealed record CachedVersion(byte[] Utf8, string Value);
    private const int MaximumCachedTypeNameBytes = 1024;

    public int MaximumPayloadBytes => _maximumPayloadBytes;
    IFieldValueCodec IFieldValueCodecProvider.FieldValues => BinaryValueCodec.Instance;
    bool IScalarSnapshotPolicy.CanCopyScalars(Type implementation) =>
        !implementation.IsDefined(typeof(MessagePackFormatterAttribute))
        && !typeof(IMessagePackSerializationCallbackReceiver).IsAssignableFrom(implementation)
        && !implementation.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Any(static p => p.IsDefined(typeof(MessagePackFormatterAttribute)));
    bool IParallelEnvelopeDecoder.SupportsParallelReads => true;
    public bool SupportsRetainedIndexValues { get; init; } = true;

    private sealed record TypeSerializationInfo(
        string TypeName,
        SerializeTypedBufferDelegate SerializeBuffer,
        DeserializeTypedBufferDelegate DeserializeBuffer);

    private delegate void SerializeTypedBufferDelegate(
        ref BufferWriterWriteBuffer writer, object instance, MessagePackSerializerOptions options);

    private delegate object? DeserializeTypedBufferDelegate(
        ref ReadOnlySpanReadBuffer reader, MessagePackSerializerOptions options);

    public BinaryObjectSerializer(
        int maximumPayloadBytes = 256 * 1024 * 1024,
        StoredRuntimeTypeAllowlist<TContract>? runtimeTypeAllowlist = null)
    {
        if (maximumPayloadBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumPayloadBytes));
        }

        _maximumPayloadBytes = maximumPayloadBytes;
        _runtimeTypeAllowlist = runtimeTypeAllowlist ?? StoredRuntimeTypeAllowlist<TContract>.Default;
    }

    public byte[] Serialize(IObjectEnvelope<TContract> obj)
        => SerializeCore(obj, canonical: false);

    public byte[] SerializeCanonical(IObjectEnvelope<TContract> obj)
        => SerializeCore(obj, canonical: true);

    private static string StableTypeIdentity(Type type)
        => type.IsArray ? StableTypeIdentity(type.GetElementType()!) + "[" + new string(',', type.GetArrayRank() - 1) + "]"
            : type.IsGenericType ? type.GetGenericTypeDefinition().FullName + "[" + string.Join(";", type.GetGenericArguments().Select(StableTypeIdentity)) + "]," + type.Assembly.GetName().Name
            : type.FullName + "," + type.Assembly.GetName().Name;

    private byte[] SerializeCore(IObjectEnvelope<TContract> obj, bool canonical,
        CaptureScalars? capture = null, object?[]? values = null)
    {
        if (obj is null)
        {
            throw new ArgumentNullException(nameof(obj));
        }

        using var buffer = new PooledByteBufferWriter();
        WriteEnvelope(buffer, obj, canonical, capture, values);
        return buffer.WrittenSpan.ToArray();
    }

    private void WriteEnvelope(PooledByteBufferWriter buffer, IObjectEnvelope<TContract> obj,
        bool canonical, CaptureScalars? capture = null, object?[]? values = null)
    {
        ValidateExtensionMetadataForWrite(obj.ExtensionMetadata);

        // Write magic + simple header (version, cacheKey, typeName, cache flag, encrypted fields,
        // extension metadata) + typed object payload.
        "IDB6"u8.CopyTo(buffer.GetSpan(4));
        buffer.Advance(4);
        ArgumentOutOfRangeException.ThrowIfNegative(obj.RevisionTimestampUtcMicroseconds);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buffer.GetSpan(8), obj.RevisionTimestampUtcMicroseconds);
        buffer.Advance(8);
        var writer = new BufferWriterWriteBuffer(buffer);
        var version = obj.VersionTag ?? string.Empty;
        var cacheKey = obj.EnvelopeCacheKey ?? string.Empty;
        var instance = obj.ObjectInstance ?? throw new InvalidOperationException("Envelope does not contain an object instance.");
        var runtimeType = instance.GetType();
        ValidateRuntimeTypeForWrite(runtimeType);
        var typeInfo = TypeSerializationCache.GetOrAdd(runtimeType, CreateTypeSerializationInfo);
        obj.ImplementationTypeName = typeInfo.TypeName;

        writer.WriteString(version);
        writer.WriteString(cacheKey);
        writer.WriteString(canonical ? StableTypeIdentity(runtimeType) : typeInfo.TypeName);
        writer.WriteBoolean(obj.CacheObjectInstance);
        // Preserve the exact IDB6 representation without constructing a mutable
        // dictionary just to encode an empty map on a built-in envelope.
        if (obj is IEncryptedFieldPresence { HasEncryptedFieldValues: false }) writer.WriteMapHeader(0);
        else MessagePackSerializer.Serialize(ref writer, StorageFieldMap.ForWire(obj.EncryptedFields), EnvelopeFormat.Objects);
        if (obj.ExtensionMetadata is { } metadata) writer.WriteBinary(metadata);
        else writer.WriteNil();
        if (capture is null) typeInfo.SerializeBuffer(ref writer, instance, EnvelopeFormat.Objects);
        else capture(ref writer, instance, values!);
        writer.Flush();
    }

    public IObjectEnvelope<TContract> Deserialize(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return DeserializeCore(data);
    }

    /// <summary>
    /// Deserializes borrowed input by first obtaining owned backing storage. MessagePack attribute
    /// formatters can retain input slices, so this serializer does not opt into pooled file reads.
    /// </summary>
    public IObjectEnvelope<TContract> DeserializeMemory(ReadOnlyMemory<byte> data)
        => DeserializeCore(data.ToArray());

    IObjectEnvelope<TContract> IKeyAwareEnvelopeDecoder<TContract>.Deserialize(byte[] data, string expectedKey)
        => DeserializeCore(data, expectedKey);

    // Key rotation edits only the field map. Preserve entity and extension bytes exactly.
    private byte[] ReplaceEncryptedFields(byte[] data, IDictionary<string, EncryptedFieldValue> fields, bool replace)
    {
        ReadRevisionHeader(data);
        var reader = new ReadOnlySpanReadBuffer(data.AsSpan(HeaderBytes));
        reader.Skip(); // version
        reader.Skip(); // key
        reader.Skip(); // implementation
        reader.ReadBoolean();
        int start = checked(HeaderBytes + (int)reader.BytesConsumed);
        reader.Skip();
        int end = checked(HeaderBytes + (int)reader.BytesConsumed);
        var encoded = MessagePackSerializer.Serialize(StorageFieldMap.ForWire(fields), EnvelopeFormat.Objects);
        if (!replace)
        {
            if (!data.AsSpan(start, end - start).SequenceEqual(encoded))
                throw new InvalidDataException("Field metadata does not round-trip with the enrolled contract.");
            return data;
        }
        int length = checked(data.Length - (end - start) + encoded.Length);
        if (length > MaximumPayloadBytes) throw new InvalidDataException("Converted envelope exceeds the configured limit.");
        var converted = new byte[length];
        data.AsSpan(0, start).CopyTo(converted);
        encoded.CopyTo(converted, start);
        data.AsSpan(end).CopyTo(converted.AsSpan(start + encoded.Length));
        return converted;
    }

    IObjectEnvelope<TContract> IFieldCiphertextEditor<TContract>.ReadComplete(byte[] data) => DeserializeComplete(data);
    byte[] IFieldCiphertextEditor<TContract>.Edit(byte[] data, IDictionary<string, EncryptedFieldValue> fields, bool replace)
        => ReplaceEncryptedFields(data, fields, replace);

    internal IObjectEnvelope<TContract> DeserializeComplete(byte[] data) => DeserializeCore(data, requireComplete: true);

    private IObjectEnvelope<TContract> DeserializeCore(ReadOnlyMemory<byte> data, string? expectedKey = null, bool requireComplete = false)
    {
        if (data.Length == 0)
        {
            throw new ArgumentException("Serialized payload cannot be empty.", nameof(data));
        }
        if (data.Length > _maximumPayloadBytes)
        {
            throw new InvalidDataException(
                $"Stored envelope exceeds the configured {_maximumPayloadBytes}-byte limit.");
        }

        var revision = ReadRevisionHeader(data);
        var reader = new ReadOnlySpanReadBuffer(data.Span[HeaderBytes..]);
        var version = ReadVersion(ref reader);
        var cacheKey = expectedKey is null ? reader.ReadString() : ReadKey(ref reader, expectedKey);
        var typeName = ReadTypeName(ref reader, out var type, out var typeInfo);
        var cacheObjectInstance = reader.ReadBoolean();
        Dictionary<string, EncryptedFieldValue>? encryptedFields = null;
        var readFields = !reader.IsEmptyMap();
        if (readFields)
            encryptedFields = MessagePackSerializer.Deserialize<ReadOnlySpanReadBuffer, Dictionary<string, EncryptedFieldValue>>(ref reader, EnvelopeFormat.Objects);
        else reader.ReadMapHeader();
        var extensionMetadata = reader.ReadMetadata();
        var instance = typeInfo.DeserializeBuffer(ref reader, EnvelopeFormat.Objects);
        if (requireComplete && reader.BytesRemaining != 0) throw new InvalidDataException("Unexpected trailing envelope data.");
        if (instance is not TContract contractInstance)
        {
            throw new InvalidOperationException($"Serialized payload type '{type.FullName}' is not assignable to '{typeof(TContract).FullName}'.");
        }
        var envelope = new DecodedEnvelope<TContract>
        {
            VersionTag = version ?? string.Empty,
            RevisionTimestampUtcMicroseconds = revision,
            EnvelopeCacheKey = cacheKey ?? string.Empty,
            ImplementationTypeName = typeName,
            CacheObjectInstance = cacheObjectInstance,
            ExtensionMetadata = extensionMetadata,
            ObjectInstance = contractInstance,
            Location = default!
        };
        if (readFields) envelope.EncryptedFields = StorageFieldMap.FromWire(encryptedFields!, ownsDecodedBuffers: true);
        return envelope;
    }

    private static string? ReadKey(ref ReadOnlySpanReadBuffer reader, string expected)
    {
        if (!reader.TryReadStringSpan(out var bytes)) return reader.ReadString();
        return Ascii.Equals(bytes, expected) ? expected : Encoding.UTF8.GetString(bytes);
    }

    private string? ReadVersion(ref ReadOnlySpanReadBuffer reader)
    {
        if (!reader.TryReadStringSpan(out var utf8)) return reader.ReadString();
        var cached = Volatile.Read(ref _cachedReadVersion);
        if (cached is not null && utf8.SequenceEqual(cached.Utf8))
        {
            return cached.Value;
        }
        var value = Encoding.UTF8.GetString(utf8);
        if (cached is null && value is not null && utf8.Length <= 128)
            Interlocked.CompareExchange(ref _cachedReadVersion, new(Encoding.UTF8.GetBytes(value), value), null);
        return value;
    }

    private string? ReadTypeName(ref ReadOnlySpanReadBuffer reader, out Type runtimeType, out TypeSerializationInfo typeInfo)
    {
        if (!reader.TryReadStringSpan(out var utf8))
        {
            var name = reader.ReadString();
            runtimeType = ResolveAllowedRuntimeType(name);
            typeInfo = TypeSerializationCache.GetOrAdd(runtimeType, CreateTypeSerializationInfo);
            return name;
        }

        var cached = Volatile.Read(ref _cachedReadTypeName);
        if (cached is not null && utf8.SequenceEqual(cached.Utf8))
        {
            runtimeType = cached.RuntimeType;
            typeInfo = cached.TypeInfo;
            return cached.Value;
        }

        // Preserve MessagePack's normal decoding and validation on misses. Publish only owned
        // immutable data. Keep the first hint rather than allocating replacements when a
        // polymorphic stream alternates types; other names follow the normal decoding path.
        var value = Encoding.UTF8.GetString(utf8);
        // The allowlist is immutable and scoped to this serializer. Cache a resolved
        // type only after this exact UTF-8 header has passed its allowlist check.
        runtimeType = ResolveAllowedRuntimeType(value);
        typeInfo = TypeSerializationCache.GetOrAdd(runtimeType, CreateTypeSerializationInfo);
        if (cached is null && value is not null && utf8.Length <= MaximumCachedTypeNameBytes)
        {
            Interlocked.CompareExchange(ref _cachedReadTypeName,
                new CachedTypeName(Encoding.UTF8.GetBytes(value), value, runtimeType, typeInfo), null);
        }
        return value;
    }

    public ValueTask SerializeAsync(
        IObjectEnvelope<TContract> envalope,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        if (destination is null)
        {
            throw new ArgumentNullException(nameof(destination));
        }

        if (envalope is null)
        {
            throw new ArgumentNullException(nameof(envalope));
        }

        return new ValueTask(SerializeCoreAsync(envalope, destination, cancellationToken));
    }

    public ValueTask<IObjectEnvelope<TContract>> DeserializeAsync(
        Stream source,
        CancellationToken cancellationToken = default)
    {
        if (source is null)
        {
            throw new ArgumentNullException(nameof(source));
        }

        return DeserializeCoreAsync(source, cancellationToken);
    }

    private Type ResolveAllowedRuntimeType(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)
            || !_runtimeTypeAllowlist.TryResolve(typeName, out var runtimeType))
        {
            throw new InvalidDataException(
                $"Serialized payload type '{typeName}' is not enrolled for contract '{typeof(TContract).FullName}'.");
        }

        return runtimeType;
    }

    private static TypeSerializationInfo CreateTypeSerializationInfo(Type runtimeType)
    {
        var typeName = runtimeType.AssemblyQualifiedName ?? runtimeType.FullName ?? runtimeType.Name;
        var serializeBuffer = (SerializeTypedBufferDelegate)Delegate.CreateDelegate(
            typeof(SerializeTypedBufferDelegate),
            typeof(BinaryObjectSerializer<TContract>)
                .GetMethod(nameof(SerializeTypedBuffer), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(runtimeType));
        var deserializeBuffer = (DeserializeTypedBufferDelegate)Delegate.CreateDelegate(
            typeof(DeserializeTypedBufferDelegate),
            typeof(BinaryObjectSerializer<TContract>)
                .GetMethod(nameof(DeserializeTypedBuffer), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(runtimeType));
        return new TypeSerializationInfo(typeName, serializeBuffer, deserializeBuffer);
    }

    private static void SerializeTypedBuffer<TRuntime>(
        ref BufferWriterWriteBuffer writer, object instance, MessagePackSerializerOptions options)
        => MessagePackSerializer.Serialize(ref writer, (TRuntime)instance, options);

    private static object? DeserializeTypedBuffer<TRuntime>(
        ref ReadOnlySpanReadBuffer reader, MessagePackSerializerOptions options)
        => MessagePackSerializer.Deserialize<ReadOnlySpanReadBuffer, TRuntime>(ref reader, options);

    private async Task SerializeCoreAsync(
        IObjectEnvelope<TContract> envelope,
        Stream destination,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var buffer = new PooledByteBufferWriter();
        WriteEnvelope(buffer, envelope, canonical: false);
        await destination.WriteAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<IObjectEnvelope<TContract>> DeserializeCoreAsync(
        Stream source,
        CancellationToken cancellationToken)
    {
        // Admit the complete stored payload before parsing. This gives seekable and non-seekable
        // streams the same bounded allocation and detects a source that grows after reporting its
        // length before MessagePack can materialize any values.
        var payload = await BoundedPayloadStream
            .ReadStreamAsync(source, _maximumPayloadBytes, cancellationToken)
            .ConfigureAwait(false);
        return DeserializeCore(payload);
    }

    private static void ValidateExtensionMetadataForWrite(byte[]? extensionMetadata)
    {
        if (extensionMetadata?.Length > EnvelopeExtensionMetadataLimits.MaximumByteLength)
        {
            throw new InvalidOperationException(
                $"Envelope extension metadata cannot exceed {EnvelopeExtensionMetadataLimits.MaximumByteLength} bytes.");
        }
    }

    private void ValidateRuntimeTypeForWrite(Type type)
    {
        if (!_runtimeTypeAllowlist.Contains(type))
        {
            throw new InvalidOperationException(
                $"Runtime type '{type.FullName}' is not enrolled for stored contract '{typeof(TContract).FullName}'.");
        }
    }

    public long ReadRevision(ReadOnlyMemory<byte> payload) => ReadRevisionHeader(payload);

    // The File migrator has already authenticated and unwrapped the stored payload.
    // Inspect the built-in binary header without constructing a second serializer.
    internal static long ReadRevisionHeader(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length < 4) throw new InvalidDataException("Truncated envelope header.");
        if (!payload.Span.StartsWith("IDB6"u8)) throw new InvalidDataException("Unsupported envelope format. Expected IDB6.");
        if (payload.Length < HeaderBytes) throw new InvalidDataException("Truncated revision header.");
        var revision = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(payload.Span[4..]);
        if (revision < 0) throw new InvalidDataException("Invalid negative revision.");
        return revision;
    }

    public async ValueTask<long> ReadRevisionAsync(Stream source, CancellationToken cancellationToken = default)
    {
        var header = new byte[HeaderBytes];
        await source.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        return ReadRevision(header);
    }
}
