// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using InterfaceDB.Contracts;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Engine.Indexes;

internal interface IIndexCatalogProtection
{
    byte[] Protect(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> schema);
    EncryptionDecryptionResult? TryOpen(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> schema);
}

// The entire catalog, including runtime type names and physical keys, is one
// authenticated unit. Never stage an unencrypted file and replace it later.
internal sealed class SearchIndexProtection(IContextualEncryptor encryptor, byte[] binding) : IIndexCatalogProtection
{
    internal const string FilePrefix = "catalog-protected-";
    internal const int MaximumBytes = 128 * 1024 * 1024;

    internal static IIndexCatalogProtection? For<T>(IDbContractConfigDto<T> config, string provider,
        IEncryptor encryptor, IObjectSerializer<T> serializer) where T : class, IStoredContract<T>
    {
        if (encryptor is not IContextualEncryptor contextual ||
            !SearchIndexDiscovery.Discover(typeof(T)).Any(d => d.Protected)) return null;
        if (serializer is not IContextualObjectSerializer<T> records || !ReferenceEquals(records.Encryptor, encryptor))
            throw new InvalidOperationException("A protected search catalog requires the record encryption binding.");
        return new SearchIndexProtection(contextual, StorageEncryptionContext.Create(config,
            "search-index-v1/" + provider, config.ActiveVersion ?? "1.0.0"));
    }

    private byte[] Context(ReadOnlySpan<byte> schema)
    {
        Span<byte> data = stackalloc byte[64];
        if (schema.Length != 32 || binding.Length != 32) throw new InvalidDataException("Invalid index binding.");
        binding.CopyTo(data);
        schema.CopyTo(data[32..]);
        return SHA256.HashData(data);
    }

    public byte[] Protect(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> schema)
        => encryptor.Encrypt(plaintext, Context(schema));

    public EncryptionDecryptionResult? TryOpen(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> schema)
    {
        var context = Context(schema);
        if (encryptor is IEncryptionFrameBinding frame && !frame.CanOpen(ciphertext, context)) return null;
        return encryptor.DecryptWithMetadata(ciphertext, context);
    }
}

internal sealed class ProtectedCatalogBuffer : MemoryStream
{
    public override void Write(byte[] buffer, int offset, int count)
    {
        if (count > SearchIndexProtection.MaximumBytes - Position)
            throw new InvalidDataException("Protected search catalog exceeds the checkpoint limit.");
        base.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length > SearchIndexProtection.MaximumBytes - Position)
            throw new InvalidDataException("Protected search catalog exceeds the checkpoint limit.");
        base.Write(buffer);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && TryGetBuffer(out var data)) CryptographicOperations.ZeroMemory(data.AsSpan());
        base.Dispose(disposing);
    }
}
