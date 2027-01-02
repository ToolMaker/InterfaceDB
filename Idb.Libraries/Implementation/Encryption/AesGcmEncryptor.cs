// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace InterfaceDB.Security.Encryption;

// A routing hint only. An accepted frame still has to authenticate successfully.
// A rebuildable checkpoint from another binding can be ignored before key lookup.
internal interface IEncryptionFrameBinding
{
    bool CanOpen(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> context);
}

/// <summary>
/// Encrypts complete serialized payloads with AES-GCM.
/// </summary>
public sealed class AesGcmEncryptor : IRotatingEncryptor, IContextualEncryptor, IFieldCiphertextReuse, IEncryptionFrameBinding
{
    private static ReadOnlySpan<byte> Magic => "IDBE"u8;
    // A standalone IEncryptor call uses the same authenticated frame, in a
    // separate domain that cannot be supplied as a repository context.
    private static ReadOnlySpan<byte> Standalone => "InterfaceDB.Encryption.Standalone"u8;
    private const byte ContextualFormatVersion = 0x03;
    private const int TagSize = 16;
    private const int KeyedFixedHeaderSize = 9;
    private const int ContextHashSize = 32;

    private readonly IKeyProvider _keyProvider;
    private readonly IRotatingKeyProvider? _rotatingKeyProvider;
    private readonly AesGcmEncryptorOptions _options;

    public AesGcmEncryptor(
        IKeyProvider keyProvider,
        AesGcmEncryptorOptions? options = null)
    {
        _keyProvider = keyProvider ?? throw new ArgumentNullException(nameof(keyProvider));
        _rotatingKeyProvider = keyProvider as IRotatingKeyProvider;
        _options = options ?? new AesGcmEncryptorOptions();

        if (_options.NonceSize > byte.MaxValue || !IsLegalSize(_options.NonceSize, AesGcm.NonceByteSizes))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                $"AES-GCM nonce size '{_options.NonceSize}' is not supported by this platform.");
        }
    }

    public byte[] Encrypt(ReadOnlySpan<byte> plain)
        => EncryptContextual(plain, Standalone);

    public byte[] Decrypt(ReadOnlySpan<byte> cipher)
        => DecryptWithMetadata(cipher).Plaintext;

    public byte[] Encrypt(ReadOnlySpan<byte> plain, ReadOnlySpan<byte> associatedData)
        => EncryptContextual(plain, RepositoryContext(associatedData));

    public byte[] Decrypt(ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> associatedData)
        => DecryptWithMetadata(cipher, associatedData).Plaintext;

    public EncryptionDecryptionResult DecryptWithMetadata(ReadOnlySpan<byte> cipher)
        => DecryptContextual(cipher, Standalone);

    public EncryptionDecryptionResult DecryptWithMetadata(
        ReadOnlySpan<byte> cipher,
        ReadOnlySpan<byte> associatedData)
        => DecryptContextual(cipher, RepositoryContext(associatedData));

    private static ReadOnlySpan<byte> RepositoryContext(ReadOnlySpan<byte> context)
        => context.SequenceEqual(Standalone)
            ? throw new CryptographicException("The standalone encryption domain is reserved.")
            : context;

    private byte[] EncryptContextual(ReadOnlySpan<byte> plain, ReadOnlySpan<byte> associatedData)
    {
        string? keyId = null;
        ReadOnlyMemory<byte> key;
        if (_rotatingKeyProvider is null)
        {
            key = GetValidatedKey(_keyProvider.GetCurrentKey());
        }
        else
        {
            keyId = _rotatingKeyProvider.GetActiveKeyId();
            ValidateKeyId(keyId);
            key = GetValidatedKey(_rotatingKeyProvider.GetKey(keyId));
        }

        var keyIdBytes = keyId is null ? 0 : Encoding.UTF8.GetByteCount(keyId);
        if (keyIdBytes > ushort.MaxValue)
        {
            throw new CryptographicException("Encryption key identifiers cannot exceed 65535 UTF-8 bytes.");
        }

        Span<byte> nonce = stackalloc byte[_options.NonceSize];
        RandomNumberGenerator.Fill(nonce);
        var headerSize = KeyedFixedHeaderSize + keyIdBytes + ContextHashSize;
        var result = new byte[headerSize + nonce.Length + TagSize + plain.Length];
        var header = result.AsSpan(0, headerSize);

        Magic.CopyTo(header);
        header[4] = ContextualFormatVersion;
        header[5] = checked((byte)nonce.Length);
        header[6] = TagSize;
        BinaryPrimitives.WriteUInt16LittleEndian(header[7..9], checked((ushort)keyIdBytes));
        if (keyId is not null) Encoding.UTF8.GetBytes(keyId, header[KeyedFixedHeaderSize..]);
        SHA256.HashData(associatedData, header[(KeyedFixedHeaderSize + keyIdBytes)..]);

        EncryptPayload(plain, key.Span, nonce, header, result.AsSpan(headerSize));
        return result;
    }

    bool IFieldCiphertextReuse.TransfersCiphertextOwnership => true;

    bool IFieldCiphertextReuse.UsesCurrentFieldKey(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> context)
    {
        if (!MatchesContext(ciphertext, context)) return false;
        int size = BinaryPrimitives.ReadUInt16LittleEndian(ciphertext[7..9]);
        // An unversioned key provider represents a single key for its lifetime.
        // Rotation requires a key ring with distinguishable key IDs.
        if (_rotatingKeyProvider is null) return size == 0;
        return size != 0 && string.Equals(_rotatingKeyProvider.GetActiveKeyId(),
            Encoding.UTF8.GetString(ciphertext.Slice(KeyedFixedHeaderSize, size)), StringComparison.Ordinal);
    }

    bool IEncryptionFrameBinding.CanOpen(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> context)
        => MatchesContext(ciphertext, context) && ciphertext[5] == AesGcm.NonceByteSizes.MaxSize &&
            ciphertext.Length >= KeyedFixedHeaderSize + BinaryPrimitives.ReadUInt16LittleEndian(ciphertext[7..9])
                + ContextHashSize + ciphertext[5] + TagSize;

    internal static bool HasContextualKeyId(ReadOnlySpan<byte> cipher)
    {
        if (cipher.Length < KeyedFixedHeaderSize + ContextHashSize || !HasEncryptedHeader(cipher)
            || cipher[4] != ContextualFormatVersion || cipher[6] != TagSize) return false;
        int length = BinaryPrimitives.ReadUInt16LittleEndian(cipher[7..9]);
        return length > 0 && KeyedFixedHeaderSize + length + ContextHashSize <= cipher.Length
            && System.Text.Unicode.Utf8.IsValid(cipher.Slice(KeyedFixedHeaderSize, length));
    }

    // Routing hint for explicit migration only. The selected reader must still authenticate
    // the entire frame, including this header. Never try another reader after an auth failure.
    internal static bool MatchesContext(ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> context)
    {
        if (cipher.Length < KeyedFixedHeaderSize + ContextHashSize || !HasEncryptedHeader(cipher)
            || cipher[4] != ContextualFormatVersion) return false;
        int length = BinaryPrimitives.ReadUInt16LittleEndian(cipher[7..9]);
        if (cipher[6] != TagSize || (length > 0 && !HasContextualKeyId(cipher))) return false;
        int start = KeyedFixedHeaderSize + length;
        return start + ContextHashSize <= cipher.Length && CryptographicOperations.FixedTimeEquals(
            cipher.Slice(start, ContextHashSize), SHA256.HashData(context));
    }

    private EncryptionDecryptionResult DecryptContextual(
        ReadOnlySpan<byte> cipher,
        ReadOnlySpan<byte> associatedData)
    {
        if (cipher.Length < KeyedFixedHeaderSize + ContextHashSize
            || !HasEncryptedHeader(cipher) || cipher[4] != ContextualFormatVersion)
            throw new CryptographicException("Expected a complete context-bound IDBE version 3 payload.");

        var nonceSize = cipher[5];
        var tagSize = cipher[6];
        var keyIdSize = BinaryPrimitives.ReadUInt16LittleEndian(cipher[7..9]);
        var headerSize = KeyedFixedHeaderSize + keyIdSize + ContextHashSize;
        ValidateFraming(cipher, headerSize, nonceSize, tagSize);

        Span<byte> expectedContextHash = stackalloc byte[ContextHashSize];
        SHA256.HashData(associatedData, expectedContextHash);
        var storedContextHash = cipher.Slice(KeyedFixedHeaderSize + keyIdSize, ContextHashSize);
        if (!CryptographicOperations.FixedTimeEquals(storedContextHash, expectedContextHash))
        {
            throw new CryptographicException(
                "Encrypted payload authentication context does not match this repository record.");
        }

        string? keyId = null;
        ReadOnlyMemory<byte> key;
        if (keyIdSize == 0)
        {
            key = GetValidatedKey(_keyProvider.GetCurrentKey());
        }
        else
        {
            if (_rotatingKeyProvider is null)
            {
                throw new CryptographicException(
                    "This encrypted payload identifies a historical key, but the configured key provider cannot resolve keys by identifier.");
            }

            keyId = Encoding.UTF8.GetString(cipher.Slice(KeyedFixedHeaderSize, keyIdSize));
            ValidateKeyId(keyId);
            key = GetValidatedKey(_rotatingKeyProvider.GetKey(keyId));
        }

        var plaintext = DecryptPayload(cipher, headerSize, nonceSize, tagSize, key.Span);
        var usesCurrentEncryption = _rotatingKeyProvider is null
            || string.Equals(keyId, _rotatingKeyProvider.GetActiveKeyId(), StringComparison.Ordinal);
        var needsRotation = _options.RotationMode == EncryptionRotationMode.ReencryptOnRead
            && !usesCurrentEncryption;
        return new EncryptionDecryptionResult(
            plaintext,
            keyId,
            needsRotation,
            usesCurrentEncryption);
    }

    private static void EncryptPayload(
        ReadOnlySpan<byte> plain,
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> header,
        Span<byte> payload)
    {
        nonce.CopyTo(payload);
        var tag = payload.Slice(nonce.Length, TagSize);
        var ciphertext = payload[(nonce.Length + TagSize)..];
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, ciphertext, tag, header);
    }

    private static byte[] DecryptPayload(
        ReadOnlySpan<byte> cipher,
        int headerSize,
        int nonceSize,
        int tagSize,
        ReadOnlySpan<byte> key)
    {
        var header = cipher[..headerSize];
        var nonce = cipher.Slice(headerSize, nonceSize);
        var tag = cipher.Slice(headerSize + nonceSize, tagSize);
        var ciphertext = cipher[(headerSize + nonceSize + tagSize)..];
        var plaintext = new byte[ciphertext.Length];

        using var aes = new AesGcm(key, tagSize);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, header);
        return plaintext;
    }

    private static void ValidateFraming(
        ReadOnlySpan<byte> cipher,
        int headerSize,
        int nonceSize,
        int tagSize)
    {
        if (nonceSize == 0 || tagSize == 0 || cipher.Length < headerSize + nonceSize + tagSize)
        {
            throw new CryptographicException("Encrypted payload framing is invalid.");
        }
    }

    private static ReadOnlyMemory<byte> GetValidatedKey(ReadOnlyMemory<byte> key)
    {
        if (key.Length is not (16 or 24 or 32))
        {
            throw new CryptographicException("AES-GCM requires a 128, 192, or 256-bit key.");
        }

        return key;
    }

    private static void ValidateKeyId(string keyId)
    {
        if (string.IsNullOrWhiteSpace(keyId))
        {
            throw new CryptographicException("Encryption key identifiers cannot be null or whitespace.");
        }
    }

    private static bool HasEncryptedHeader(ReadOnlySpan<byte> payload)
        => payload.Length >= Magic.Length && payload[..Magic.Length].SequenceEqual(Magic);

    private static bool IsLegalSize(int size, KeySizes legalSizes)
        => size >= legalSizes.MinSize
            && size <= legalSizes.MaxSize
            && (legalSizes.SkipSize == 0
                ? size == legalSizes.MinSize
                : (size - legalSizes.MinSize) % legalSizes.SkipSize == 0);
}
