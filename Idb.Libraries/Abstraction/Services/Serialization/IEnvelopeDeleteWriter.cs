// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes;

public interface IEnvelopeDeleteWriter<TContract> where TContract : class, IStoredContract<TContract>
{
    ValueTask<bool> DeleteAsync(TContract entity, CancellationToken cancellationToken = default);
}
