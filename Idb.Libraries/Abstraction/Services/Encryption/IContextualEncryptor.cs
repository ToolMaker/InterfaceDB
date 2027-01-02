// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Security.Encryption;

/// <summary>
/// Authenticates a caller-supplied storage context together with an encrypted payload.
/// </summary>
public interface IContextualEncryptor : IEncryptor
{
    byte[] Encrypt(ReadOnlySpan<byte> plain, ReadOnlySpan<byte> associatedData);

    byte[] Decrypt(ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> associatedData);

    EncryptionDecryptionResult DecryptWithMetadata(
        ReadOnlySpan<byte> cipher,
        ReadOnlySpan<byte> associatedData);
}
