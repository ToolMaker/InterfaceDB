// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Networking.Tcp.Search;

/// <summary>One executor per host alias. Matching committed views can evaluate
/// the same published scalar index concurrently. Refresh is exclusive per scope.
/// Each result retains its own storage view for payload I/O and paging.</summary>
internal sealed class TcpQueryExecutor<T>(ITcpQueryValidator<T> validator, Func<string, byte[], SearchRow<T>> decode,
    Func<ReadOnlyMemory<byte>, long>? readRevision, SearchIndexDefinition[] definitions, TcpSearchOptions options,
    ITcpSearchFields? view = null, TcpSearchIndexCheckpoints? checkpoints = null,
    bool currentChangeBatches = false, IQueryAccessPolicy? dataPolicy = null)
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

    private sealed class Planner
    {
        internal readonly SemaphoreSlim Turn = new(1, 1);
        internal int Users;
        internal bool DiscardOnRelease;
        internal SearchPartition<T>? Index;
        private readonly Lock _pins = new();
        private int _readers;
        private TaskCompletionSource? _drain;

        // Pin and Drain run with Turn held. Unpin never needs Turn. A refresh
        // blocks new pins only while the existing candidate lists finish.
        internal void Pin() { lock (_pins) _readers++; }

        internal void Unpin()
        {
            lock (_pins)
            {
                if (--_readers != 0) return;
                _drain?.TrySetResult();
                _drain = null;
            }
        }

        internal Task DrainAsync(CancellationToken token)
        {
            lock (_pins)
                return _readers == 0 ? Task.CompletedTask
                    : (_drain ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(token);
        }
    }
    private readonly Dictionary<string, Planner> _planners = new(StringComparer.Ordinal);

    public ITcpSearchSession Open(IRepositoryRevisionSession store, ITcpRecordSession? records, DataAccessScope scope,
        TransportLimits limits) => new Session(this, validator, new SearchSource(store, records, readRevision, currentChangeBatches), scope.Identity, limits,
            options.MaximumCachedPartitions > 0, options.IndexRecoveryPolicy);

    private void Discard(string scope)
    {
        SearchPartition<T>? invalid;
        lock (_gate)
        {
            _idle.Remove(scope, out invalid);
            // A peer can hold the failed partition while a result page is read.
            // Existing pins may finish, but the last user must not cache it again.
            if (_planners.TryGetValue(scope, out var active)) active.DiscardOnRelease = true;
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

    // The last planner user transfers ownership to the idle cache under _gate.
    // Evicted indexes are disposed outside the lock.
    private SearchPartition<T>? ReturnLocked(string scope, SearchPartition<T> index)
    {
        SearchPartition<T>? evicted = null;
        if (_idle.Count >= options.MaximumCachedPartitions)
            _idle.Remove(_idle.Keys.First(), out evicted);
        _idle.Add(scope, index);
        if (checkpoints is not null && index.SetIdle(true))
        {
            _writer ??= new SearchIndexWriteBehind(checkpoints.Settings.WriteBehindInterval,
                SaveIdleAsync, checkpoints.WriteFailed);
            _writer.Signal();
        }
        return evicted;
    }

    private async ValueTask<SearchResult?> SearchAsync(ServerSearch<T> query, string scope,
        SearchSource source, TransportLimits limits, CancellationToken token, StaleSearchReferenceException? recovery = null)
    {
        if (query.ProjectedIndexes is not null || options.MaximumCachedPartitions == 0)
            return await CapturePrivateAsync(query, source, limits, token).ConfigureAwait(false);

        var started = TcpPhaseTrace.Log.Start();
        Planner planner;
        lock (_gate)
        {
            if (!_planners.TryGetValue(scope, out planner!)) _planners.Add(scope, planner = new());
            planner.Users++;
        }
        bool held = false;
        SearchPartition<T>? borrowed = null;
        RepositoryKeyDirectory.Position? version = null;
        long wait = 0;
        try
        {
            await planner.Turn.WaitAsync(token).ConfigureAwait(false);
            held = true;
            if (started != 0) wait = Stopwatch.GetElapsedTime(started).Ticks;
            var index = planner.Index ??= Take(scope);
            // A peer may have published a different generation after Discard. Keep
            // that publication intact and verify this lease's snapshot in isolation.
            if (recovery is not null && index.Reusable)
            {
                held = false;
                planner.Turn.Release();
                return await CapturePrivateAsync(query, source, limits, token, recovery).ConfigureAwait(false);
            }
            SearchPartition<T>.Observation? observed = null;
            if (index.PublishedAt(limits) is { } position)
            {
                // Only immutable metadata leaves the pin. Store I/O, including
                // cursor observation, must never delay publication by a peer.
                planner.Pin();
                held = false;
                planner.Turn.Release();
                borrowed = index;
                version = position;
                SearchPartition<T>.Selection? selection;
                HashSet<string>? planned;
                try { selection = index.Select(query, token, out planned); }
                finally { planner.Unpin(); }
                observed = await SearchPartition<T>.ObserveAsync(position, source, limits, token).ConfigureAwait(false);
                if (selection is not null && observed is { Window: { Reset: false, Keys.Count: 0 } same } snapshot
                    && same.Cursor == position.Cursor)
                {
                    if (started != 0) TcpPhaseTrace.Log.SearchIndexWait(wait);
                    return selection.Read(options, query, limits, snapshot, token);
                }
                var reacquire = TcpPhaseTrace.Log.Start();
                await planner.Turn.WaitAsync(token).ConfigureAwait(false);
                held = true;
                if (reacquire != 0) wait += Stopwatch.GetElapsedTime(reacquire).Ticks;

                var published = planner.Index?.PublishedAt(limits);
                if (observed is { Window: { Reset: false } window } current && published is { } active
                    && active.Cursor == window.Cursor
                    && (active.Cursor != position.Cursor || window.Keys.Count == 0))
                {
                    // Another search may already have refreshed to precisely our
                    // store view. Capture matches against the whole generation.
                    if (active != position || !ReferenceEquals(index, planner.Index)) planned = null;
                    borrowed = index = planner.Index!;
                    version = active;
                    planner.Pin();
                    held = false;
                    planner.Turn.Release();
                    try
                    {
                        if (started != 0) TcpPhaseTrace.Log.SearchIndexWait(wait);
                        return index.ReadPublished(query, limits, current, token, planned);
                    }
                    finally { planner.Unpin(); }
                }

                borrowed = null;
                if (published != position || !ReferenceEquals(index, planner.Index))
                {
                    // The pinned store view straddled publication. It can still
                    // answer its own query, but may not rewind a newer directory.
                    held = false;
                    planner.Turn.Release();
                    if (started != 0) TcpPhaseTrace.Log.SearchIndexWait(wait);
                    return await CapturePrivateAsync(query, source, limits, token).ConfigureAwait(false);
                }
            }

            var drain = TcpPhaseTrace.Log.Start();
            await planner.DrainAsync(token).ConfigureAwait(false);
            if (drain != 0) wait += Stopwatch.GetElapsedTime(drain).Ticks;
            if (started != 0) TcpPhaseTrace.Log.SearchIndexWait(wait);
            planner.Index = null;
            try
            {
                if (checkpoints is not null)
                {
                    bool restore;
                    lock (_gate) restore = recovery is null && !_rebuild!.ContainsKey(scope);
                    await index.PrepareAsync(checkpoints, scope, limits, restore, token).ConfigureAwait(false);
                }
                var result = await index.EvaluateAsync(query, source, limits, token, observed, recovery).ConfigureAwait(false);
                if (index.Reusable) planner.Index = index;
                return result;
            }
            catch (Exception error) when (checkpoints is not null
                && error is not OperationCanceledException and not SearchSemanticsMismatchException)
            {
                Discard(scope);
                throw;
            }
            finally { if (planner.Index is null) index.Dispose(); }
        }
        catch (SearchSemanticsMismatchException) { return null; }
        catch (Exception ex) when (borrowed is not null && ex is not OperationCanceledException)
        {
            // A failed metadata check poisons the observed generation even for
            // a miss. Never invalidate an independent, newer publication.
            if (!held)
            {
                await planner.Turn.WaitAsync().ConfigureAwait(false);
                held = true;
            }
            if (ReferenceEquals(borrowed, planner.Index) && borrowed.PublishedAt(limits) == version)
            {
                await planner.DrainAsync(default).ConfigureAwait(false);
                planner.Index = null;
                borrowed.Dispose();
                if (checkpoints is not null) Discard(scope);
            }
            throw;
        }
        finally
        {
            if (held) planner.Turn.Release();
            SearchPartition<T>? evicted = null;
            lock (_gate)
            {
                if (--planner.Users == 0)
                {
                    _planners.Remove(scope);
                    planner.Turn.Dispose();
                    if (planner.Index is { } index)
                        evicted = index.Reusable && !planner.DiscardOnRelease ? ReturnLocked(scope, index) : index;
                }
            }
            evicted?.Dispose();
        }
    }

    private async ValueTask<SearchResult?> CapturePrivateAsync(ServerSearch<T> query,
        SearchSource source, TransportLimits limits, CancellationToken token, StaleSearchReferenceException? recovery = null)
    {
        using var index = new SearchPartition<T>(query.ProjectedIndexes ?? definitions,
            options.MaximumCachedPartitions == 0 ? options : options with { MaximumCachedPartitions = 0, LocalIndex = null },
            decode, view);
        try { return await index.EvaluateAsync(query, source, limits, token, recovery: recovery).ConfigureAwait(false); }
        catch (SearchSemanticsMismatchException) { return null; }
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

    private void Authorize(string[]? paths, DataAccessContext? context, string scope)
    {
        var additional = options.QueryAccessPolicy;
        if (dataPolicy is null && additional is null) return;
        if (context is null || paths is not { Length: > 0 }) throw new UnauthorizedAccessException();
        var account = context.Identity?.SecurityIdentity;
        QueryIdentity? identity = account is null ? null : new(account.Authority, account.UserId, account.Memberships);
        if (dataPolicy is not null) Check(dataPolicy);
        if (additional is not null && !ReferenceEquals(additional, dataPolicy)) Check(additional);

        void Check(IQueryAccessPolicy policy)
        {
            QueryAccess<T>.CheckPaths(policy, context.StoreAlias, typeof(T), paths, scope, identity);
            if (policy is IPropertyAccessPolicy properties)
                QueryAccess<T>.Read(properties, context.StoreAlias, typeof(T), scope, identity,
                    view is null ? null : view.IsVisible);
        }
    }

    private sealed class Session(TcpQueryExecutor<T> executor, ITcpQueryValidator<T> validator,
        SearchSource source, string scope, TransportLimits limits, bool canRetain, IIndexRecoveryPolicy? recoveryPolicy) : ITcpSearchSession
    {
        private SearchResult? _result;
        private string[]? _fields;
        public void Reset()
        {
            _result = null;
            _fields = null;
        }

        public async ValueTask<EncodedStoreResponse> ReadAsync(EncodedStoreRequest request, CancellationToken token,
            DataAccessContext? context = null)
        {
            ServerSearch<T>? query = null;
            if (request.AfterKey is null)
            {
                Reset();
                try { query = validator.Read(request.Payload!); }
                catch (SearchSemanticsMismatchException) { return new(); }
                _fields = query.AccessFields;
            }

            StaleSearchReferenceException? recovery = null;
            while (true)
            {
                executor.Authorize(_fields, context, scope);
                if (query is null && (_result is null || _result.Cursor != request.AfterKey))
                    throw new RemoteStoreException(RemoteErrorCode.InvalidRequest, "Invalid search continuation.");
                try
                {
                    if (query is not null)
                    {
                        var started = TcpPhaseTrace.Log.Start();
                        _result = await executor.SearchAsync(query, scope, source, limits, token, recovery).ConfigureAwait(false);
                        if (started != 0) TcpPhaseTrace.Log.SearchIndex(Stopwatch.GetElapsedTime(started).Ticks);
                        if (_result is null) return new();
                    }
                    var page = await _result!.ReadAsync(source, request.PageSize, limits, token).ConfigureAwait(false);
                    if (page.NextAfterKey is null) Reset();
                    if (recovery is not null) IndexRecovery.Recovered(IndexRecoveryKind.Remote);
                    return page;
                }
                catch (StaleSearchReferenceException stale)
                {
                    executor.Discard(scope);
                    Reset();
                    // Do not mix generations once a page has left this session.
                    if (recovery is not null || query is null || query.ProjectedIndexes is not null || !canRetain)
                        throw new InvalidDataException(stale.Message);
                    await stale.ConfirmAsync(source, token).ConfigureAwait(false);
                    if (!IndexRecovery.TryBeginWithPolicy(recoveryPolicy, IndexRecoveryKind.Remote))
                        throw new InvalidDataException(stale.Message);
                    _fields = query.AccessFields;
                    recovery = stale;
                }
                catch
                {
                    if (_result is not null) executor.Discard(scope);
                    Reset();
                    throw;
                }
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
        if (view is not null && record.Payload.Length == entry.Bytes)
            return view.SignMatch(record, entry.Revision);
        var revision = view is null ? readRevision?.Invoke(record.Payload)
            : TcpRecordProtocol.Reference(record.Key, record.Payload).Revision;
        if (revision > entry.Revision) throw new StaleSearchReferenceException(record, revision.Value);
        if (record.Payload.Length != entry.Bytes || revision != entry.Revision)
            throw new InvalidDataException("A search result changed under its lease.");
        return record;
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
        var started = TcpPhaseTrace.Log.Start();
        long fetching = 0;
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
            var beforeFetch = started == 0 ? 0 : Stopwatch.GetTimestamp();
            var batch = await source.ReadManyAsync(keys, token).ConfigureAwait(false);
            if (started != 0) fetching += Stopwatch.GetTimestamp() - beforeFetch;
            if (batch.Length != keys.Length) throw new StaleSearchReferenceException(keys, batch);
            Dictionary<string, EncodedRecord>? unordered = null;
            for (int i = 0; i < keys.Length; i++)
            {
                var hit = hits[_next++];
                var row = batch[i].Key == hit.Key ? batch[i] :
                    (unordered ??= batch.ToDictionary(r => r.Key, StringComparer.Ordinal))[hit.Key];
                output[offset++] = source.PrepareMatch(row, hit.Entry);
            }
        }
        var page = new EncodedStoreResponse { Found = true, Payload = first ? clock : null, Records = output,
            NextAfterKey = _next == hits.Count ? null : Cursor };
        if (started != 0)
        {
            var total = Stopwatch.GetElapsedTime(started).Ticks;
            var payload = Stopwatch.GetElapsedTime(0, fetching).Ticks;
            TcpPhaseTrace.Log.SearchPage(payload, total - payload);
        }
        return page;
    }
}
