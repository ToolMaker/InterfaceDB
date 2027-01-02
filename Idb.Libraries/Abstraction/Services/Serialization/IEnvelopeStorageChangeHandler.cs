// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes;

/// <summary>
/// Applies observed storage changes to the envelope cache.
/// </summary>
public interface IEnvelopeStorageChangeHandler<TContract>
    where TContract : class, IStoredContract<TContract>
{
    ValueTask<EnvelopeStorageChangeResult<TContract>> HandleAsync(
        EnvelopeStorageChange change,
        CancellationToken cancellationToken = default);
}
