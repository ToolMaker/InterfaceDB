// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Security.Encryption;

public interface IRotatingEncryptor : IEncryptor
{
    EncryptionDecryptionResult DecryptWithMetadata(ReadOnlySpan<byte> cipher);
}

public sealed record EncryptionDecryptionResult(
    byte[] Plaintext,
    string? KeyId,
    bool RequiresReencryption,
    bool UsesCurrentEncryption);
