// Copyright (c) 2025-2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Security.Encryption
{
    /// <summary>
    /// Provides symmetric encryption and decryption services for payload byte buffers.
    /// </summary>
    public interface IEncryptor
    {
        /// <summary>
        /// True only for an identity transform that supplies no protection and may
        /// be bypassed. Decorators around an identity transform should forward this
        /// when they can also be skipped. Protected fields refuse pass-through.
        /// </summary>
        bool IsPassthrough => false;

        /// <summary>
        /// Encrypts plaintext bytes into a cipher payload.
        /// </summary>
        /// <param name="plain">Raw bytes to protect.</param>
        /// <returns>Encrypted bytes that can be stored on disk.</returns>
        byte[] Encrypt(ReadOnlySpan<byte> plain);

        /// <summary>
        /// Decrypts ciphertext bytes back into the original plaintext.
        /// </summary>
        /// <param name="cipher">Encrypted payload produced by <see cref="Encrypt(ReadOnlySpan{byte})"/>.</param>
        /// <returns>Recovered plaintext bytes.</returns>
        byte[] Decrypt(ReadOnlySpan<byte> cipher);
    }
}


