// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Repositories.Synchronization;

namespace InterfaceDB.Engine.Indexes;

internal sealed partial class PlacedIndex<TSource, TEntry> : IPlacedIndex<TSource, TEntry>, IPlacementPreparation<TSource>, IDisposable
    where TSource : class, IStoredContract<TSource>
    where TEntry : class, IStoredContract<TEntry>, IPlacedIndexEntry
{
    private readonly PlacementPlan _plan;
    private readonly PlacementDefinition _definition;
    private readonly IndexPlacementOptions _options;
    private readonly PlacementDelivery? _delivery;
    private readonly bool _rebuild;
    private readonly PlacementProjection<TSource, TEntry> _projection;
    private readonly IRepository<TSource> _source;
    private readonly IRecordBatchReader<TSource> _reader;
    private readonly ISearchContext<TSource> _sourceContext;
    private readonly IRepository<TEntry> _entries;
    private readonly ISearchContext<TEntry> _entryContext;
    private readonly RelationshipEndpoint<TSource> _origin;
    private readonly RelationshipPublication<TSource>.Changes _changes;
    private readonly RelationshipEndpoint<TEntry>? _local;
    private readonly IRepositoryDeltaSource<TEntry>? _remote;
    private readonly string _owner;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private PlacementStamp? _current;
    private int _count;

    private IPlacementWorker? Parent => _plan.Owner(_definition.Source);
    public void Require(string property, QueryAccessOperation operation)
        => _projection.Require(_sourceContext, Parent, property, operation);

    internal PlacedIndex(PlacementPlan plan, PlacementDefinition definition, IRepository<TSource> source,
        IRepository<TEntry> entries, PlacementProjection<TSource, TEntry> projection, IndexPlacementOptions options,
        IndexStartupStrategy startup)
    {
        _plan = plan;
        _definition = definition;
        _options = options;
        _rebuild = startup == IndexStartupStrategy.Rebuild;
        _projection = projection;
        _owner = $"{definition.Name.Length}:{definition.Name}{definition.Source.Store.Length}:{definition.Source.Store}"
            + $"{typeof(TSource).FullName},{typeof(TSource).Assembly.GetName().Name}";
        _source = source;
        _entries = entries;
        if (source is not IRelationshipParticipant<TSource> participant || source is not IRecordBatchReader<TSource> reader
            || source is not ISearchContext<TSource> sourceContext || entries is not ISearchContext<TEntry> entryContext)
            throw new NotSupportedException("Placement requires isolated source reads and authorized repository endpoints.");
        _reader = reader;
        _sourceContext = sourceContext;
        _entryContext = entryContext;
        _origin = participant.Bind(definition.Source.Store);
        if (_origin.Publication is null) throw new NotSupportedException("A local source with commit publication is required.");

        if (options.Location is IndexLocation.Remote or IndexLocation.Synchronized)
        {
            if (entries is not IIndexPlacementHost host || !host.SupportsPlacement(options.Location)
                || entries is not IRepositoryDeltaSource<TEntry> remote)
                throw new NotSupportedException("The destination does not support this TCP search configuration.");
            _remote = remote;
        }
        else
        {
            if (entries is not IRelationshipParticipant<TEntry> target || entries.RepositoryType == ContractRepositoryType.Remote
                || (entries.RepositoryType == ContractRepositoryType.Memory) != (options.Location == IndexLocation.LocalMemory))
                throw new NotSupportedException("The local destination has a different storage type.");
            _local = target.Bind(definition.Target.Store);
            if (_local.Publication is null) throw new NotSupportedException("The destination needs commit publication.");
        }
        if (options.Consistency == IndexConsistency.Transactional) projection.ValidateTransactional();
        if (options.Consistency != IndexConsistency.Validated)
        {
            if (_origin.Publication.Coordinator is null)
                throw new NotSupportedException("This source cannot coordinate index writes.");
            _delivery = plan.Delivery(definition);
        }
        _changes = _origin.Publication.Follow();
    }

    ValueTask IPlacementPreparation<TSource>.StageAsync(IReadOnlyList<PlacementMutation<TSource>> changes,
        CancellationToken token) => StageAsync(changes, token);

    void IPlacementPreparation<TSource>.Decide(bool committed) => DecideStage(committed);

    public void Dispose()
    {
        _changes.Dispose();
        _refresh.Dispose();
    }

    public async ValueTask<IndexRefresh> SynchronizeAsync(CancellationToken cancellationToken = default)
    {
        IndexRefresh total = default;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var dependencies = await _plan.PrepareAsync(_definition, cancellationToken).ConfigureAwait(false);
                var receipt = await RefreshAsync(cancellationToken).ConfigureAwait(false);
                var work = receipt.Result;
                total = attempt == 0 ? work : new(total.FullValidation || work.FullValidation,
                    total.Examined + work.Examined, total.Saved + work.Saved, total.Deleted + work.Deleted);
                await PlacementPlan.VerifyAsync(dependencies, cancellationToken).ConfigureAwait(false);
                return Verified(total, attempt);
            }
            catch (IndexChangedException moved) when (moved.CanRecover)
            {
                if (!TryRecover(attempt, cancellationToken)) throw;
            }
        }
    }

    public async ValueTask<PlacementReceipt> RefreshAsync(CancellationToken token)
    {
        _projection.Authorize(_sourceContext, null);
        _entryContext.ValidateRead();
        // Avoid waiting behind a remote prepare when this read cannot yet succeed.
        if (_options.Consistency == IndexConsistency.Transactional && _origin.Publication!.Capture() is null) throw Moved();
        await _refresh.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_current is null)
            {
                await _source.InitializeAsync(token).ConfigureAwait(false);
                if (_local is not null) await _entries.InitializeAsync(token).ConfigureAwait(false);
            }
            var receipt = _delivery?.Journal.Capture();
            var stamp = _origin.Capture() ?? throw Moved();
            InvalidateUnverifiedView();
            var target = _local is null ? (long?)null : _local.Capture() ?? throw Moved();
            var prior = _current;
            var delta = _remote is null ? null :
                await _remote.ReadDeltaAsync(prior?.Cursor, [], token).ConfigureAwait(false);
            var cursor = delta?.Cursor;
            var full = prior is null || prior.Value.Target != target || delta is not null && Changed(delta);
            if (!full && prior!.Value.Source == stamp)
            {
                if (_remote is not null) VerifyLocal(stamp, target);
                if (receipt.HasValue) _delivery!.Journal.Acknowledge(receipt.Value);
                return new(this, prior.Value, default);
            }

            string[]? keys = full ? null : _changes.Pending(stamp);
            var work = new Repair(this, keys is null, prior is null && _rebuild);
            if (keys is null)
            {
                if (delta is { IsSnapshot: true })
                    foreach (var row in delta.Records) work.Include(row);
                else
                    await foreach (var row in _entries.QueryManyAsync(_ => true, token).ConfigureAwait(false))
                        work.Include(row);
                await foreach (var row in _source.QueryManyAsync(_ => true, token).ConfigureAwait(false))
                    work.Project(row);
            }
            else
            {
                // Bound expression depth, request size and physical reads independently.
                foreach (var window in keys.Chunk(32))
                    await foreach (var entry in _entries.SearchManyAsync(AnyKey(window), token).ConfigureAwait(false))
                        work.Include(entry);
                foreach (var window in keys.Chunk(1024))
                    foreach (var row in await _reader.GetByRecordIdsAsync(window, token).ConfigureAwait(false))
                        if (row is not null) work.Project(row);
            }
            VerifyLocal(stamp, target);
            // A failed or partial write must require full verification. Before the first write,
            // a busy source or cancellation can simply retry the same bounded dirty set.
            if (work.Wrote) _current = null;
            await work.ApplyAsync(token).ConfigureAwait(false);
            if (_remote is not null && work.Wrote)
            {
                var applied = await _remote.ReadDeltaAsync(cursor, [], token).ConfigureAwait(false);
                if (applied.IsSnapshot)
                {
                    // A new remote store may establish its first durable cursor on the first commit.
                    var verification = new Repair(this, true, false);
                    foreach (var entry in applied.Records) verification.Include(entry);
                    await foreach (var row in _source.QueryManyAsync(_ => true, token).ConfigureAwait(false))
                        verification.Project(row);
                    if (verification.Wrote) throw Moved();
                }
                else work.VerifyRemote(applied);
                cursor = applied.Cursor;
            }
            if (_local is not null)
            {
                var after = _local.Capture() ?? throw Moved();
                if (!work.Wrote && after != target) throw Moved(canRecover: true);
                target = after;
            }
            if (!_changes.Acknowledge(stamp)) throw Moved(canRecover: _origin.Capture().HasValue);
            _count = work.Total;
            _current = new PlacementStamp(stamp, target, cursor);
            if (receipt.HasValue) _delivery!.Journal.Acknowledge(receipt.Value);
            return new(this, _current.Value, work.Result);
        }
        finally { _refresh.Release(); }
    }

    private static bool Changed(RepositoryDelta<TEntry> delta)
        => delta.IsSnapshot || delta.Records.Count != 0 || delta.DeletedPhysicalKeys.Count != 0;

    private static IndexChangedException Moved(bool canRecover = false) => new() { CanRecover = canRecover };

    private void VerifyLocal(long source, long? target)
    {
        var current = _origin.Capture() ?? throw Moved();
        if ((_local is not null && (_local.Capture() ?? throw Moved()) != target) || current != source)
            throw Moved(canRecover: true);
    }

    private bool TryRecover(int attempt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return attempt == 0 && IndexRecovery.TryBegin(_sourceContext.SearchServices, IndexRecoveryKind.Placement);
    }

    private static TResult Verified<TResult>(TResult result, int attempt)
    {
        if (attempt != 0) IndexRecovery.Recovered(IndexRecoveryKind.Placement);
        return result;
    }

    private static Expression<Func<TEntry, bool>> AnyKey(string[] keys)
    {
        var row = Expression.Parameter(typeof(TEntry));
        var property = Expression.Property(row, typeof(IPlacedIndexEntry).GetProperty(nameof(IPlacedIndexEntry.SourceRecordId))!);
        Expression Build(int start, int length) => length == 1
            ? Expression.Equal(property, Expression.Constant(keys[start]))
            : Expression.OrElse(Build(start, length / 2), Build(start + length / 2, length - length / 2));
        return Expression.Lambda<Func<TEntry, bool>>(Build(0, keys.Length), row);
    }

    private sealed class Repair(PlacedIndex<TSource, TEntry> index, bool full, bool rebuild)
    {
        private readonly Dictionary<string, TEntry> _old = new(StringComparer.Ordinal);
        private readonly List<TEntry> _save = [];
        private int _examined;
        private int _added;
        internal int Total => full ? _examined : index._count + _added - _old.Count;
        internal bool Wrote => _save.Count != 0 || _old.Count != 0;
        internal IndexRefresh Result => new(full, _examined, _save.Count, _old.Count);

        internal void Include(TEntry entry)
        {
            if (_old.Count >= index._options.MaximumEntries) throw Limit();
            if (entry.IndexOwner != index._owner || string.IsNullOrEmpty(entry.SourceRecordId) ||
                !_old.TryAdd(entry.SourceRecordId, entry))
                throw new InvalidDataException("An index destination contains foreign or duplicate records.");
        }

        internal void Project(TSource row, string? key = null, long revision = 0)
        {
            if (++_examined > index._options.MaximumEntries) throw Limit();
            var entry = key is null ? index._projection.Create(row, index._owner)
                : index._projection.Create(row, index._owner, key, revision);
            if (_old.Remove(entry.SourceRecordId, out var existing))
            {
                if (!rebuild && index._projection.Matches(existing, entry)) return;
                StoredContractEnvelopeAccessor<TEntry>.SetEnvelope(entry, existing.Envelope!);
            }
            else _added++;
            _save.Add(entry);
        }

        internal async ValueTask ApplyAsync(CancellationToken token)
        {
            if (Total > index._options.MaximumEntries) throw Limit();
            foreach (var batch in _save.Chunk(256))
            {
                var written = await index._entries.SaveManyAsync(batch, token).ConfigureAwait(false);
                if (written.Count != batch.Length) throw Moved();
            }
            foreach (var orphan in _old.Values)
                if (!await index._entries.DeleteAsync(orphan, token).ConfigureAwait(false)) throw Moved();
        }

        internal void VerifyRemote(RepositoryDelta<TEntry> applied)
        {
            if (applied.Records.Count != _save.Count || applied.DeletedPhysicalKeys.Count != _old.Count)
                throw Moved();
            var expected = _save.ToDictionary(row => row.SourceRecordId, StringComparer.Ordinal);
            foreach (var entry in applied.Records)
                if (!expected.Remove(entry.SourceRecordId, out var row) || !index._projection.Matches(row, entry))
                    throw Moved();
            if (_old.Count > 0 && !_old.Values.Select(row => row.Envelope!.EnvelopeCacheKey)
                    .ToHashSet(StringComparer.Ordinal).SetEquals(applied.DeletedPhysicalKeys)) throw Moved();
        }

        private static InvalidOperationException Limit() => new("Index placement exceeds MaximumEntries.");
    }
}
