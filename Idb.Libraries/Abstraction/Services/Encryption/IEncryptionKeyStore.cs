// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Security.Encryption;

/// <summary>
/// A mutable multi-key store used to provision and rotate encryption keys.
/// </summary>
public interface IEncryptionKeyStore : IRotatingKeyProvider
{
    void AddOrUpdateKey(string keyId, ReadOnlySpan<byte> key);

    void SetActiveKey(string keyId);

    bool RemoveKey(string keyId);
}
