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
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Networking.Tcp.Records;

/// <summary>Scoped to a validated record session. Proofs survive reconnects with the same
/// host secret and account, but grant no authority of their own.</summary>
internal interface ITcpRecordProofs
{
    void Write(string id, long revision, Span<byte> destination);
    void Verify(EncodedMutation edit);
}

internal sealed class TcpRecordProofs(byte[] hostSecret, string alias, CompatibilityManifest manifest,
    DataAccessScope scope, AccountIdentity account) : ITcpRecordProofs
{
    internal const int Size = HMACSHA256.HashSizeInBytes;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private byte[]? _context;

    // Compute the context only on demand. Preserve the v2
    // BinaryWriter string encoding without a stream, writer or growing backing arrays.
    private static byte[] HashContext(params ReadOnlySpan<string> fields)
    {
        int maximum = 0;
        foreach (var field in fields)
            maximum = checked(maximum + 5 + Utf8.GetByteCount(field));

        byte[]? rented = null;
        Span<byte> bytes = maximum <= 512 ? stackalloc byte[512] : (rented = ArrayPool<byte>.Shared.Rent(maximum));
        try
        {
            int offset = 0;
            foreach (var field in fields)
            {
                int count = Utf8.GetByteCount(field);
                // BinaryWriter uses a 7-bit unsigned length in UTF-8 bytes.
                while (count >= 128)
                {
                    bytes[offset++] = (byte)((count & 127) | 128);
                    count >>= 7;
                }
                bytes[offset++] = (byte)count;
                offset += Utf8.GetBytes(field, bytes[offset..]);
            }
            return SHA256.HashData(bytes[..offset]);
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    public void Write(string id, long revision, Span<byte> destination)
    {
        const int prefix = SHA256.HashSizeInBytes + sizeof(long);
        int length = checked(prefix + Utf8.GetByteCount(id));
        Span<byte> message = length <= 512 ? stackalloc byte[length] : new byte[length];
        var context = _context ??= HashContext("InterfaceDB/record-identity/v2", alias,
            manifest.ContractIdentity, manifest.ContractVersion, manifest.ContractSchemaHash,
            manifest.EnvelopeFormat, scope.Identity, account.Authority, account.Subject);
        context.CopyTo(message);
        BinaryPrimitives.WriteInt64LittleEndian(message[SHA256.HashSizeInBytes..], revision);
        Utf8.GetBytes(id, message[prefix..]);
        HMACSHA256.HashData(hostSecret, message, destination);
    }

    public void Verify(EncodedMutation edit)
    {
        // Zero is insert-only. The current revision is checked again under the store lease.
        if (edit.ExpectedRevision == 0 && edit.Payload is not null && edit.IdentityProof is null) return;
        if (edit.ExpectedRevision is not > 0 || edit.IdentityProof is not { Length: Size } proof)
            throw new UnauthorizedAccessException();
        Span<byte> expected = stackalloc byte[Size];
        Write(edit.Key, edit.ExpectedRevision.Value, expected);
        if (!CryptographicOperations.FixedTimeEquals(proof, expected))
            throw new UnauthorizedAccessException();
    }
}
