// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Queries;
using InterfaceDB.Repositories.Envelopes;

namespace InterfaceDB.Repositories.Relationships;

// A registration-bound input owns its physical keys, index slots and bounded materialization.
// No other endpoint receives those keys.
internal sealed class RelationshipInput<T>(
    RelationshipEndpoint<T> endpoint, string? version, RelationshipPath path,
    Expression<Func<T, bool>>? filter, OwnershipCheck[] scope, RelationshipOptions limits, long stamp) : IDisposable
    where T : class, IStoredContract<T>
{
    private List<ICommittedEnvelopeSnapshot<T>>? _snapshots;
    private IRelationshipSearchIndex<T>? _normal;
    private IRelationshipSearchIndex<T>? _keys;
    private RelationshipPublication<T>.Supplemental? _supplemental;
    private int _slot;
    private RelationshipFilter? _candidates;
    private IReadOnlyCollection<string>? _selected;
    private HashSet<object>? _selectedValues;
    private List<string>? _stale;
    internal bool NeedsRepair => _stale is not null;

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

    internal async ValueTask<bool> PrepareAsync(CancellationToken token, bool hashOnly = false)
    {
        if (endpoint.Remote is { } remote)
        {
            Estimate = new(RelationshipKeyAccess.AuthorizedSnapshot, scope.Length == 0 ? remote.Count : null, null, false);
            return true;
        }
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
        else if (scope.Length != 0 || hashOnly)
        {
            // A private store-wide index must never be built using a tenant's read grant.
            // A remote counterpart also precludes probing, so skip the private build.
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
        _selectedValues = slice.Values;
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
        if (endpoint.Remote is { } remote) remote.Read(Accept, token);
        else if (_snapshots is not null)
        {
            foreach (var snapshot in _snapshots)
            {
                token.ThrowIfCancellationRequested();
                Accept(snapshot.Materialize());
            }
        }
        else if (_selected is not null)
        {
            await foreach (var window in EnvelopeBatchEnumeration.ReadIndexedWindowsAsync(endpoint.Envelopes, _selected, token)
                .ConfigureAwait(false))
            {
                for (var i = 0; i < window.Rows.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var envelope = window.Rows[i] ?? throw new InvalidDataException("A relationship read returned an invalid envelope.");
                    Accept(RelationshipRecords.Read(envelope));
                }
                if (window.Incomplete) (_stale ??= []).AddRange(window.MissingKeys());
            }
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
            var id = path.Read(row);
            // Reuse the probe's key set. A residual predicate rejection or a different
            // ownership grant alone never makes a posting stale.
            if (_selectedValues is not null && (id is null || !_selectedValues.Contains(id)))
            {
                (_stale ??= []).Add(row.Envelope!.EnvelopeCacheKey);
                return;
            }
            if (id is null) return;
            budget.Add(row.Envelope!.EnvelopeCacheKey, id);
            consume(row, id);
        }
    }

    // Run only after both inputs and the caller's grant have been revalidated.
    // A concurrent writer supersedes this attempt and must never lose a replacement.
    internal async ValueTask RepairAsync(int attempt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_stale is not { } keys || !Valid) return;
        if (_normal is not null)
        {
            if (await endpoint.RepairRelationshipAsync(keys, stamp, attempt, token).ConfigureAwait(false) || !Valid) return;
            throw Unverified();
        }

        var owner = endpoint.Publication!;
        if (_supplemental is null ||
            !IndexRecovery.TryBegin(owner.IndexFactory ?? SearchIndexServices.Default, IndexRecoveryKind.Relationship, attempt))
            throw Unverified();
        if (!owner.TryBeginRepair(stamp, out var repair)) return;
        try
        {
            foreach (var key in keys) repair.InvalidateDerived(key);
            repair.Complete();
        }
        finally { repair.Dispose(); }

        // The private index reads the affected committed keys under its existing
        // budgets. An interrupted repair remains dirty for the next authorized read.
        if (endpoint.Capture() is not { } current) return;
        var repaired = await owner.GetSupplementalAsync(path, endpoint.Envelopes, current, limits, token).ConfigureAwait(false);
        if (repaired is null) return;
        repaired.Release();
        IndexRecovery.Recovered(IndexRecoveryKind.Relationship, keys.Count);

        static InvalidDataException Unverified() =>
            new("An indexed relationship candidate could not be verified against committed storage.");
    }

    public void Dispose() => Interlocked.Exchange(ref _supplemental, null)?.Release();
}
