// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Security.Cryptography;

namespace InterfaceDB.Security.Encryption;

internal interface IScopedKeyEncryptor : IContextualEncryptor
{
    (string Id, byte[] Fingerprint) InspectActiveKey();
}

/// <summary>Preserves the record or field context and additionally authenticates the approved dataset.
/// No ambient login, unscoped overload, unkeyed read, or fallback to another key ring.</summary>
internal sealed class ScopedAesGcmEncryptor : IScopedKeyEncryptor, IFieldCiphertextReuse
{
    private readonly byte[] _scope;
    private readonly AesGcmEncryptor _aes;
    private readonly IRotatingKeyProvider _keys;

    internal ScopedAesGcmEncryptor(string scopeId, IRotatingKeyProvider keys)
    {
        _scope = Convert.FromHexString(scopeId);
        if (_scope.Length != SHA256.HashSizeInBytes) throw new ArgumentException("Invalid key scope.", nameof(scopeId));
        _keys = new ApprovedKeys(keys ?? throw new ArgumentNullException(nameof(keys)));
        _aes = new(_keys);
        _ = _keys.GetCurrentKey();
    }

    public (string Id, byte[] Fingerprint) InspectActiveKey()
    {
        var id = _keys.GetActiveKeyId();
        return (id, SHA256.HashData(_keys.GetKey(id).Span));
    }

    // A vault outage is a key failure. Never pass vault details or a network exception to
    // the repository's offline fallback. The resolver retains ownership of the actual keys.
    private sealed class ApprovedKeys(IRotatingKeyProvider source) : IRotatingKeyProvider
    {
        private static readonly System.Text.UTF8Encoding StrictUtf8 = new(false, true);
        public string GetActiveKeyId()
        {
            try
            {
                var id = source.GetActiveKeyId();
                if (!string.IsNullOrWhiteSpace(id) && id.Length <= ushort.MaxValue
                    && StrictUtf8.GetByteCount(id) <= ushort.MaxValue) return id;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { throw Unavailable(); }
            throw Unavailable();
        }

        public ReadOnlyMemory<byte> GetCurrentKey() => GetKey(GetActiveKeyId());

        public ReadOnlyMemory<byte> GetKey(string keyId)
        {
            try
            {
                var key = source.GetKey(keyId);
                if (key.Length is 16 or 24 or 32) return key;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { throw Unavailable(); }
            throw Unavailable();
        }

        private static CryptographicException Unavailable() => new("A named AES key is unavailable for the approved repository.");
    }

    private void Bind(ReadOnlySpan<byte> context, Span<byte> destination)
    {
        if (context.IsEmpty) throw ContextRequired();
        const int domainLen = 28; // "InterfaceDB.ScopedStorage.v1"u8.Length
        var total = checked(domainLen + _scope.Length + context.Length);
        byte[]? rented = null;
        Span<byte> buffer = total <= 128
            ? stackalloc byte[128]
            : (rented = ArrayPool<byte>.Shared.Rent(total));
        try
        {
            "InterfaceDB.ScopedStorage.v1"u8.CopyTo(buffer);
            _scope.CopyTo(buffer[domainLen..]);
            context.CopyTo(buffer[(domainLen + _scope.Length)..]);
            SHA256.HashData(buffer[..total], destination);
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

    bool IFieldCiphertextReuse.TransfersCiphertextOwnership => ((IFieldCiphertextReuse)_aes).TransfersCiphertextOwnership;

    bool IFieldCiphertextReuse.UsesCurrentFieldKey(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> context)
    {
        Span<byte> bound = stackalloc byte[SHA256.HashSizeInBytes];
        Bind(context, bound);
        return ((IFieldCiphertextReuse)_aes).UsesCurrentFieldKey(ciphertext, bound);
    }

    public byte[] Encrypt(ReadOnlySpan<byte> plain, ReadOnlySpan<byte> associatedData)
    {
        Span<byte> bound = stackalloc byte[SHA256.HashSizeInBytes];
        Bind(associatedData, bound);
        return _aes.Encrypt(plain, bound);
    }

    public byte[] Decrypt(ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> associatedData) =>
        DecryptWithMetadata(cipher, associatedData).Plaintext;

    public EncryptionDecryptionResult DecryptWithMetadata(ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> associatedData)
    {
        if (!AesGcmEncryptor.HasContextualKeyId(cipher))
            throw new CryptographicException("Scoped encryption requires an authenticated key identifier.");
        Span<byte> bound = stackalloc byte[SHA256.HashSizeInBytes];
        Bind(associatedData, bound);
        return _aes.DecryptWithMetadata(cipher, bound);
    }

    public byte[] Encrypt(ReadOnlySpan<byte> plain) => throw ContextRequired();
    public byte[] Decrypt(ReadOnlySpan<byte> cipher) => throw ContextRequired();
    private static CryptographicException ContextRequired() => new("Scoped encryption requires an authenticated storage context.");
}
