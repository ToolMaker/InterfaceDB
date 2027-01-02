// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text;
using InterfaceDB.Contracts;
using global::ProtoBuf;
using global::ProtoBuf.Meta;

namespace InterfaceDB.Serialization.Protobuf;

/// <summary>Protobuf envelope with an explicitly mapped entity payload.
/// Configure the model completely before construction, which compiles and freezes it.</summary>
public sealed partial class ProtobufObjectSerializer<TContract> : IBoundedRevisionObjectSerializer<TContract>,
    IParallelEnvelopeDecoder, IKeyAwareEnvelopeDecoder<TContract>, IStableIndexValueDecoder, IStorageFieldTableSerializer
    where TContract : class, IStoredContract<TContract>
{
    public const string EnvelopeFormat = "InterfaceDB.Protobuf.Envelope.v1";
    // Both schema models are compiled and frozen before publication. Calls have independent readers.
    bool IParallelEnvelopeDecoder.SupportsParallelReads => true;

    /// <summary>Opt in only when the same frozen mapping, callbacks and indexed
    /// getters produce the same plain scalar values on every reader and host.
    /// Disabled by default, including for existing custom Protobuf mappings.</summary>
    public bool SupportsRetainedIndexValues { get; init; }

    private static readonly RuntimeTypeModel EnvelopeModel = CreateEnvelopeModel();
    private readonly RuntimeTypeModel _model;
    private readonly EnvelopeReader _reader = new();
    private readonly bool _useRuntimeType;
    private readonly Dictionary<string, Type> _types;
    private readonly Dictionary<Type, string> _ids;
    private readonly int _maximumBytes;
    public int MaximumPayloadBytes => _maximumBytes;

    public ProtobufObjectSerializer(RuntimeTypeModel model, IReadOnlyDictionary<string, Type> types,
        int maximumPayloadBytes = 4 * 1024 * 1024, int maximumDepth = 64)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(types);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPayloadBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumDepth);
        if (types.Count == 0) throw new ArgumentException("Enroll at least one concrete contract type.", nameof(types));
        _types = new(StringComparer.Ordinal);
        _ids = new();
        foreach (var (id, type) in types)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            if (type is null || !type.IsClass || type.IsAbstract || type.ContainsGenericParameters || !typeof(TContract).IsAssignableFrom(type))
                throw new ArgumentException("Each registered type must be a concrete implementation of the stored contract.", nameof(types));
            if (!model.IsDefined(type)) throw new ArgumentException($"Configure Protobuf fields for {type.FullName} before registering it.", nameof(model));
            _types.Add(id, type);
            if (!_ids.TryAdd(type, id)) throw new ArgumentException("A runtime type may have only one persistent type ID.", nameof(types));
        }
        model.AutoAddMissingTypes = false;
        // Persist CLR DateTime.Kind alongside ticks in protobuf-net's date representation.
        model.IncludeDateTimeKind = true;
        model.MaxDepth = maximumDepth;
        model.CompileInPlace();
        model.Freeze();
        _model = model;
        _useRuntimeType = typeof(TContract).IsInterface && !model.IsDefined(typeof(TContract));
        _maximumBytes = maximumPayloadBytes;
    }

    private static RuntimeTypeModel CreateEnvelopeModel()
    {
        var model = RuntimeTypeModel.Create();
        model.MaxDepth = 8;
        model.Add(typeof(EnvelopeMessage), true);
        model.Add(typeof(EncryptedFieldMessage), true);
        model.CompileInPlace();
        model.Freeze();
        return model;
    }

    public byte[] Serialize(IObjectEnvelope<TContract> envelope)
    {
        using var buffer = new BoundedBuffer(_maximumBytes);
        SerializeInto(envelope, buffer);
        return buffer.Written.ToArray();
    }

    private void SerializeInto(IObjectEnvelope<TContract> envelope, BoundedBuffer output)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var instance = envelope.ObjectInstance ?? throw new InvalidOperationException("The envelope has no entity.");
        if (!_ids.TryGetValue(instance.GetType(), out var id)) throw new InvalidOperationException("The runtime type is not enrolled for this serializer.");
        using var payload = new BoundedBuffer(_maximumBytes);
        // Bypass repeated schema lookup for an unenrolled interface. An explicitly mapped
        // interface can carry its own inheritance tags and must retain the declared-type path.
        if (_useRuntimeType) _model.Serialize(payload, (object)instance);
        else _model.Serialize(payload, instance);
        var message = new EnvelopeMessage
        {
            FormatVersion = 1, Key = envelope.EnvelopeCacheKey, ContractVersion = envelope.VersionTag,
            Revision = envelope.RevisionTimestampUtcMicroseconds, TypeId = id,
            CacheObject = envelope.CacheObjectInstance, Payload = payload.Written,
            HasExtensionMetadata = envelope.ExtensionMetadata is not null,
            ExtensionMetadata = envelope.ExtensionMetadata ?? []
        };
        var table = StorageFieldMap.ForWire(envelope.EncryptedFields);
        IEnumerable<KeyValuePair<string, EncryptedFieldValue>> fields = table;
        if (table.Count > EnvelopeReader.MaximumEncryptedFields)
            throw new InvalidDataException("Too many encrypted fields.");
        if (table.Count > 1) fields = fields.OrderBy(x => x.Key, StringComparer.Ordinal);
        foreach (var (name, field) in fields)
            (message.EncryptedFields ??= []).Add(new() { Name = name, ProfileName = field.ProfileName,
                PropertyTypeName = field.PropertyTypeName, Ciphertext = field.Ciphertext });
        Validate(message, writing: true);
        EnvelopeModel.Serialize(output, message);
        envelope.ImplementationTypeName = instance.GetType().AssemblyQualifiedName;
    }

    public IObjectEnvelope<TContract> Deserialize(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return DeserializeCore(data);
    }

    IObjectEnvelope<TContract> IKeyAwareEnvelopeDecoder<TContract>.Deserialize(byte[] data, string expectedKey)
        => DeserializeCore(data, expectedKey);

    private IObjectEnvelope<TContract> DeserializeCore(ReadOnlyMemory<byte> data, string? expectedKey = null)
    {
        var message = ReadMessage(data, out var type, expectedKey: expectedKey);
        TContract instance;
        try
        {
            instance = _model.Deserialize(type, message.Payload) as TContract
                ?? throw new InvalidDataException("The Protobuf entity has an invalid type.");
        }
        catch (ProtoException error) { throw new InvalidDataException("Malformed Protobuf entity.", error); }
        catch (InvalidOperationException error) { throw new InvalidDataException("Invalid Protobuf entity data.", error); }
        catch (EndOfStreamException error) { throw new InvalidDataException("Truncated Protobuf entity.", error); }
        if (instance.GetType() != type) throw new InvalidDataException("The Protobuf entity type differs from its registered ID.");
        var envelope = new DecodedEnvelope<TContract>
        {
            EnvelopeCacheKey = message.Key, VersionTag = message.ContractVersion,
            RevisionTimestampUtcMicroseconds = message.Revision, ObjectInstance = instance,
            ImplementationTypeName = type.AssemblyQualifiedName, CacheObjectInstance = message.CacheObject,
            ExtensionMetadata = message.HasExtensionMetadata ? message.ExtensionMetadata : null
        };
        if (message.EncryptedFields is { } fields)
        {
            foreach (var field in fields)
                envelope.EncryptedFields.Add(field.Name, new EncryptedFieldValue
                {
                    ProfileName = field.ProfileName, PropertyTypeName = field.PropertyTypeName, Ciphertext = field.Ciphertext
                });
            envelope.EncryptedFields = StorageFieldMap.FromWire(envelope.EncryptedFields, ownsDecodedBuffers: true);
        }
        return envelope;
    }

    private EnvelopeMessage ReadMessage(ReadOnlyMemory<byte> data, out Type type, bool revisionOnly = false, string? expectedKey = null)
    {
        if (data.IsEmpty || data.Length > _maximumBytes) throw new InvalidDataException("Invalid Protobuf envelope size.");
        try
        {
            var message = _reader.Read(data, EnvelopeModel, revisionOnly, expectedKey);
            type = Validate(message, revisionOnly: revisionOnly);
            return message;
        }
        catch (Exception error) when (error is ProtoException or OverflowException or ArgumentException or FormatException)
        { throw new InvalidDataException("Malformed Protobuf envelope.", error); }
        catch (InvalidOperationException error) { throw new InvalidDataException("Invalid Protobuf envelope data.", error); }
        catch (EndOfStreamException error) { throw new InvalidDataException("Truncated Protobuf envelope.", error); }
    }

    private Type Validate(in EnvelopeMessage message, bool writing = false, bool revisionOnly = false)
    {
        static bool Oversize(string? text) => text is not null && Encoding.UTF8.GetByteCount(text) > EnvelopeReader.MaximumTextBytes;
        // EnvelopeReader checks byte limits before decoding every string, including duplicate fields.
        if (writing && (Oversize(message.Key) || Oversize(message.ContractVersion) || Oversize(message.TypeId)))
            throw new InvalidDataException("Protobuf metadata string exceeds its limit.");
        if (message.FormatVersion != 1 || message.Revision < 0 || (writing && string.IsNullOrEmpty(message.Key))
            || string.IsNullOrEmpty(message.ContractVersion) || !_types.TryGetValue(message.TypeId, out var type))
            throw new InvalidDataException("Unsupported Protobuf envelope version, identity, revision or type ID.");
        if (message.ExtensionMetadata.Length > EnvelopeExtensionMetadataLimits.MaximumByteLength
            || (!message.HasExtensionMetadata && message.ExtensionMetadata.Length != 0))
            throw new InvalidDataException("Invalid envelope extension metadata.");
        if (message.EncryptedFields is not { Count: > 0 }) return type;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in message.EncryptedFields)
            if (string.IsNullOrEmpty(field.Name) || !names.Add(field.Name)
                || (writing && (Oversize(field.Name) || Oversize(field.ProfileName) || Oversize(field.PropertyTypeName)))
                || (!revisionOnly && field.Ciphertext is not { Length: > 0 }))
                throw new InvalidDataException("Invalid or duplicate encrypted field.");
        return type;
    }

    public long ReadRevision(ReadOnlyMemory<byte> payload) => ReadMessage(payload, out _, revisionOnly: true).Revision;

    public async ValueTask SerializeAsync(IObjectEnvelope<TContract> envelope, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        cancellationToken.ThrowIfCancellationRequested();
        using var buffer = new BoundedBuffer(_maximumBytes);
        SerializeInto(envelope, buffer);
        await destination.WriteAsync(buffer.Written, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask ReadBoundedAsync(Stream source, BoundedBuffer buffer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        await source.CopyToAsync(buffer, Math.Min(8192, _maximumBytes), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IObjectEnvelope<TContract>> DeserializeAsync(Stream source, CancellationToken cancellationToken = default)
    {
        using var buffer = new BoundedBuffer(_maximumBytes);
        await ReadBoundedAsync(source, buffer, cancellationToken).ConfigureAwait(false);
        return DeserializeCore(buffer.Written);
    }

    public async ValueTask<long> ReadRevisionAsync(Stream source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        if (source.GetType() == typeof(MemoryStream) && source is MemoryStream memory
            && memory.TryGetBuffer(out var segment) && memory.Position <= memory.Length)
        {
            var bytes = segment.AsMemory((int)memory.Position);
            memory.Position = memory.Length;
            return ReadRevision(bytes);
        }
        using var buffer = new BoundedBuffer(_maximumBytes);
        await ReadBoundedAsync(source, buffer, cancellationToken).ConfigureAwait(false);
        return ReadRevision(buffer.Written);
    }
}
