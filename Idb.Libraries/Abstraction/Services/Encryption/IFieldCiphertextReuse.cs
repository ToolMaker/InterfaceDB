// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Security.Encryption;

/// <summary>
/// Optional capability for providers that can check whether a field is still
/// bound to the active write key. Called only on an owned, unchanged field
/// from the same lifecycle. Providers without this capability re-encode it.
/// This check must never be used to authorize a read or replace authentication.
/// </summary>
public interface IFieldCiphertextReuse
{
    /// <summary>True only when every contextual encryption returns a fresh buffer, owned exclusively
    /// by the caller. Providers retaining or reusing that memory must leave this disabled.</summary>
    bool TransfersCiphertextOwnership => false;

    bool UsesCurrentFieldKey(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> context);
}
