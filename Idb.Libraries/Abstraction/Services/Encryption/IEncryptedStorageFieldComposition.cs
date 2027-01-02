// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Security.Encryption;

/// <summary>
/// Optional marker for concrete storage implementations that expose a secure InterfaceDB contract view.
/// </summary>
public interface IEncryptedStorageFieldComposition<out TContract>
    where TContract : class
{
    TContract Contract { get; }
}
