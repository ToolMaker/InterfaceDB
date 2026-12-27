using Idb.Core.Reads;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Indexes;
using Idb.Libraries.Implementation.Serialization;

namespace Idb.Libraries.Implementation.Repositories;

// Own the request before yielding. Never re-read a caller's mutable list when mapping
// later completions, and never use a logical-key match to fill a physical ID slot.
internal sealed class RecordIdBatch<T> where T : class, IStoredContract<T>
{
    private const int MaximumSlots = 1024;
    private readonly OrderedReadBatch<T> _results;
    internal string[] Keys { get; }

    internal static string[] Snapshot(IReadOnlyList<string> recordIds, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(recordIds);
        token.ThrowIfCancellationRequested();
        var count = recordIds.Count;
        if ((uint)count > MaximumSlots)
            throw new ArgumentOutOfRangeException(nameof(recordIds), "At most 1,024 record IDs are allowed.");
        var keys = new string[count];
        for (var i = 0; i < keys.Length; i++) keys[i] = recordIds[i];
        return keys;
    }

    internal RecordIdBatch(IReadOnlyList<string> recordIds, CancellationToken token)
    {
        var keys = Snapshot(recordIds, token);
        _results = new(keys, token);
        Keys = _results.UniqueKeys.Count == keys.Length ? keys : _results.UniqueKeys.Keys.ToArray();
    }

    internal void Accept(T entity)
    {
        var id = entity.Envelope?.EnvelopeCacheKey;
        if (id is null || !_results.UniqueKeys.TryGetValue(id, out var slot) || _results.HasValue(slot))
            throw new InvalidDataException("Unexpected or duplicate record in an exact read.");
        _results.Set(slot, entity);
    }

    internal IReadOnlyList<T?> Complete(CancellationToken token) => _results.CompleteWithMissing(token);
}

public sealed partial class InterfaceRepositoryDb<TContract> : IRecordBatchReader<TContract>
    where TContract : class, IStoredContract<TContract>
{
    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<TContract?>> GetByRecordIdsAsync(IReadOnlyList<string> recordIds,
        CancellationToken cancellationToken = default)
    {
        var request = new RecordIdBatch<TContract>(recordIds, cancellationToken);
        if (request.Keys.Length == 0) return Array.Empty<TContract?>();
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (_envelopeRepository is IBatchedEnvelopeRepository<TContract> batched)
        {
            for (var start = 0; start < request.Keys.Length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int width = _envelopeRepository is IIndexedReadWindow window
                    ? Math.Clamp(window.MaximumKeys, 1, 1024) : 256;
                var count = Math.Min(width, request.Keys.Length - start);
                var keys = new ArraySegment<string>(request.Keys, start, count);
                var rows = await batched.GetPhysicalManyAsync(keys, cancellationToken).ConfigureAwait(false);
                foreach (var row in rows) Add(row);
                start += count;
            }
        }
        else
        {
            foreach (var key in request.Keys)
            {
                var row = await _envelopeRepository.GetPhysicalAsync(key, cancellationToken).ConfigureAwait(false);
                if (row is not null) Add(row);
            }
        }
        return request.Complete(cancellationToken);

        void Add(IObjectEnvelope<TContract> envelope)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var entity) || entity is null)
                throw new InvalidDataException("A record was returned without its object.");
            StoredContractEnvelopeAccessor<TContract>.SetEnvelope(entity, envelope);
            request.Accept(entity);
        }
    }
}
