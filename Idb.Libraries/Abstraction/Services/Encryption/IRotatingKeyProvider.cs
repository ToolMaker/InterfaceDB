// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Security.Encryption;

/// <summary>
/// Resolves an active encryption key and historical keys by stable identifier.
/// </summary>
public interface IRotatingKeyProvider : IKeyProvider
{
    string GetActiveKeyId();

    ReadOnlyMemory<byte> GetKey(string keyId);
}
