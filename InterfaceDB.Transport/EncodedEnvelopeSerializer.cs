// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Networking.Tcp;

/// <summary>
/// Reuses InterfaceDB's canonical envelope serializer at the trusted endpoint. Callers prepare the
/// envelope lifecycle/revision and explicitly supply its stable authenticated encryption context.
/// The opaque transport uses this on the client. A record projection uses it on the storage host.
/// </summary>
public sealed class EncodedEnvelopeSerializer<TContract>(IObjectSerializer<TContract> serializer, int maximumPayloadBytes = int.MaxValue)
    where TContract : class, IStoredContract<TContract>
{
    private readonly IObjectSerializer<TContract> _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
    private readonly int _maximumPayloadBytes = maximumPayloadBytes > 0 ? maximumPayloadBytes
        : throw new ArgumentOutOfRangeException(nameof(maximumPayloadBytes));

    internal IScalarEnvelopeReader? MetadataReader { get; init; }

    internal bool TryValidateMetadata(string physicalKey, byte[] payload, string version, out long revision)
    {
        revision = 0;
        if (MetadataReader is null) return false;
        ArgumentException.ThrowIfNullOrWhiteSpace(physicalKey);
        ValidatePayload(payload);
        return MetadataReader.TryRead(payload, physicalKey, version, out revision, out _);
    }

    internal void ValidatePayload(byte[] payload)
    {
        if (payload is null || payload.Length > _maximumPayloadBytes)
            throw new InvalidDataException("The serialized envelope exceeds the repository or negotiated payload limit.");
    }

    public byte[] Serialize(string physicalKey, IObjectEnvelope<TContract> envelope, ReadOnlySpan<byte> associatedData)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(physicalKey);
        ArgumentNullException.ThrowIfNull(envelope);
        if (!string.Equals(physicalKey, envelope.EnvelopeCacheKey, StringComparison.Ordinal))
            throw new ArgumentException("Envelope identity must match the physical storage key.", nameof(envelope));
        var payload = ContextualObjectSerialization.Serialize(_serializer, envelope, associatedData);
        ValidatePayload(payload);
        return payload;
    }

    public IObjectEnvelope<TContract> Deserialize(string physicalKey, byte[] payload, ReadOnlySpan<byte> associatedData)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(physicalKey);
        ArgumentNullException.ThrowIfNull(payload);
        ValidatePayload(payload);
        // A plain decoder can compare the serialized key in place and reuse the
        // physical key. Contextual and rotation-aware serializers keep their full path.
        var envelope = _serializer is IKeyAwareEnvelopeDecoder<TContract> keyed
            && _serializer is not IRotationAwareObjectSerializer<TContract>
                ? keyed.Deserialize(payload, physicalKey)
                : ContextualObjectSerialization.Deserialize(_serializer, payload, associatedData);
        if (!string.Equals(physicalKey, envelope.EnvelopeCacheKey, StringComparison.Ordinal))
            throw new InvalidDataException("The stored envelope identity does not match the requested key.");
        return envelope;
    }
}
