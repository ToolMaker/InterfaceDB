using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Exceptions;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Indexes;
using Idb.Libraries.Implementation.Serialization;

namespace Idb.Libraries.Implementation.Relationships;

internal static class RelationshipRecords
{
    internal static T Read<T>(IObjectEnvelope<T> envelope) where T : class, IStoredContract<T>
    {
        if (!StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var entity) || entity is null)
            throw new InvalidDataException("A relationship candidate could not be materialized.");
        StoredContractEnvelopeAccessor<T>.SetEnvelope(entity, envelope);
        return entity;
    }
}

// Bound the data kept for one input. Key bytes are a payload bound, not an estimate of managed heap size.
internal sealed class RelationshipBudget(RelationshipOptions limits)
{
    private int _count;
    private long _bytes;

    internal int Count => _count;

    internal RelationshipBudget WithLimits(RelationshipOptions current)
        => new(current) { _count = _count, _bytes = _bytes };

    internal void Remove(string physical, object? id)
    {
        _count--;
        _bytes -= KeyBytes(physical, id);
    }

    internal void Add(string physical, object? id = null)
    {
        _count++;
        _bytes += KeyBytes(physical, id);
        Validate(limits);
    }

    private static long KeyBytes(string physical, object? id)
        => physical.Length * 2L + (id is string text ? text.Length * 2L : 16);

    internal void Validate(RelationshipOptions current)
    {
        if (_count > current.MaximumCandidates) throw new RelationshipLimitException(nameof(current.MaximumCandidates));
        if (_bytes > current.MaximumKeyBytes) throw new RelationshipLimitException(nameof(current.MaximumKeyBytes));
    }
}
