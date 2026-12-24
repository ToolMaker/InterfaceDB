using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Serialization;

namespace Idb.Libraries.Implementation.Encryption;

internal static class StorageFieldEncryption
{
    // Only ciphertext created in this process may be rebound after identity allocation. Never
    // persist or trust a claimed source context from the envelope being read.
    private sealed record Binding(byte[] Context, bool Legacy);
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

    internal static byte[] Decrypt(IEncryptor encryptor, byte[] ciphertext, byte[] context)
        => encryptor is IContextualEncryptor contextual ? contextual.Decrypt(ciphertext, context) : encryptor.Decrypt(ciphertext);

    internal static EncryptedFieldValue Encrypt(IEncryptor encryptor, byte[] plaintext,
        byte[] context, string profile, string type, EncryptedFieldWriteMode mode)
    {
        var legacy = mode == EncryptedFieldWriteMode.LegacyContextless;
        var cipher = legacy ? encryptor.Encrypt(plaintext)
            : (encryptor as IContextualEncryptor ?? throw new InvalidOperationException(
                "Context-bound fields require an IContextualEncryptor.")).Encrypt(plaintext, context);
        var value = new EncryptedFieldValue { Ciphertext = cipher, ProfileName = profile, PropertyTypeName = type };
        Bindings.Add(value, new(context.ToArray(), legacy));
        return value;
    }

    internal static EncryptedFieldValue Bind(IEncryptor encryptor, EncryptedFieldValue value,
        byte[] target, EncryptedFieldWriteMode mode)
    {
        if (!Bindings.TryGetValue(value, out var source)) return value;
        if (source.Context.AsSpan().SequenceEqual(target)) return value;
        var plain = source.Legacy ? encryptor.Decrypt(value.Ciphertext) : Decrypt(encryptor, value.Ciphertext, source.Context);
        return Encrypt(encryptor, plain, target, value.ProfileName, value.PropertyTypeName, mode);
    }
}
