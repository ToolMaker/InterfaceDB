using System.Linq.Expressions;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Exceptions;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Indexes;
using Idb.Libraries.Implementation.Serialization;

namespace Idb.Libraries.Implementation.Relationships;

// A registration-bound input owns its physical keys, index slots and bounded materialization.
// No other endpoint receives those keys.
internal sealed class RelationshipInput<T>(
    RelationshipEndpoint<T> endpoint, string? version, RelationshipPath path,
    Expression<Func<T, bool>>? filter, OwnershipCheck[] scope, RelationshipOptions limits, long stamp) : IDisposable
    where T : class, IStoredContract<T>
{
    private List<ICommittedEnvelopeSnapshot<T>>? _snapshots;
    private SearchIndexStore<T>? _normal;
    private SearchIndexStore<T>? _keys;
    private RelationshipPublication<T>.Supplemental? _supplemental;
    private int _slot;
    private RelationshipFilter? _candidates;
    private IReadOnlyCollection<string>? _selected;

    internal IRelationshipFileSource<T>? File => endpoint.File;
    internal RelationshipEstimate Estimate { get; private set; } = new(RelationshipKeyAccess.Scan, null, null, false);
    internal int? ReadCount => _selected?.Count ?? Estimate.Candidates;
    internal bool Valid => stamp == endpoint.Capture() && (_normal is null || ReferenceEquals(_normal, endpoint.Indexes));

    internal async ValueTask CaptureFileAsync(CancellationToken token)
    {
        if (File is not null)
            _snapshots = await RelationshipFiles.CaptureStoreAsync(File, version,
                endpoint.StoragePolicy.NormalizedMaximumStoredObjectBytes, limits, token).ConfigureAwait(false);
    }

    internal async ValueTask<bool> PrepareAsync(CancellationToken token)
    {
        if (_snapshots is not null)
        {
            int? visible = scope.Length == 0 ? _snapshots.Count : null;
            Estimate = new(RelationshipKeyAccess.FileSnapshot, visible, visible, false);
            return true;
        }

        _normal = endpoint.Indexes;
        _slot = _normal?.ExactSlot(path.Name, path.ValueType) ?? -1;
        var local = _candidates = _normal?.SelectForRelationship(filter, scope, limits, token);
        _selected = local?.Keys;
        if (scope.Length > 0 && local?.Count is null) return true; // Check ownership before any predicate on scan.
        var access = RelationshipKeyAccess.ExistingIndex;
        if (_slot >= 0) _keys = _normal;
        else if (scope.Length != 0)
        {
            // A private store-wide index must never be built using a tenant's read grant.
            Estimate = new(RelationshipKeyAccess.Scan, local?.Count, null, local?.Indexed == true);
            return true;
        }
        else
        {
            _supplemental = await endpoint.Publication!
                .GetSupplementalAsync(path, endpoint.Envelopes, stamp, limits, token).ConfigureAwait(false);
            if (_supplemental is null) return false;
            _keys = _supplemental.Index;
            _slot = 0;
            access = RelationshipKeyAccess.InMemoryIndex;
        }

        int? total = scope.Length == 0 ? _keys!.IndexedObjectCount : null;
        Estimate = new(access, local?.Count ?? total, total, local?.Indexed == true);
        return true;
    }

    internal HashSet<object> Select(HashSet<object>? allowed, CancellationToken token)
    {
        if (_keys is null) throw new InvalidOperationException("No relationship index is available.");
        var slice = _candidates is { Slot: >= 0 }
            ? _normal!.SelectFromPosting(_candidates, _keys, _slot, allowed, limits, token)
            : _keys.SelectLinkedKeys(_slot, _candidates?.Keys, allowed, limits, token);
        _selected = slice.Keys;
        return slice.Values;
    }

    // The caller accumulates only the lookup and the final result. Batches are consumed
    // before advancing the provider and no user projection can run in a retryable read.
    internal async ValueTask ReadAsync(Action<T, object> consume, CancellationToken token)
    {
        var predicate = filter is null ? null : SearchPredicateCompiler<T>.Compile(filter);
        var budget = new RelationshipBudget(limits);
        var read = 0;
        if (_selected is null && _candidates is { Slot: >= 0 })
            _selected = _normal!.CopyRelationshipKeys(_candidates, limits, token);
        if (_selected?.Count > limits.MaximumObjects)
            throw new RelationshipLimitException(nameof(limits.MaximumObjects));
        if (_snapshots is not null)
        {
            foreach (var snapshot in _snapshots)
            {
                token.ThrowIfCancellationRequested();
                Accept(snapshot.Materialize());
            }
        }
        else if (_selected is not null)
        {
            await foreach (var window in EnvelopeBatchEnumeration.ReadWindowsAsync(endpoint.Envelopes, _selected, token)
                .ConfigureAwait(false))
            {
                for (var i = 0; i < window.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (window[i] is not { } envelope) continue;
                    read++;
                    Accept(RelationshipRecords.Read(envelope));
                }
            }
            if (_selected.Count != read && Valid)
                throw new InvalidDataException("An indexed relationship candidate is missing from committed storage.");
        }
        else
        {
            await foreach (var envelope in endpoint.Envelopes.EnumerateAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (++read > limits.MaximumObjects)
                    throw new RelationshipLimitException(nameof(limits.MaximumObjects));
                Accept(RelationshipRecords.Read(envelope));
            }
        }

        void Accept(T row)
        {
            foreach (var check in scope)
                if (!check.Allows(row)) return;
            if (predicate is not null && !predicate(row)) return;
            if (path.Read(row) is not { } id) return;
            budget.Add(row.Envelope!.EnvelopeCacheKey, id);
            consume(row, id);
        }
    }

    public void Dispose() => Interlocked.Exchange(ref _supplemental, null)?.Release();
}
