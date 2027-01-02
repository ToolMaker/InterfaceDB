// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories;

/// <summary>Bounded exact reads by physical EnvelopeCacheKey. Logical key groups are never expanded.</summary>
public interface IRecordBatchReader<TContract> where TContract : class, IStoredContract<TContract>
{
    /// <summary>
    /// Returns one slot per ID in order, with null for each absent record. Repeated IDs share
    /// the result within this call. A batch accepts up to 1,024 slots and obeys the provider's
    /// normal visibility, authorization, size and cancellation rules.
    /// </summary>
    ValueTask<IReadOnlyList<TContract?>> GetByRecordIdsAsync(IReadOnlyList<string> recordIds,
        CancellationToken cancellationToken = default);
}
