using Idb.Libraries.Implementation.Indexes;
using Idb.Transport.Repositories;

namespace Idb.Transport;

/// <summary>One executor per host alias. The existing exclusive scope lease is also
/// the writer lock for its indexes. Only completed, idle directories are cached.</summary>
internal sealed class TcpQueryExecutor<T>(ITcpQueryValidator<T> validator, Func<string, byte[], SearchRow<T>> decode,
    Func<ReadOnlyMemory<byte>, long>? readRevision, SearchIndexDefinition[] definitions, TcpSearchOptions options,
    ITcpSearchFields? view = null, TcpSearchIndexCheckpoints? checkpoints = null,
    bool currentChangeBatches = false)
    : ITcpQueryExecutor where T : class
{
    private readonly Lock _gate = new();
    private SearchIndexWriteBehind? _writer;
    // Remember recent failed scopes within the same bound as idle indexes. An eviction
    // only permits a future attempt with full validation, just like a host restart.
    private readonly OrderedDictionary<string, bool>? _rebuild = checkpoints is null ? null : new(StringComparer.Ordinal);
    // This executor is bound to a single alias, contract and view. Only the host-approved
    // data scope owns an index. The current lease supplies authorization and proofs.
    private readonly Dictionary<string, SearchPartition<T>> _idle = new(StringComparer.Ordinal);

    public ITcpSearchSession Open(IRepositoryRevisionSession store, ITcpRecordSession? records, DataAccessScope scope,
        TransportLimits limits) => new Session(this, validator, new SearchSource(store, records, readRevision, currentChangeBatches), scope.Identity, limits);

    private void Discard(string scope)
    {
        SearchPartition<T>? invalid;
        lock (_gate)
        {
            _idle.Remove(scope, out invalid);
            if (_rebuild is not null)
            {
                _rebuild.Remove(scope);
                if (_rebuild.Count == options.MaximumCachedPartitions) _rebuild.RemoveAt(0);
                _rebuild.Add(scope, true);
            }
        }
        invalid?.Dispose();
    }

    private SearchPartition<T> Take(string scope)
    {
        SearchPartition<T>? index;
        lock (_gate) _idle.Remove(scope, out index);
        if (index is null) return new(definitions, options, decode, view);
        if (checkpoints is not null) index.SetIdle(false);
        return index;
    }

    private void Return(string scope, SearchPartition<T> index)
    {
        SearchPartition<T>? evicted = null;
        var dirty = checkpoints is not null && index.SetIdle(true);
        lock (_gate)
        {
            if (_idle.Count >= options.MaximumCachedPartitions)
                _idle.Remove(_idle.Keys.First(), out evicted);
            _idle.Add(scope, index);
            if (dirty)
            {
                _writer ??= new SearchIndexWriteBehind(checkpoints!.Settings.WriteBehindInterval,
                    SaveIdleAsync, checkpoints.WriteFailed);
                _writer.Signal();
            }
        }
        evicted?.Dispose();
    }

    private async ValueTask<SearchResult?> SearchAsync(ServerSearch<T> query, string scope,
        SearchSource source, TransportLimits limits, CancellationToken token)
    {
        // Transient views build just the requested fields. Only stable indexes
        // can have a change cursor and enter the bounded idle directory.
        var index = query.ProjectedIndexes is { } selected
            ? new SearchPartition<T>(selected, options, decode, view)
            : Take(scope);
        var retained = false;
        try
        {
            if (checkpoints is not null)
            {
                bool restore;
                lock (_gate) restore = !_rebuild!.ContainsKey(scope);
                await index.PrepareAsync(checkpoints, scope, limits, restore, token).ConfigureAwait(false);
            }
            var result = await index.EvaluateAsync(query, source, limits, token).ConfigureAwait(false);
            if (index.Reusable)
            {
                Return(scope, index);
                retained = true;
            }
            return result;
        }
        catch (SearchSemanticsMismatchException) { return null; }
        catch (Exception error) when (checkpoints is not null && error is not OperationCanceledException)
        {
            Discard(scope);
            throw;
        }
        finally { if (!retained) index.Dispose(); }
    }

    private async ValueTask SaveIdleAsync()
    {
        KeyValuePair<string, SearchPartition<T>>[] idle;
        lock (_gate) idle = [.. _idle];
        foreach (var (scope, index) in idle)
        {
            try
            {
                if (!await index.SaveIfIdleAsync(checkpoints!).ConfigureAwait(false)) continue;
                lock (_gate)
                    if (_idle.TryGetValue(scope, out var owner) && ReferenceEquals(owner, index))
                        _rebuild!.Remove(scope);
            }
            catch (Exception error) { checkpoints!.WriteFailed(error); }
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (_writer is { } writer)
        {
            await writer.DisposeAsync().ConfigureAwait(false);
            await SaveIdleAsync().ConfigureAwait(false);
        }
        lock (_gate)
        {
            foreach (var index in _idle.Values) index.Dispose();
            _idle.Clear();
        }
    }

    private sealed class Session(TcpQueryExecutor<T> executor, ITcpQueryValidator<T> validator,
        SearchSource source, string scope, TransportLimits limits) : ITcpSearchSession
    {
        private SearchResult? _result;
        public void Reset() => _result = null;

        public async ValueTask<EncodedStoreResponse> ReadAsync(EncodedStoreRequest request, CancellationToken token)
        {
            if (request.AfterKey is null)
            {
                Reset();
                ServerSearch<T> query;
                try { query = validator.Read(request.Payload!); }
                catch (SearchSemanticsMismatchException) { return new(); }
                _result = await executor.SearchAsync(query, scope, source, limits, token).ConfigureAwait(false);
                if (_result is null) return new();
            }
            if (_result is null || _result.Cursor != request.AfterKey)
                throw new RemoteStoreException(RemoteErrorCode.InvalidRequest, "Invalid search continuation.");
            try
            {
                var page = await _result.ReadAsync(source, request.PageSize, limits, token).ConfigureAwait(false);
                if (page.NextAfterKey is null) Reset();
                return page;
            }
            catch
            {
                // A missing or stale candidate invalidates this scope's cursor as well.
                executor.Discard(scope);
                Reset();
                throw;
            }
        }
    }
}

/// <summary>Adapt the already scoped store or the approved record view. Internal
/// reads are shape-checked just as they would be on a separate TCP request.</summary>
internal sealed class SearchSource(IRepositoryRevisionSession store, ITcpRecordSearch? view,
    Func<ReadOnlyMemory<byte>, long>? readRevision, bool currentChangeBatches = false) : IEncodedEnvelopeStore
{
    internal bool CanBatchChanges => currentChangeBatches && view is null
        && (Capabilities & EncodedStoreCapabilities.GetMany) != 0;
    internal bool Projected => view is not null;
    internal ValueTask<long> ReadCommittedFloorAsync(CancellationToken token) => store.ReadCommittedFloorAsync(token);

    internal EncodedRecord PrepareMatch(EncodedRecord record, RepositoryKeyDirectory.Entry entry)
    {
        if (record.Payload.Length != entry.Bytes || view is null && readRevision?.Invoke(record.Payload) != entry.Revision)
            throw new InvalidDataException("A search result changed under its lease.");
        return view is null ? record : view.SignMatch(record, entry.Revision);
    }
    public EncodedStoreCapabilities Capabilities => store.Capabilities;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken cancellationToken)
    {
        var page = view is null ? await store.ExecuteAsync(request, cancellationToken).ConfigureAwait(false)
            : await view.ReadCandidatesAsync(request, cancellationToken).ConfigureAwait(false);
        TransportValidation.Response(request, page);
        return page;
    }

    internal async ValueTask<EncodedRecord[]> ReadManyAsync(string[] keys, CancellationToken token)
    {
        try
        {
            var result = await ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany, Keys = keys }, token)
                .ConfigureAwait(false);
            return result.Records!;
        }
        catch (RemoteStoreException ex) when (keys.Length > 1 && ex.Code == RemoteErrorCode.LimitExceeded)
        {
            // Physical keys can be longer than the scoped keys used to size the page.
            var middle = keys.Length / 2;
            var left = await ReadManyAsync(keys[..middle], token).ConfigureAwait(false);
            var right = await ReadManyAsync(keys[middle..], token).ConfigureAwait(false);
            return [.. left, .. right];
        }
    }
}

internal readonly record struct SearchHit(string Key, RepositoryKeyDirectory.Entry Entry, EncodedRecord? View);

/// <summary>A lease-local list of references or approved projected views.
/// Only the current response page holds plain storage envelopes.</summary>
internal sealed class SearchResult(List<SearchHit> hits, byte[]? clock)
{
    private int _next;
    internal string? Cursor => _next == 0 ? null : hits[_next - 1].Key;

    internal async ValueTask<EncodedStoreResponse> ReadAsync(SearchSource source, int size, TransportLimits limits,
        CancellationToken token)
    {
        var first = _next == 0;
        var budget = limits.MaximumFrameBytes - TransportValidation.FrameOverheadReserve - limits.MaximumKeyBytes;
        var end = _next;
        while (end < hits.Count && end - _next < size)
        {
            var hit = hits[end];
            var cost = hit.Entry.Bytes + TcpSearchProtocol.Utf8.GetByteCount(hit.Key) + TransportValidation.RecordOverheadReserve;
            if (cost > budget)
            {
                if (end == _next) throw new RemoteStoreException(RemoteErrorCode.LimitExceeded, "Search item exceeds frame limit.");
                break;
            }
            budget -= cost;
            end++;
        }
        var output = new EncodedRecord[end - _next];
        int offset = 0;
        while (_next < end)
        {
            token.ThrowIfCancellationRequested();
            // A new or changed view was already read in this lease. Fetch only the
            // gaps from storage, in order, and sign against the current identity.
            if (hits[_next].View is { } match)
            {
                output[offset++] = source.PrepareMatch(match, hits[_next++].Entry);
                continue;
            }
            var count = Math.Min(end - _next, limits.MaximumBatchItems);
            if (source.Projected)
                for (int i = 1; i < count; i++)
                    if (hits[_next + i].View is not null) { count = i; break; }
            var keys = new string[count];
            for (int i = 0; i < keys.Length; i++) keys[i] = hits[_next + i].Key;
            var batch = await source.ReadManyAsync(keys, token).ConfigureAwait(false);
            if (batch.Length != keys.Length) throw new InvalidDataException("A search result disappeared under its lease.");
            Dictionary<string, EncodedRecord>? unordered = null;
            for (int i = 0; i < keys.Length; i++)
            {
                var hit = hits[_next++];
                var row = batch[i].Key == hit.Key ? batch[i] :
                    (unordered ??= batch.ToDictionary(r => r.Key, StringComparer.Ordinal))[hit.Key];
                output[offset++] = source.PrepareMatch(row, hit.Entry);
            }
        }
        return new() { Found = true, Payload = first ? clock : null, Records = output,
            NextAfterKey = _next == hits.Count ? null : Cursor };
    }
}
