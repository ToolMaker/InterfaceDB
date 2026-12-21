using Idb.Libraries.Abstractions.Dtos;

namespace Idb.Transport.Repositories;

/// <summary>Reads a single physical record in the current authenticated scope.</summary>
public interface ITcpRecordReader<TContract> where TContract : class, IStoredContract<TContract>
{
    /// <summary>Use the exact EnvelopeCacheKey returned by a previous read or save.
    /// A missing record returns null. Logical key groups are never expanded.</summary>
    ValueTask<TContract?> GetByRecordIdAsync(string recordId, CancellationToken cancellationToken = default);
}

public sealed partial class TcpRepository<TContract> : ITcpRecordReader<TContract>
    where TContract : class, IStoredContract<TContract>
{
    /// <inheritdoc />
    public ValueTask<TContract?> GetByRecordIdAsync(string recordId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordId);
        if (recordId == RepositoryRevisionStore.ClockKey || !ScopedEncodedStore.IsUnpartitioned(recordId))
            throw new ArgumentException("A record ID cannot refer to private store metadata.", nameof(recordId));

        // Use the same identity binding, revision validation, decryption and detached
        // materialization as a delta. A single-record view cannot seed a store directory.
        return WithRepositoryAsync(repository => repository.QueryFirstByStorageKeyAsync(recordId, cancellationToken),
            cancellationToken, async (session, token) =>
            {
                var records = new List<EncodedRecord>(2);
                if (_options.RecordProjection is null &&
                    await session.GetAsync(RepositoryRevisionStore.ClockKey, token).ConfigureAwait(false) is { } clock)
                    records.Add(new(RepositoryRevisionStore.ClockKey, clock));
                if (await session.GetAsync(recordId, token).ConfigureAwait(false) is { } payload)
                    records.Add(new(recordId, payload));
                return new(new SnapshotStore(session, records));
            }, Access.UnindexedSnapshot);
    }
}
