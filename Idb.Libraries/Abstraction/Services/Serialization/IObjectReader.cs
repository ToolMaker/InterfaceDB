// Copyright (c) 2025-2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Threading;
using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes
{
    /// <summary>
    /// Reads persisted envelopes from storage and materializes contract instances on demand.
    /// Typically invoked by <see cref="IEnvelopeRepository{TContractType}"/> to hydrate envelopes before they are cached.
    /// </summary>
    /// <typeparam name="TContract">Contract interface associated with the reader instance.</typeparam>
    /// <typeparam name="TLocationType">Type describing where the payload lives (file system, blob, etc.).</typeparam>
    public interface IObjectReader<TContract>
        where TContract : class, IStoredContract<TContract>
    {
        Task<TContract> ReadAsync(
            FileInfo file,
            CancellationToken cancellationToken = default);
    }
}
