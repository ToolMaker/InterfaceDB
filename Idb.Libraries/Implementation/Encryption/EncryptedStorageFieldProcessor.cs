// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Serialization;

namespace InterfaceDB.Security.Encryption;

internal sealed class EncryptedStorageFieldProcessor<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private static readonly IReadOnlyList<EncryptedFieldDefinition> Definitions = DiscoverDefinitions(typeof(TContract));
    private static readonly IReadOnlyDictionary<string, EncryptedFieldDefinition> DefinitionsByName = Definitions.ToDictionary(
        static definition => definition.Name, StringComparer.Ordinal);
    private static readonly ConditionalWeakTable<Type, Lazy<PropertyInfo[]>> RuntimeProperties = new();
    private readonly IContextualEncryptor? _fieldEncryptor;
    private readonly IFieldValueCodec _fieldValues;
    private readonly Func<string, byte[]> _contextFactory;
    private readonly StringFieldCodec? _strings;
    private static readonly bool NeedsEncryption = Definitions.Any(d => d.Encrypted);
    internal static readonly bool HasRawStrings = Definitions.Any(d => !d.Encrypted);

    public EncryptedStorageFieldProcessor(IEncryptor encryptor, Func<string, byte[]>? contextFactory,
        IFieldValueCodec? fieldValues = null, StorageCompressionOptions? compression = null)
    {
        ArgumentNullException.ThrowIfNull(encryptor);
        _fieldEncryptor = encryptor as IContextualEncryptor;
        _fieldValues = fieldValues ?? SerializerRegistration.DefaultFieldValues;
        if (NeedsEncryption && _fieldEncryptor is null)
            throw new InvalidOperationException("Context-bound fields require an IContextualEncryptor.");
        if (NeedsEncryption && contextFactory is null)
            throw new ArgumentException("Encrypted fields require a trusted repository context factory.", nameof(contextFactory));
        _contextFactory = contextFactory ?? (_ => []);
        if (RequiresEncryption && encryptor is { IsPassthrough: true })
            throw new InvalidOperationException(
                $"Contract '{typeof(TContract).FullName}' declares encrypted storage requirements but no encryption provider is configured.");
        if (Definitions.Any(d => d.Compressed)) _strings = new(compression);
    }

    internal static bool DeclaresFields => Definitions.Count != 0;
    public static bool RequiresEncryption { get; } = HasEncryptedStorageAttribute(typeof(TContract)) || NeedsEncryption;
    internal static IReadOnlyList<EncryptedFieldDefinition> DeclaredFields => Definitions;
    internal static IReadOnlyDictionary<string, EncryptedFieldDefinition> FieldsByName => DefinitionsByName;

    public TContract PrepareForStorage(TContract entity, IObjectEnvelope<TContract> envelope)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(envelope);
        if (!DeclaresFields) return UnwrapProxy(entity);
        var source = UnwrapProxy(entity);
        var proxy = entity as EncryptedStorageDispatchProxy<TContract>;
        var properties = ResolveRuntimeProperties(source.GetType());
        var context = NeedsEncryption ? _contextFactory(envelope.EnvelopeCacheKey) : [];
        if (HasRawStrings) envelope.EncryptedFields = new StorageFieldMap(envelope.EncryptedFields);
        for (var i = 0; i < Definitions.Count; i++)
        {
            var definition = Definitions[i];
            var property = properties[i];
            if (proxy is not null && proxy.TryReuse(this, definition, context, envelope, out var original))
                Install(envelope, definition, original, context);
            else
            {
                var value = proxy is null ? property.GetValue(source) : proxy.Read(definition);
                var encoded = Encode(definition, value, context);
                if (definition.PropertyType == typeof(string))
                    SearchWriteCapture<TContract>.Encoded(definition.Name, (string?)value, encoded.Bytes);
                Install(envelope, definition, encoded, context, owned: true);
            }
            property.SetValue(source, GetDefault(definition.PropertyType));
        }
        return source;
    }

    internal EncodedField Encode(EncryptedFieldDefinition definition, object? value, byte[] context)
    {
        var plain = _fieldValues.Encode(definition.PropertyType, value);
        try
        {
            var bytes = definition.Compressed ? _strings!.Pack(plain) : plain;
            if (!definition.Encrypted) return new(bytes, null);
            try
            {
                var field = StorageFieldEncryption.Encrypt(_fieldEncryptor!, bytes,
                    StorageFieldEncryption.Context(context, definition.Name), definition.ProfileName, definition.TypeName);
                return new(field.CaptureCiphertext(), field);
            }
            finally
            {
                if (definition.Compressed) System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
            }
        }
        finally
        {
            if (definition.Encrypted && definition.PropertyType == typeof(string))
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain);
        }
    }

    internal object? Decode(EncryptedFieldDefinition definition, EncodedField field, byte[] context)
    {
        var plain = definition.Encrypted
            ? StorageFieldEncryption.Decrypt(_fieldEncryptor!, field.Bytes, StorageFieldEncryption.Context(context, definition.Name))
            : field.Bytes;
        ReadOnlyMemory<byte> encoded = plain;
        try
        {
            if (definition.Compressed) encoded = _strings!.Unpack(plain);
            return _fieldValues.Decode(definition.PropertyType, encoded);
        }
        finally
        {
            if (definition.Encrypted && definition.PropertyType == typeof(string))
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain);
                if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(encoded, out var array)
                    && !ReferenceEquals(array.Array, plain))
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(array.AsSpan());
            }
        }
    }

    internal bool MayReuse(EncryptedFieldDefinition definition, EncodedField field, byte[] context)
        => !definition.Encrypted || _fieldEncryptor is IFieldCiphertextReuse policy &&
           policy.UsesCurrentFieldKey(field.Bytes, StorageFieldEncryption.Context(context, definition.Name));

    internal static void Install(IObjectEnvelope<TContract> envelope, EncryptedFieldDefinition definition,
        EncodedField field, byte[] context, bool owned = false)
    {
        if (field.Protected is { } encrypted)
            envelope.EncryptedFields[definition.Name] = owned ? encrypted :
                StorageFieldEncryption.Copy(encrypted, StorageFieldEncryption.Context(context, definition.Name));
        else ((IStorageStringFrames)envelope.EncryptedFields).Strings[definition.Name] = field.Bytes;
    }

    public TContract WrapForRead(TContract entity, IObjectEnvelope<TContract> envelope)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(envelope);
        if (!DeclaresFields) return entity;
        var frames = new EncodedField[Definitions.Count];
        foreach (var definition in Definitions)
        {
            if (!definition.Encrypted)
            {
                if (envelope.EncryptedFields is not IStorageStringFrames map || !map.Strings.TryGetValue(definition.Name, out var frame))
                    throw new InvalidDataException("A declared compressed field is missing its stored value.");
                frames[definition.Slot] = new(frame, null);
                continue;
            }
            if (!envelope.EncryptedFields.TryGetValue(definition.Name, out var field) || field is not { CiphertextLength: > 0 }
                || definition.Compressed != (field.PropertyTypeName == StorageFieldMap.ProtectedString))
                throw new System.Security.Cryptography.CryptographicException("A declared encrypted field is missing or incompatible.");
            // Retain a private header and an unexposed buffer. A caller can edit
            // the public envelope without modifying the captured field.
            var owned = StorageFieldEncryption.Copy(field);
            frames[definition.Slot] = new(owned.CaptureCiphertext(), owned);
        }
        return EncryptedStorageDispatchProxy<TContract>.Create(UnwrapProxy(entity), envelope, this,
            frames, NeedsEncryption ? _contextFactory(envelope.EnvelopeCacheKey) : []);
    }

    internal void BindFields(IObjectEnvelope<TContract> envelope)
    {
        if (!NeedsEncryption) return;
        var context = _contextFactory(envelope.EnvelopeCacheKey);
        foreach (var definition in Definitions)
            if (definition.Encrypted && envelope.EncryptedFields.TryGetValue(definition.Name, out var value))
                envelope.EncryptedFields[definition.Name] = StorageFieldEncryption.Bind(_fieldEncryptor!, value,
                    StorageFieldEncryption.Context(context, definition.Name));
    }

    private static TContract UnwrapProxy(TContract entity)
        => entity is EncryptedStorageDispatchProxy<TContract> proxy
            ? proxy.Inner
            : entity;

    private static readonly Func<object, object> Clone = typeof(object)
        .GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<Func<object, object>>();

    private static TContract CloneUnbound(TContract entity)
    {
        var copy = (TContract)Clone(UnwrapProxy(entity));
        StoredContractChangeTracking.ClearClonedBinding(copy);
        return copy;
    }

    internal static TContract Stage(TContract entity, IObjectEnvelope<TContract> envelope)
    {
        var copy = CloneUnbound(entity);
        return entity is EncryptedStorageDispatchProxy<TContract> proxy ? proxy.Stage(copy, envelope) : copy;
    }

    internal static TContract CloneForStorage(TContract entity)
    {
        var copy = CloneUnbound(entity);
        if (entity is EncryptedStorageDispatchProxy<TContract>)
        {
            var properties = ResolveRuntimeProperties(copy.GetType());
            for (var index = 0; index < Definitions.Count; index++)
                properties[index].SetValue(copy, Definitions[index].Property.GetValue(entity));
        }
        return copy;
    }

    private static object? GetDefault(Type type)
        => type.IsValueType ? Activator.CreateInstance(type) : null;

    private static PropertyInfo[] ResolveRuntimeProperties(Type runtimeType)
        => RuntimeProperties.GetValue(runtimeType, static type => new(() =>
        {
            var properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(static property => property.GetMethod is not null)
                .GroupBy(static property => property.Name, StringComparer.Ordinal)
                .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
            return Definitions.Select(definition => properties.GetValueOrDefault(definition.Name) ?? definition.Property).ToArray();
        })).Value;

    private static bool HasEncryptedStorageAttribute(Type type)
        => GetContractTypes(type)
            .Any(static contractType => contractType.IsDefined(typeof(EncryptedStorageAttribute), inherit: false));

    private static IReadOnlyList<EncryptedFieldDefinition> DiscoverDefinitions(Type type)
    {
        var definitions = new List<EncryptedFieldDefinition>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var contractType in GetContractTypes(type))
        {
            foreach (var property in contractType.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (!seen.Add(property.Name))
                {
                    continue;
                }

                var attribute = property.GetCustomAttribute<EncryptedStorageFieldAttribute>(inherit: true);
                var compressed = property.IsDefined(typeof(CompressedStorageFieldAttribute), inherit: true);
                if (compressed && property.PropertyType != typeof(string))
                    throw new InvalidOperationException("Compressed storage is supported only on string properties.");
                if (attribute is null && !compressed)
                {
                    continue;
                }

                if (property.GetMethod is null || property.SetMethod is null)
                {
                    throw new InvalidOperationException(
                        $"Stored field '{contractType.FullName}.{property.Name}' must have public get and set accessors.");
                }

                definitions.Add(new EncryptedFieldDefinition(
                    definitions.Count, property.Name,
                    property,
                    property.PropertyType,
                    compressed && attribute is not null ? StorageFieldMap.ProtectedString :
                        property.PropertyType.AssemblyQualifiedName ?? property.PropertyType.FullName ?? property.PropertyType.Name,
                    attribute?.ProfileName ?? "", attribute is not null, compressed,
                    property.PropertyType == typeof(string) && (attribute is null || attribute.CacheDecryptedString)));
            }
        }

        return definitions;
    }

    private static IEnumerable<Type> GetContractTypes(Type type)
    {
        if (type.IsInterface)
        {
            yield return type;
        }

        foreach (var contractType in type.GetInterfaces())
        {
            yield return contractType;
        }

        if (!type.IsInterface)
        {
            yield return type;
        }
    }
}

internal sealed record EncryptedFieldDefinition(
    int Slot,
    string Name,
    PropertyInfo Property,
    Type PropertyType,
    string TypeName,
    string ProfileName,
    bool Encrypted,
    bool Compressed,
    bool CacheString);

internal readonly record struct EncodedField(byte[] Bytes, EncryptedFieldValue? Protected);
