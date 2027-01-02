// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Security.Encryption;

/// <summary>
/// Default encryption strategy that leaves serialized payload bytes unchanged.
/// </summary>
public sealed class EncryptionNone : IEncryptor
{
    public bool IsPassthrough => true;

    public byte[] Encrypt(ReadOnlySpan<byte> plain) => plain.ToArray();

    public byte[] Decrypt(ReadOnlySpan<byte> cipher) => cipher.ToArray();
}
