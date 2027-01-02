// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;

namespace InterfaceDB.Engine.Indexes;

internal sealed partial class PlacedIndex<TSource, TEntry>
{
    public async ValueTask<IReadOnlyList<TSource>> SearchAsync(Expression<Func<TEntry, bool>> predicate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        SearchIndexMetadata.ValidateFilter<TEntry, TEntry>(predicate);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                _projection.Authorize(_sourceContext, Parent, predicate);
                _entryContext.ValidateFilter(predicate);
                var dependencies = await _plan.PrepareAsync(_definition, cancellationToken).ConfigureAwait(false);
                var receipt = await RefreshAsync(cancellationToken).ConfigureAwait(false);
                var hits = new List<TEntry>();
                await foreach (var entry in _entries.SearchManyAsync(predicate, cancellationToken).ConfigureAwait(false))
                {
                    CheckBound(hits.Count);
                    hits.Add(entry);
                }
                var result = await ReadAsync(hits, static e => e, static (_, row) => row, receipt.Stamp, dependencies, cancellationToken).ConfigureAwait(false);
                return Verified(result, attempt);
            }
            catch (IndexChangedException moved) when (moved.CanRecover)
            {
                if (!TryRecover(attempt, cancellationToken)) throw;
            }
        }
    }

    public async ValueTask<IReadOnlyList<IMultiIndexResult<TSource>>> SearchIndexesAsync(MultiIndexQuery<TEntry> query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                _projection.Authorize(_sourceContext, Parent, query: query);
                _entryContext.ValidateSearch(query);
                if (_entries is not IMultiIndexSource<TEntry> search) throw new NotSupportedException("Multi-index search is unavailable.");
                var dependencies = await _plan.PrepareAsync(_definition, cancellationToken).ConfigureAwait(false);
                var receipt = await RefreshAsync(cancellationToken).ConfigureAwait(false);
                var hits = new List<IMultiIndexResult<TEntry>>();
                await foreach (var hit in search.SearchIndexesAsync(query, cancellationToken).ConfigureAwait(false))
                {
                    CheckBound(hits.Count);
                    hits.Add(hit);
                }
                var result = await ReadAsync<IMultiIndexResult<TEntry>, IMultiIndexResult<TSource>>(hits, static h => h.Entity,
                    static (h, row) => new IndexResult<TSource>(row, h.Matches, h.Rank, h.Score),
                    receipt.Stamp, dependencies, cancellationToken).ConfigureAwait(false);
                return Verified(result, attempt);
            }
            catch (IndexChangedException moved) when (moved.CanRecover && query.Execution is null)
            {
                if (!TryRecover(attempt, cancellationToken)) throw;
            }
        }
    }

    private void CheckBound(int count)
    {
        if (count >= _options.MaximumResults) throw new InvalidOperationException("Index query exceeds MaximumResults.");
    }

    // No result escapes until the complete batch and both generations have been checked.
    private async ValueTask<TResult[]> ReadAsync<THit, TResult>(List<THit> hits, Func<THit, TEntry> get,
        Func<THit, TSource, TResult> convert, PlacementStamp stamp, List<PlacementReceipt>? dependencies, CancellationToken token)
    {
        var results = new TResult[hits.Count];
        for (var start = 0; start < hits.Count; start += 1024)
        {
            var keys = new string[Math.Min(1024, hits.Count - start)];
            for (var i = 0; i < keys.Length; i++)
            {
                var entry = get(hits[start + i]);
                if (entry.IndexOwner != _owner || string.IsNullOrEmpty(entry.SourceRecordId))
                    throw new InvalidDataException("An index destination returned an invalid or foreign record.");
                keys[i] = entry.SourceRecordId;
            }
            var rows = await _reader.GetByRecordIdsAsync(keys, token).ConfigureAwait(false);
            for (var i = 0; i < keys.Length; i++)
            {
                var hit = hits[start + i];
                var entry = get(hit);
                if (rows[i] is not { Envelope: { } envelope } row ||
                    envelope.EnvelopeCacheKey != keys[i] || envelope.RevisionTimestampUtcMicroseconds != entry.SourceRevision ||
                    !_projection.MatchesSource(entry, row))
                {
                    // A concurrent write will supply its own change set. A discrepancy
                    // in an otherwise current view needs authoritative reconciliation.
                    await PlacementPlan.VerifyAsync(dependencies, token).ConfigureAwait(false);
                    await VerifyAsync(stamp, token).ConfigureAwait(false);
                    Volatile.Write(ref _validationRequired, true);
                    throw Moved(canRecover: true);
                }
                results[start + i] = convert(hit, row);
            }
        }
        await PlacementPlan.VerifyAsync(dependencies, token).ConfigureAwait(false);
        await VerifyAsync(stamp, token).ConfigureAwait(false);
        return results;
    }

    public async ValueTask VerifyAsync(PlacementStamp stamp, CancellationToken token)
    {
        if (_remote is not null && Changed(await _remote.ReadDeltaAsync(stamp.Cursor, [], token).ConfigureAwait(false)))
            throw Moved(canRecover: true);
        VerifyLocal(stamp.Source, stamp.Target);
        token.ThrowIfCancellationRequested();
    }
}
