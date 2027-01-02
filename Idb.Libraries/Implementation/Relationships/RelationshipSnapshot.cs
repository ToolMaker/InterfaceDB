// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Relationships;

// Keep an attempt-local inventory only. Capture every endpoint before validating
// any of them. A second read verifies membership and versions, including deletes
// and empty inputs. No endpoint lock spans a call to another repository.
internal sealed class RelationshipSnapshot<T>(IRelationshipSnapshotSource<T> endpoint,
    Expression<Func<T, bool>>? filter, RelationshipOptions limits) where T : class, IStoredContract<T>
{
    private readonly Expression<Func<T, bool>> _predicate = filter ?? (static _ => true);
    private readonly Dictionary<string, (T Entity, long Revision)> _rows = new(StringComparer.Ordinal);
    private string? _identity;

    internal int Count => _rows.Count;

    internal void Read(Action<T> accept, CancellationToken token)
    {
        foreach (var entry in _rows.Values)
        {
            token.ThrowIfCancellationRequested();
            accept(entry.Entity);
        }
    }

    internal async ValueTask CaptureAsync(CancellationToken token)
    {
        var identity = await endpoint.GetRelationshipIdentityAsync(token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(identity) || (_identity is not null && _identity != identity))
            throw new UnauthorizedAccessException("An unchanged, approved snapshot identity is required.");
        _identity = identity;
        _rows.Clear();
        await ReadInventoryAsync(validate: false, token).ConfigureAwait(false);
    }

    internal ValueTask<bool> ValidateAsync(CancellationToken token) => ReadInventoryAsync(validate: true, token);

    private async ValueTask<bool> ReadInventoryAsync(bool validate, CancellationToken token)
    {
        var budget = new RelationshipBudget(limits);
        var consistent = true;
        RepositoryDataAvailability.RequireComplete(endpoint);
        await foreach (var row in endpoint.QueryManyAsync(_predicate, token).WithCancellation(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (row.Envelope is not { RevisionTimestampUtcMicroseconds: > 0 } envelope
                || string.IsNullOrWhiteSpace(envelope.EnvelopeCacheKey))
                throw new InvalidDataException("Linked reads require committed records with stable keys and revisions.");
            var key = envelope.EnvelopeCacheKey;
            budget.Add(key);
            if (budget.Count > limits.MaximumObjects)
                throw new RelationshipLimitException(nameof(limits.MaximumObjects));
            if (validate)
            {
                // The buffered result already owns any rows used by the join.
                // Consume the map to catch duplicate and missing keys without another set.
                if (!_rows.Remove(key, out var captured) || captured.Revision != envelope.RevisionTimestampUtcMicroseconds)
                {
                    consistent = false;
                    break;
                }
            }
            else if (!_rows.TryAdd(key, (row, envelope.RevisionTimestampUtcMicroseconds)))
                throw new InvalidDataException("A snapshot endpoint returned the same record key twice.");
        }
        RepositoryDataAvailability.RequireComplete(endpoint);
        if (_identity != await endpoint.GetRelationshipIdentityAsync(token).ConfigureAwait(false))
            throw new UnauthorizedAccessException("The linked repository identity changed during the read.");
        return !validate || (consistent && _rows.Count == 0);
    }
}
