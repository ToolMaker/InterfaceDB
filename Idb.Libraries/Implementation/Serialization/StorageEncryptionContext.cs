// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using InterfaceDB.Contracts;
using InterfaceDB.Serialization;

namespace InterfaceDB.Security.Encryption;

/// <summary>Builds a stable, non-secret repository context for authenticated storage encryption.</summary>
public static class StorageEncryptionContext
{
    private static readonly byte[] VersionPrefix = BuildLengthPrefixed("InterfaceDB.StorageEncryptionContext.v1");

    private static class ContractIdentityCache<TContract>
    {
        internal static readonly byte[] EncodedPrefix = BuildContractPrefix();

        private static byte[] BuildContractPrefix()
        {
            var asmName = typeof(TContract).Assembly.GetName().Name ?? string.Empty;
            var typeName = typeof(TContract).FullName ?? typeof(TContract).Name;
            var asmLen = Encoding.UTF8.GetByteCount(asmName);
            var typeLen = Encoding.UTF8.GetByteCount(typeName);
            var buffer = new byte[4 + asmLen + 4 + typeLen];
            int offset = WriteLengthPrefixed(buffer, asmName, asmLen);
            WriteLengthPrefixed(buffer.AsSpan(offset), typeName, typeLen);
            return buffer;
        }
    }

    private static byte[] BuildLengthPrefixed(string value)
    {
        var byteCount = Encoding.UTF8.GetByteCount(value);
        var buffer = new byte[4 + byteCount];
        WriteLengthPrefixed(buffer, value, byteCount);
        return buffer;
    }

    /// <summary>Domain-separated AAD for one declared field within a trusted physical-record context.</summary>
    public static byte[] CreateField(ReadOnlySpan<byte> recordContext, string fieldName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        return InterfaceDB.Security.Encryption.StorageFieldEncryption.Context(recordContext, fieldName);
    }

    public static byte[] Create<TContract>(
        IDbContractConfigDto<TContract> configuration,
        string provider,
        string physicalKey)
        where TContract : class, IStoredContract<TContract>
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(physicalKey);

        var contractPrefix = ContractIdentityCache<TContract>.EncodedPrefix;
        var diKey = configuration.EnvelopeDICacheKey ?? string.Empty;
        var contractName = configuration.ContractName ?? string.Empty;

        var providerLen = Encoding.UTF8.GetByteCount(provider);
        var diKeyLen = Encoding.UTF8.GetByteCount(diKey);
        var contractNameLen = Encoding.UTF8.GetByteCount(contractName);
        var keyLen = Encoding.UTF8.GetByteCount(physicalKey);

        var total = checked(VersionPrefix.Length + 4 + providerLen + contractPrefix.Length
            + 4 + diKeyLen + 4 + contractNameLen + 4 + keyLen);

        byte[]? rented = null;
        Span<byte> buffer = total <= 512
            ? stackalloc byte[512]
            : (rented = ArrayPool<byte>.Shared.Rent(total));
        try
        {
            int offset = 0;
            VersionPrefix.CopyTo(buffer);
            offset += VersionPrefix.Length;
            offset += WriteLengthPrefixed(buffer[offset..], provider, providerLen);
            contractPrefix.CopyTo(buffer[offset..]);
            offset += contractPrefix.Length;
            offset += WriteLengthPrefixed(buffer[offset..], diKey, diKeyLen);
            offset += WriteLengthPrefixed(buffer[offset..], contractName, contractNameLen);
            offset += WriteLengthPrefixed(buffer[offset..], physicalKey, keyLen);
            return SHA256.HashData(buffer[..offset]);
        }
        finally
        {
            if (rented is not null)
            {
                rented.AsSpan(0, total).Clear();
                ArrayPool<byte>.Shared.Return(rented, clearArray: false);
            }
        }
    }

    private static int WriteLengthPrefixed(Span<byte> destination, string value, int byteCount)
    {
        BinaryPrimitives.WriteInt32LittleEndian(destination, byteCount);
        if (byteCount > 0) Encoding.UTF8.GetBytes(value, destination[4..]);
        return 4 + byteCount;
    }
}

/// <summary>Applies authenticated storage context when the configured serializer encrypts payloads.</summary>
public static class ContextualObjectSerialization
{
    public static byte[] Serialize<TContract>(
        IObjectSerializer<TContract> serializer,
        IObjectEnvelope<TContract> envelope,
        ReadOnlySpan<byte> associatedData)
        where TContract : class, IStoredContract<TContract>
        => serializer is IContextualObjectSerializer<TContract> encrypting
            ? encrypting.Serialize(envelope, associatedData)
            : serializer.Serialize(envelope);

    public static IObjectEnvelope<TContract> Deserialize<TContract>(
        IObjectSerializer<TContract> serializer,
        byte[] payload,
        ReadOnlySpan<byte> associatedData)
        where TContract : class, IStoredContract<TContract>
        => serializer is IContextualObjectSerializer<TContract> encrypting
            ? encrypting.Deserialize(payload, associatedData)
            : serializer.Deserialize(payload);

    public static RotationAwareDeserializationResult<TContract> DeserializeForRead<TContract>(
        IObjectSerializer<TContract> serializer,
        byte[] payload,
        ReadOnlySpan<byte> associatedData)
        where TContract : class, IStoredContract<TContract>
    {
        if (serializer is IContextualObjectSerializer<TContract> encrypting)
        {
            return encrypting.DeserializeForRead(payload, associatedData);
        }

        if (serializer is IRotationAwareObjectSerializer<TContract> rotationAware)
        {
            return rotationAware.DeserializeForRead(payload);
        }

        return new RotationAwareDeserializationResult<TContract>(serializer.Deserialize(payload), null);
    }

    // Snapshots use the same plain key check, but never perform a rotation or
    // write-back. A null context retains the original contextless entry point.
    internal static IObjectEnvelope<TContract> DeserializeSnapshot<TContract>(
        IObjectSerializer<TContract> serializer, byte[] payload, byte[]? associatedData, string expectedKey)
        where TContract : class, IStoredContract<TContract>
    {
        if (serializer is IRotationAwareObjectSerializer<TContract>)
            return associatedData is null ? serializer.Deserialize(payload) : Deserialize(serializer, payload, associatedData);
        return DeserializePlain(serializer, payload, expectedKey);
    }

    private static IObjectEnvelope<TContract> DeserializePlain<TContract>(
        IObjectSerializer<TContract> serializer, byte[] payload, string expectedKey)
        where TContract : class, IStoredContract<TContract>
        => serializer is IKeyAwareEnvelopeDecoder<TContract> keyed
            ? keyed.Deserialize(payload, expectedKey) : serializer.Deserialize(payload);

    // On the plain read path there is no replacement payload. Keep the public
    // result contract, but avoid constructing a result object for each plain row.
    internal static (IObjectEnvelope<TContract> Envelope, byte[]? ReplacementPayload) ReadEnvelope<TContract>(
        IObjectSerializer<TContract> serializer, byte[] payload, ReadOnlySpan<byte> associatedData, string expectedKey)
        where TContract : class, IStoredContract<TContract>
    {
        if (serializer is not IRotationAwareObjectSerializer<TContract>)
            return (DeserializePlain(serializer, payload, expectedKey), null);
        var result = DeserializeForRead(serializer, payload, associatedData);
        return (result.Envelope, result.ReplacementPayload);
    }

    public static long ReadRevision<TContract>(
        IObjectSerializer<TContract> serializer,
        ReadOnlyMemory<byte> payload,
        ReadOnlySpan<byte> associatedData)
        where TContract : class, IStoredContract<TContract>
        => serializer is IContextualObjectSerializer<TContract> encrypting
            ? encrypting.ReadRevision(payload, associatedData)
            : ((IRevisionObjectSerializer<TContract>)serializer).ReadRevision(payload);
}
