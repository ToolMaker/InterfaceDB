// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Serialization;
using InterfaceDB.Serialization.Binary;

namespace InterfaceDB.Repositories.Resilient;

internal static class ResilientEnvelopeMetadataCodec
{
    private const int MaximumMetadataLength = 32 * 1024;
    private static readonly byte[] Magic = InterfaceDB.Contracts.EnvelopeExtensionMetadataLimits.SynchronizationPrefix.ToArray();
    private const int FieldCount = 10;

    internal static ResilientEnvelopeMetadata Decode<T>(InterfaceDB.Contracts.IObjectEnvelope<T> envelope)
        where T : class, InterfaceDB.Contracts.IStoredContract<T>
    {
        var metadata = Decode(envelope.ExtensionMetadata);
        return envelope.RevisionTimestampUtcMicroseconds == 0
            ? metadata
            : metadata with { RevisionTimestampUtcMicroseconds = envelope.RevisionTimestampUtcMicroseconds };
    }

    internal static byte[] Encode(ResilientEnvelopeMetadata metadata)
    {
        Validate(metadata);
        // The synchronization schema is fixed independently of the entity format. Write the
        // prefix and values into one buffer, preserving the deployed numeric field order.
        using var buffer = new PooledByteBufferWriter(256);
        Magic.CopyTo(buffer.GetSpan(Magic.Length));
        buffer.Advance(Magic.Length);
        SerializerRegistration.Sequences.Write(buffer, new MetadataEncoder(metadata));
        if (buffer.WrittenCount > MaximumMetadataLength)
            throw new InvalidDataException("Resilient envelope metadata exceeds its size limit.");
        return buffer.WrittenSpan.ToArray();
    }

    internal static ResilientEnvelopeMetadata Decode(byte[]? extensionMetadata)
    {
        if (extensionMetadata is null || extensionMetadata.Length == 0)
        {
            return ResilientEnvelopeMetadata.Empty;
        }

        if (extensionMetadata.Length > MaximumMetadataLength)
        {
            throw new InvalidDataException("Resilient envelope metadata exceeds its size limit.");
        }

        if (extensionMetadata.Length <= Magic.Length
            || !extensionMetadata.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            throw new InvalidDataException("The envelope extension metadata is not a resilient-repository record.");
        }

        try
        {
            var metadata = SerializerRegistration.Sequences.Read<MetadataDecoder, ResilientEnvelopeMetadata>(
                extensionMetadata.AsMemory(Magic.Length), default);
            Validate(metadata);
            return metadata;
        }
        catch (Exception exception) when (SerializerRegistration.Sequences.IsMalformed(exception) || exception is
            EndOfStreamException or InvalidOperationException or OverflowException or ArgumentException or FormatException)
        {
            throw new InvalidDataException("The resilient envelope metadata is invalid.", exception);
        }
    }

    private readonly struct MetadataEncoder(ResilientEnvelopeMetadata metadata) : ISequenceEncoder
    {
        public void Encode<TWriter>(ref TWriter writer) where TWriter : ISequenceWriter, allows ref struct
        {
            writer.WriteArrayHeader(FieldCount);
            writer.Write(metadata.FormatVersion);
            writer.Write(metadata.RevisionTimestampUtcMicroseconds);
            writer.Write(metadata.IsTombstone);
            writer.WriteValue(metadata.PendingMutationId);
            writer.Write((byte)metadata.PendingMutationKind);
            writer.WriteValue(metadata.LastAppliedMutationId);
            writer.Write(metadata.BasePeerRevision);
            writer.Write(metadata.CacheScope);
            writer.Write(metadata.RemoteIdentity);
            writer.Write(metadata.RemoteStorageKey);
        }
    }

    private readonly struct MetadataDecoder : ISequenceDecoder<ResilientEnvelopeMetadata>
    {
        public ResilientEnvelopeMetadata Decode<TReader>(ref TReader reader) where TReader : ISequenceReader, allows ref struct
        {
            int count = reader.ReadArrayHeader();
            var metadata = new ResilientEnvelopeMetadata(
                count > 0 ? reader.ReadByte() : default,
                count > 1 ? reader.ReadInt64() : default,
                count > 2 && reader.ReadBoolean(),
                count > 3 ? reader.ReadValue<Guid>() : default,
                count > 4 ? (PendingMutationKind)reader.ReadByte() : default,
                count > 5 ? reader.ReadValue<Guid>() : default,
                count > 6 ? reader.ReadInt64() : default,
                count > 7 ? reader.ReadString() : null,
                count > 8 ? reader.ReadString() : null,
                count > 9 ? reader.ReadString() : null);
            for (int i = FieldCount; i < count; i++) reader.Skip();
            return metadata;
        }
    }

    private static void Validate(ResilientEnvelopeMetadata? metadata)
    {
        if (metadata is null)
        {
            throw new InvalidDataException("The resilient envelope metadata cannot be null.");
        }

        if (metadata.FormatVersion != ResilientEnvelopeMetadata.CurrentFormatVersion)
        {
            throw new InvalidDataException(
                $"Unsupported resilient envelope metadata version '{metadata.FormatVersion}'.");
        }

        if (metadata.BasePeerRevision < -1 || metadata.CacheScope?.Length > 256 || metadata.RemoteIdentity?.Length > 256 || metadata.RemoteStorageKey?.Length > 4096) throw new InvalidDataException("Invalid synchronization scope or base revision.");

        if (metadata.RevisionTimestampUtcMicroseconds != 0)
        {
            throw new InvalidDataException("Only the storage envelope can supply a record revision.");
        }

        if (!Enum.IsDefined(metadata.PendingMutationKind))
        {
            throw new InvalidDataException("The pending mutation kind is invalid.");
        }

        var hasPendingId = metadata.PendingMutationId != Guid.Empty;
        var hasPendingKind = metadata.PendingMutationKind != PendingMutationKind.None;
        if (hasPendingId != hasPendingKind)
        {
            throw new InvalidDataException("A pending mutation requires both an identifier and a kind.");
        }

        if (metadata.PendingMutationKind == PendingMutationKind.Delete && !metadata.IsTombstone)
        {
            throw new InvalidDataException("A pending delete must be represented by a tombstone.");
        }

        if (metadata.PendingMutationKind == PendingMutationKind.Upsert && metadata.IsTombstone)
        {
            throw new InvalidDataException("A pending upsert cannot be represented by a tombstone.");
        }
    }
}
