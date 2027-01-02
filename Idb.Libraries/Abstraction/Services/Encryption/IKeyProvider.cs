// Copyright (c) 2025-2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Security.Encryption
{
    /// <summary>
    /// Supplies encryption keys for the active scope, optionally supporting key rotation.
    /// </summary>
    public interface IKeyProvider
    {
        /// <summary>
        /// Returns the encryption key that should be used for the current operation.
        /// </summary>
        /// <remarks>
        /// Implementations can surface rotation strategies by returning different keys over time.
        /// </remarks>
        ReadOnlyMemory<byte> GetCurrentKey();
    }

}

