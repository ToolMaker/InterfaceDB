using Idb.Libraries.Abstractions.Dtos;

namespace Idb.Libraries.Abstractions.Services.Repository;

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
