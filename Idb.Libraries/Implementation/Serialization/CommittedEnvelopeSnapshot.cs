// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Envelopes;

// Internal read-only comparison surface. No storage bytes cross the public
// snapshot boundary and owned write buffers are never borrowed from a read.
internal interface IEncodedSnapshot
{
    ReadOnlySpan<byte> Encoded { get; }
}

/// <summary>An owned encoded snapshot. Each materialization is isolated from storage and other consumers.</summary>
internal sealed class CommittedEnvelopeSnapshot<TContract> : ICommittedEnvelopeSnapshot<TContract>, IEncodedSnapshot where TContract : class, IStoredContract<TContract>
{
    // Lazily retain only property metadata. Preserve the first declaration
    // selected by the original contract traversal, including inherited members.
    private static class EncryptedProperties
    {
        internal static readonly IReadOnlyDictionary<string, System.Reflection.PropertyInfo> ByName =
            typeof(TContract).GetInterfaces().Append(typeof(TContract))
                .SelectMany(static type => type.GetProperties())
                .DistinctBy(static p => p.Name, StringComparer.Ordinal)
                .ToDictionary(static p => p.Name, StringComparer.Ordinal);
    }

    private readonly byte[] _payload;
    private readonly IObjectSerializer<TContract> _serializer;
    private readonly IEnvelopeLifecycle<TContract> _lifecycle;
    private readonly string _key;
    private readonly string? _location;
    private readonly byte[]? _associatedData;

    public CommittedEnvelopeSnapshot(byte[] payload, IObjectSerializer<TContract> serializer,
        IEnvelopeLifecycle<TContract> lifecycle, string key, string? location,
        byte[]? associatedData = null)
    {
        // Only trusted providers construct this type, transferring their newly owned read buffer.
        _payload = payload;
        _serializer = serializer;
        _lifecycle = lifecycle;
        _key = key;
        _location = location;
        _associatedData = associatedData;
    }

    public int ByteLength => _payload.Length;
    ReadOnlySpan<byte> IEncodedSnapshot.Encoded => _payload;

    public TContract Materialize(bool attachEnvelope = true)
    {
        // Formatters may retain input slices. Never lend the immutable event's backing bytes.
        var payload = _payload.ToArray();
        var envelope = ContextualObjectSerialization.DeserializeSnapshot(_serializer, payload, _associatedData, _key);
        envelope.EnvelopeCacheKey = _key;
        envelope.Location = _location;
        envelope.State = StorageObjectState.Active;
        var plain = envelope.ObjectInstance ?? throw new InvalidDataException("Snapshot has no entity.");
        var entity = _lifecycle.Unwrap(envelope);
        if (attachEnvelope)
        {
            StoredContractEnvelopeAccessor<TContract>.SetEnvelope(entity, envelope);
            envelope.ObjectInstance = entity;
            return entity;
        }

        // Field-encrypted reads may use a proxy that owns its envelope. For a deletion payload,
        // materialize the values accessible to this repository into the isolated plain instance.
        var names = envelope.EncryptedFields is IStorageStringFrames fields
            ? fields.Keys.Concat(fields.Strings.Keys) : envelope.EncryptedFields.Keys;
        foreach (var name in names)
        {
            if (!EncryptedProperties.ByName.TryGetValue(name, out var property))
                throw new NotSupportedException("Encrypted notification property is unavailable.");
            property.SetValue(plain, property.GetValue(entity));
        }
        StoredContractEnvelopeAccessor<TContract>.SetEnvelope(plain, null);
        return plain;
    }
}
