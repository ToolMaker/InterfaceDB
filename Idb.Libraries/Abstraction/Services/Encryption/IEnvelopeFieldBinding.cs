// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Security.Encryption;

/// <summary>Finalizes encrypted fields after the provider chooses the physical record identity.</summary>
public interface IEnvelopeFieldBinding<TContract> where TContract : class, IStoredContract<TContract>
{
    void BindFields(IObjectEnvelope<TContract> envelope);
}
