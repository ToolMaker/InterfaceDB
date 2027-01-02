// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Serialization;

namespace InterfaceDB.Security.Encryption;

// A verified private read may transfer its value to a logical repository.
// Keep field bytes and their original binding entirely inside the reader.
internal interface ILogicalFieldOwner<T> where T : class, IStoredContract<T>
{
    void AttachLogicalEnvelope(IObjectEnvelope<T> envelope);
}

internal class EncryptedStorageDispatchProxy<TContract> : DispatchProxy, IWrappedContractInstance<TContract>, IEncodedSearchFields, ILogicalFieldOwner<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private static readonly object CachedNull = new();
    private static readonly Dictionary<MethodInfo, EncryptedFieldDefinition> Accessors = BuildAccessors();

    // Include inherited accessors as well as redeclarations of the same logical field.
    private static Dictionary<MethodInfo, EncryptedFieldDefinition> BuildAccessors()
    {
        var fields = EncryptedStorageFieldProcessor<TContract>.FieldsByName;
        var accessors = new Dictionary<MethodInfo, EncryptedFieldDefinition>(fields.Count * 2);
        foreach (var type in typeof(TContract).GetInterfaces().Prepend(typeof(TContract)))
        foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (!fields.TryGetValue(property.Name, out var field)) continue;
            if (property.GetMethod is { } get) accessors[get] = field;
            if (property.SetMethod is { } set) accessors[set] = field;
        }
        return accessors;
    }

    private readonly IReadOnlyDictionary<string, EncryptedFieldDefinition> _definitions =
        EncryptedStorageFieldProcessor<TContract>.FieldsByName;
    private TContract _inner = null!;
    private IObjectEnvelope<TContract> _envelope = null!;
    private EncryptedStorageFieldProcessor<TContract> _processor = null!;
    private byte[] _recordContext = [];
    private string _key = "", _version = "";
    private long _revision;
    private EncodedField[] _fields = null!;
    private object?[]? _opened;
    private bool _logical;

    void ILogicalFieldOwner<TContract>.AttachLogicalEnvelope(IObjectEnvelope<TContract> envelope)
    {
        if (!ReferenceEquals(envelope.ObjectInstance, this))
            throw new InvalidOperationException("Only the owner of a private field view can replace its envelope.");
        _logical = true;
        _envelope = envelope;
        StoredContractEnvelopeAccessor<TContract>.SetEnvelope(_inner, envelope);
    }

    string? IEncodedSearchFields.Fingerprint(string property)
    {
        if (!_definitions.TryGetValue(property, out var field)) return null;
        lock (_fields) return SearchDocument.Digest(_fields[field.Slot].Bytes);
    }

    internal TContract Inner => _inner;

    TContract IWrappedContractInstance<TContract>.Implementation => Inner;

    TContract IWrappedContractInstance<TContract>.CreateImplementationCopy()
    {
        var copy = EncryptedStorageFieldProcessor<TContract>.CloneForStorage((TContract)(object)this);
        var envelope = EnvelopeWriteCoordinator<TContract>.CopyEnvelope(_envelope);
        envelope.ObjectInstance = copy;
        StoredContractEnvelopeAccessor<TContract>.SetEnvelope(copy, envelope);
        return copy;
    }

    internal static TContract Create(TContract inner, IObjectEnvelope<TContract> envelope,
        EncryptedStorageFieldProcessor<TContract> processor, EncodedField[] fields, byte[] context)
    {
        var proxy = DispatchProxy.Create<TContract, EncryptedStorageDispatchProxy<TContract>>();
        var owner = (EncryptedStorageDispatchProxy<TContract>)(object)proxy;
        owner._recordContext = context.ToArray();
        owner._inner = inner;
        owner._envelope = envelope;
        owner._processor = processor;
        owner._fields = fields;
        owner._key = envelope.EnvelopeCacheKey;
        owner._version = envelope.VersionTag;
        owner._revision = envelope.RevisionTimestampUtcMicroseconds;
        return proxy;
    }

    // Identity factories may inspect logical values. Give them a draft with
    // independent setters, but do not open every field just to stage the row.
    internal TContract Stage(TContract copy, IObjectEnvelope<TContract> envelope)
    {
        lock (_fields)
        {
            var draft = (EncryptedStorageDispatchProxy<TContract>)MemberwiseClone();
            draft._fields = (EncodedField[])_fields.Clone();
            draft._opened = null;
            draft._logical = false;
            draft._inner = copy;
            draft._envelope = envelope;
            return (TContract)(object)draft;
        }
    }

    internal bool TryReuse(EncryptedStorageFieldProcessor<TContract> processor, EncryptedFieldDefinition definition,
        byte[] context, IObjectEnvelope<TContract> target, out EncodedField encoded)
    {
        encoded = _fields[definition.Slot];
        return ReferenceEquals(_processor, processor) && target.EnvelopeCacheKey == _key &&
            target.RevisionTimestampUtcMicroseconds == _revision && target.VersionTag == _version &&
            context.AsSpan().SequenceEqual(_recordContext) && processor.MayReuse(definition, encoded, context);
    }

    internal object? Read(EncryptedFieldDefinition definition)
    {
        lock (_fields)
        {
            if (definition.CacheString && _opened?[definition.Slot] is { } value)
                return ReferenceEquals(value, CachedNull) ? null : value;
            var decoded = _processor.Decode(definition, _fields[definition.Slot], _recordContext);
            if (definition.CacheString) (_opened ??= new object?[_fields.Length])[definition.Slot] = decoded ?? CachedNull;
            return decoded;
        }
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        var method = targetMethod.Name;
        if (method == "get_Envelope" && targetMethod.ReturnType == typeof(IObjectEnvelope<TContract>))
            return _envelope;

        if (Accessors.TryGetValue(targetMethod, out var definition))
        {
            if (method[0] == 'g') return Read(definition);
            var value = args![0];
            var encoded = _processor.Encode(definition, value, _recordContext);
            lock (_fields)
            {
                if (!_logical) EncryptedStorageFieldProcessor<TContract>.Install(_envelope, definition, encoded, _recordContext);
                _fields[definition.Slot] = encoded;
                if (definition.CacheString) (_opened ??= new object?[_fields.Length])[definition.Slot] = value ?? CachedNull;
            }
            return null;
        }
        return targetMethod.Invoke(Inner, args);
    }
}
