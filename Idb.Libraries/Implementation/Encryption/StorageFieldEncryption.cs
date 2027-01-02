// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using InterfaceDB.Serialization;

namespace InterfaceDB.Security.Encryption;

internal static class StorageFieldEncryption
{
    // Only ciphertext created in this process may be rebound after identity allocation. Never
    // persist or trust a claimed source context from the envelope being read.
    private sealed record Binding(byte[] Context);
    private static readonly ConditionalWeakTable<EncryptedFieldValue, Binding> Bindings = new();

    internal static byte[] Context(ReadOnlySpan<byte> recordContext, string name)
    {
        var fieldLen = Encoding.UTF8.GetByteCount(name);
        const int domainLen = 36; // "InterfaceDB.EncryptedStorageField.v1"u8.Length
        var total = checked(domainLen + 4 + recordContext.Length + 4 + fieldLen);
        byte[]? rented = null;
        Span<byte> buffer = total <= 256
            ? stackalloc byte[256]
            : (rented = ArrayPool<byte>.Shared.Rent(total));
        try
        {
            "InterfaceDB.EncryptedStorageField.v1"u8.CopyTo(buffer);
            int offset = domainLen;
            BinaryPrimitives.WriteInt32LittleEndian(buffer[offset..], recordContext.Length);
            offset += 4;
            recordContext.CopyTo(buffer[offset..]);
            offset += recordContext.Length;
            BinaryPrimitives.WriteInt32LittleEndian(buffer[offset..], fieldLen);
            offset += 4;
            if (fieldLen > 0) Encoding.UTF8.GetBytes(name, buffer[offset..]);
            offset += fieldLen;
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

    internal static byte[] Decrypt(IContextualEncryptor encryptor, byte[] ciphertext, byte[] context)
        => encryptor.Decrypt(ciphertext, context);

    internal static EncryptedFieldValue Encrypt(IContextualEncryptor encryptor, byte[] plaintext,
        byte[] context, string profile, string type)
    {
        var cipher = encryptor.Encrypt(plaintext, context);
        // A provider may keep and refill its return buffer on the very next field.
        // Take ownership once, before either the envelope or a reader retains it.
        if (encryptor is not IFieldCiphertextReuse { TransfersCiphertextOwnership: true })
            cipher = cipher.ToArray();
        var value = new EncryptedFieldValue { Ciphertext = cipher, ProfileName = profile, PropertyTypeName = type };
        value.OwnBuffer();
        Bindings.Add(value, new(context.ToArray()));
        return value;
    }

    internal static EncryptedFieldValue Copy(EncryptedFieldValue original, byte[]? trustedContext = null)
    {
        var copy = new EncryptedFieldValue
        {
            ProfileName = original.ProfileName, PropertyTypeName = original.PropertyTypeName,
            Ciphertext = original.CaptureCiphertext()
        };
        copy.OwnBuffer();
        if (trustedContext is not null) Bindings.Add(copy, new(trustedContext));
        return copy;
    }

    internal static EncryptedFieldValue Bind(IContextualEncryptor encryptor, EncryptedFieldValue value,
        byte[] target)
    {
        if (!Bindings.TryGetValue(value, out var source)) return value;
        if (source.Context.AsSpan().SequenceEqual(target)) return value;
        var plain = Decrypt(encryptor, value.Ciphertext, source.Context);
        return Encrypt(encryptor, plain, target, value.ProfileName, value.PropertyTypeName);
    }
}
