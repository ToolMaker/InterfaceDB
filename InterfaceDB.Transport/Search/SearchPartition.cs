// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Queries;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;

namespace InterfaceDB.Networking.Tcp.Search;

/// <summary>Per-scope physical keys, revisions and searchable scalar values. No
/// principal, credential, live session, entity, encoded payload or query is retained.</summary>
internal sealed partial class SearchPartition<T> : IDisposable where T : class
{
    // Small change sets are cheaper to refresh with bounded point reads.
    private const int MinimumChangeBatch = 32;
    private readonly RepositoryKeyDirectory _directory = new();
    private readonly ITypedSearchIndex<T> _index;
    private readonly Dictionary<string, int> _nullTextCounts = new(StringComparer.Ordinal);
    private readonly SearchIndexDefinition[] _definitions;
    private readonly SearchScalarSlots<T> _slots;
    private readonly TcpSearchOptions _options;
    private readonly Func<string, byte[], SearchRow<T>> _decode;
    private readonly Func<ReadOnlyMemory<byte>, object?[]>? _readScalars;
    // One bounded set of immutable scalar handles per published scope. Only
    // metadata is retained, never result payloads, predicates or grants.
    internal readonly record struct Candidate(string Key, SearchScalarRow Row, RepositoryKeyDirectory.Entry Entry);
    private Selection? _candidates;
    private int _largestPayload;
    internal bool Reusable { get; private set; }

    internal SearchPartition(SearchIndexDefinition[] definitions, TcpSearchOptions options,
        Func<string, byte[], SearchRow<T>> decode, ITcpSearchFields? view = null)
    {
        _readScalars = view?.BindScalarReader(definitions.Select(field => field.Path).ToArray());
        _definitions = definitions;
        var services = new SearchIndexServices(options.IndexFactory, options.IndexRepositoryFactory,
            RecoveryPolicy: options.IndexRecoveryPolicy, Statistics: options.IndexStatistics, Stores: options.RuntimeStores);
        _index = services.Create<T>(SearchQueryPlannerOptions.MetadataOnly, definitions.Select(TrackNullableText).ToArray());
        _slots = new(definitions);
        _options = options;
        if (options.LocalIndex is not null) _snapshotGate = new();
        _decode = decode;
    }

    // Reuse each index getter's value. No second pass over the dataset or
    // second getter invocation is needed to preserve instance Equals semantics.
    private SearchIndexDefinition TrackNullableText(SearchIndexDefinition field)
        => field.ValueType != typeof(string) ? field : field with
        {
            Getter = row =>
            {
                var value = field.Getter(row);
                if (value is null) _nullTextCounts[field.Path] = _nullTextCounts.GetValueOrDefault(field.Path) + 1;
                return value;
            }
        };

    private void PrepareChange(string key, bool retainEntries)
    {
        if (_nullTextCounts.Count > 0 && _index.GetValues(key) is { } previous)
            for (int i = 0; i < previous.Length; i++)
            {
                var field = _definitions[i];
                if (previous[i] is not null || field.ValueType != typeof(string)) continue;
                if (--_nullTextCounts[field.Path] == 0) _nullTextCounts.Remove(field.Path);
            }
        // The scalar store compares each normalized value with its old slot. Leaving
        // the row available lets it skip unrelated indexes on a replacement.
        if (!retainEntries) _index.Remove(key);
    }

    internal RepositoryKeyDirectory.Position? PublishedAt(TransportLimits limits)
        => Reusable ? _directory.PublishedAt(limits) : null;

    internal readonly record struct Observation(byte[]? Clock, long Floor, RepositoryChangeWindow? Window);

    // All I/O uses this caller's own authorized store view. No reference to the
    // mutable directory, index, cached projection or a different session escapes.
    internal static async ValueTask<Observation> ObserveAsync(RepositoryKeyDirectory.Position position,
        SearchSource source, TransportLimits limits, CancellationToken token)
    {
        var clock = source.Projected ? null : await source.GetAsync(RepositoryRevisionStore.ClockKey, token).ConfigureAwait(false);
        var floor = clock is null ? 0 : RepositoryRevisionStore.DecodeClock(clock);
        RepositoryChangeWindow window;
        try
        {
            window = await RepositoryKeyDirectory.ReadWindowAsync(source, limits,
                position.Cursor, position.Count, true, token).ConfigureAwait(false);
        }
        catch (NotSupportedException) { return new(clock, floor, null); }
        catch (RemoteStoreException ex) when (ex.Code == RemoteErrorCode.UnsupportedCapability)
        { return new(clock, floor, null); }
        if (source.Projected && !window.Reset)
            floor = await source.ReadCommittedFloorAsync(token).ConfigureAwait(false);
        return new(clock, floor, window);
    }

    private static SearchBounds Bounds(TcpSearchOptions options, ServerSearch<T> query, TransportLimits limits, byte[]? clock)
        => new(Math.Min(options.MaximumRecords, query.Bounds.Records),
            Math.Min(options.MaximumBytes, query.Bounds.Bytes) - (clock?.Length ?? 0),
            Math.Min(query.Bounds.ObjectBytes, limits.MaximumPayloadBytes));

    private SearchBounds Usage => new(_directory.Count, _directory.Bytes, _largestPayload);

    private static void CheckBounds(SearchBounds usage, SearchBounds bounds)
    {
        if (usage.Records > bounds.Records || usage.Bytes > bounds.Bytes || usage.ObjectBytes > bounds.ObjectBytes)
            throw new SearchSemanticsMismatchException();
    }

    // The planner pins the directory and all derived structures as one generation.
    // Only per-query state is created here. In particular, do not issue a cursor,
    // alter the checkpoint or publish projected objects from another session.
    internal SearchResult? ReadPublished(ServerSearch<T> query, TransportLimits limits,
        Observation observed, CancellationToken token, HashSet<string>? planned = null)
    {
        if (observed.Window is not { Reset: false } window || PublishedAt(limits)?.Cursor != window.Cursor)
            throw new InvalidOperationException("The observed search generation is no longer published.");
        if (_directory.HighestRevision > observed.Floor)
            throw new InvalidDataException("Index revision is ahead of storage.");
        CheckBounds(Usage, Bounds(_options, query, limits, observed.Clock));
        return Match(query, observed.Clock, null, token, planned);
    }

    internal async ValueTask<SearchResult?> EvaluateAsync(ServerSearch<T> query, SearchSource source,
        TransportLimits limits, CancellationToken token, Observation? observed = null,
        StaleSearchReferenceException? recovery = null)
    {
        var clock = observed is { } prior ? prior.Clock : source.Projected ? null
            : await source.GetAsync(RepositoryRevisionStore.ClockKey, token).ConfigureAwait(false);
        var floor = observed?.Floor ?? (clock is null ? 0 : RepositoryRevisionStore.DecodeClock(clock));
        var bounds = Bounds(_options, query, limits, clock);

        var restored = _restored;
        _restored = false;
        string? cursor = null;
        HashSet<string>? changes = null;
        // Views belong to this search only. A retained index stores just the
        // searchable scalars and directory, never a payload or an identity proof.
        // The planner has drained readers before replacing any index rows.
        _candidates = null;
        Reusable = false;
        Dictionary<string, EncodedRecord>? views = null;
        if (observed.HasValue)
        {
            // A missing window explicitly reports unsupported history. Rebuild
            // from the current view without asking the provider a second time.
            if (observed.Value.Window is { } refresh)
            {
                cursor = refresh.Cursor;
                changes = refresh.Reset ? null : refresh.Keys;
            }
        }
        else if (_options.MaximumCachedPartitions > 0)
        {
            try { (cursor, changes) = await _directory.RefreshAsync(source, limits, token, batchChanges: true).ConfigureAwait(false); }
            catch (NotSupportedException) { _directory.Clear(); }
        }
        if (restored && changes is null) _options.LocalIndex!.Report(TcpSearchIndexCheckpointEvent.Discarded);
        if (changes is null)
        {
            ClearIndex();
            if (source.Projected) views = new(StringComparer.Ordinal);
            await BuildAsync(source, clock, floor, bounds, limits, views, token).ConfigureAwait(false);
        }
        else
        {
            // Even an empty result must respect the current committed revision.
            // The private clock itself never appears on the record wire.
            if (source.Projected && observed is null)
                floor = await source.ReadCommittedFloorAsync(token).ConfigureAwait(false);
            if (_directory.HighestRevision > floor)
                throw new InvalidDataException("Index revision is ahead of storage.");
            changes.Remove(RepositoryRevisionStore.ClockKey);
            _directory.RemovePrevious(changes);
            bool retainEntries = _options.RetainUnchangedIndexEntries && !source.Projected;
            if (!retainEntries || _nullTextCounts.Count != 0)
                foreach (var key in changes) PrepareChange(key, retainEntries);
            var widthLimit = changes.Count >= MinimumChangeBatch && source.CanBatchChanges
                ? RepositoryKeyDirectory.BatchWidth(limits) : 0;
            if (widthLimit >= MinimumChangeBatch)
            {
                foreach (var batch in changes.Chunk(widthLimit))
                    await RefreshBatchAsync(source, batch, floor, bounds, limits, retainEntries, token).ConfigureAwait(false);
            }
            else
            {
                foreach (var key in changes)
                {
                    token.ThrowIfCancellationRequested();
                    if (await source.GetAsync(key, token).ConfigureAwait(false) is { } bytes)
                    {
                        var record = new EncodedRecord(key, bytes);
                        Add(record, floor, bounds, limits);
                        if (source.Projected) (views ??= new(StringComparer.Ordinal)).Add(key, record);
                    }
                    else if (retainEntries) _index.Remove(key);
                }
            }
        }
        CheckBounds(Usage, bounds);
        recovery?.Verify(_directory);
        if (cursor is not null)
        {
            _directory.Complete(cursor, limits);
            if (_options.LocalIndex is not null)
            {
                if (changes is null || _checkpointCursor != cursor) _dirty = true;
                _checkpointCursor = cursor;
                if (restored && changes is not null) _options.LocalIndex.Report(TcpSearchIndexCheckpointEvent.Restored);
            }
            Reusable = true;
        }

        return Match(query, clock, views, token);
    }

    // Immutable and independent of the live directory. A stalled store read can
    // keep these handles while other readers refresh or evict the entire index.
    internal sealed class Selection(Candidate[] rows, SearchScalarSlots<T> slots, SearchBounds usage, long highest)
    {
        internal bool SameKeys(HashSet<string> keys)
        {
            if (rows.Length != keys.Count) return false;
            int position = 0;
            foreach (var key in keys)
                if (rows[position++].Key != key) return false;
            return true;
        }

        internal SearchResult? Read(TcpSearchOptions options, ServerSearch<T> query,
            TransportLimits limits, Observation observed, CancellationToken token)
        {
            if (highest > observed.Floor)
                throw new InvalidDataException("Index revision is ahead of storage.");
            CheckBounds(usage, Bounds(options, query, limits, observed.Clock));
            var matches = slots.Compile(query.Predicate);
            var hits = new List<SearchHit>(rows.Length);
            foreach (var item in rows)
            {
                token.ThrowIfCancellationRequested();
                try { if (!matches(item.Row)) continue; }
                catch (NullReferenceException) { return null; }
                hits.Add(new(item.Key, item.Entry, null));
            }
            return new(hits, observed.Clock);
        }
    }

    internal Selection? Select(ServerSearch<T> query, CancellationToken token, out HashSet<string>? planned)
    {
        planned = null;
        token.ThrowIfCancellationRequested();
        if (query.First || Volatile.Read(ref _candidates) is not { } last
            || query.NonNullReceivers is { } required && required.Overlaps(_nullTextCounts.Keys)) return null;
        // Reuse the same ordered keys only. The current predicate is evaluated
        // after validating this caller's view. A different selection can still
        // use its plan if the generation did not change during observation.
        planned = _index.TryEvaluateBounded(query.Predicate, 1024);
        return planned is not null && last.SameKeys(planned) ? last : null;
    }

    private SearchResult? Match(ServerSearch<T> query, byte[]? clock,
        Dictionary<string, EncodedRecord>? views, CancellationToken token, HashSet<string>? planned = null)
    {
        token.ThrowIfCancellationRequested();
        if (query.NonNullReceivers is { } required && required.Overlaps(_nullTextCounts.Keys)) return null;
        var keys = planned ?? _index.TryEvaluate(query.Predicate);
        // Recheck the complete filter, including conditions the planner deliberately
        // left out of an intersection. This reads only approved, indexed values.
        var matches = _slots.Compile(query.Predicate);
        var hits = new List<SearchHit>(Math.Min(keys?.Count ?? 0, query.First ? 1 : 1024));
        // Admit only one bounded selection per generation.
        Candidate[]? capture = Reusable && !query.First && views is null && keys is { Count: >= 32 and <= 1024 }
            && Volatile.Read(ref _candidates) is null ? new Candidate[keys.Count] : null;
        int next = 0;
        // Only a bounded window of private, immutable scalar rows survives each lock.
        // The predicate can short-circuit or throw. Never execute it under the index lock.
        var candidates = keys ?? _directory.Keys;
        var width = query.First ? 1 : Math.Min(128, keys?.Count ?? _directory.Count);
        if (width == 0) return new(hits, clock);
        var window = new string[width];
        var rows = new SearchScalarRow[width];
        using var iterator = candidates.GetEnumerator();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = 0;
            while (count < width && iterator.MoveNext()) window[count++] = iterator.Current;
            if (count == 0) break;
            try { _index.ReadScalarRows(window.AsSpan(0, count), rows); }
            catch (InvalidDataException)
            {
                // A provider can retain a posting after both the row and its
                // directory entry were removed. Do not mask other index errors.
                for (int i = 0; i < count; i++)
                    if (!_directory.Contains(window[i])) throw new StaleSearchReferenceException([window[i]], []);
                throw;
            }
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var key = window[i];
                if (!_directory.TryGet(key, out var entry))
                    throw new StaleSearchReferenceException([key], []);
                if (capture is not null) capture[next++] = new(key, rows[i], entry);
                try { if (!matches(rows[i])) continue; }
                catch (NullReferenceException) { return null; } // Preserve the local expression's null behavior.
                hits.Add(new(key, entry, views?.GetValueOrDefault(key)));
                if (query.First) return new(hits, clock);
            }
        }
        if (capture is not null)
            Interlocked.CompareExchange(ref _candidates, new(capture, _slots, Usage, _directory.HighestRevision), null);
        return new(hits, clock);
    }

    // Changed payload sizes are unknown. Consume one bounded reply at a time, even
    // when a provider needs to split a request. Preserve change order for tied hits.
    private async ValueTask RefreshBatchAsync(SearchSource source, string[] keys, long floor,
        SearchBounds bounds, TransportLimits limits, bool retainEntries, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        EncodedStoreResponse result;
        try
        {
            result = await source.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany, Keys = keys },
                token).ConfigureAwait(false);
        }
        catch (RemoteStoreException ex) when (keys.Length > 1 && ex.Code == RemoteErrorCode.LimitExceeded)
        {
            int mid = keys.Length / 2;
            await RefreshBatchAsync(source, keys[..mid], floor, bounds, limits, retainEntries, token).ConfigureAwait(false);
            await RefreshBatchAsync(source, keys[mid..], floor, bounds, limits, retainEntries, token).ConfigureAwait(false);
            return;
        }

        var records = result.Records!;
        Dictionary<string, EncodedRecord>? unordered = null;
        for (int i = 0; i < keys.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var key = keys[i];
            if (i < records.Length && records[i].Key == key)
            {
                Add(records[i], floor, bounds, limits);
                continue;
            }
            unordered ??= records.ToDictionary(item => item.Key, StringComparer.Ordinal);
            if (unordered.TryGetValue(key, out var record)) Add(record, floor, bounds, limits);
            else if (await source.GetAsync(key, token).ConfigureAwait(false) is { } bytes)
                Add(new EncodedRecord(key, bytes), floor, bounds, limits);
            else if (retainEntries) _index.Remove(key);
        }
    }

    private async ValueTask BuildAsync(SearchSource source, byte[]? clock, long floor, SearchBounds bounds,
        TransportLimits limits, Dictionary<string, EncodedRecord>? views, CancellationToken token)
    {
        using var bulk = _index.BeginBulkLoad();
        string? after = null;
        bool clockSeen = false;
        do
        {
            var page = await source.EnumerateAsync(limits.MaximumPageItems, after, token).ConfigureAwait(false);
            var records = page.Records!;
            if (_options.MaximumBuildConcurrency > 1 && !source.Projected && Environment.ProcessorCount > 1
                && records.Length >= 192 && records.All(static record => record.Payload.Length <= 4096))
            {
                // Check the full page's contribution before scheduling any decoders.
                // Getters, accounting and ordered index mutation stay on this thread.
                int count = _directory.Count;
                long bytes = _directory.Bytes;
                foreach (var record in records)
                {
                    token.ThrowIfCancellationRequested();
                    if (record.Key == RepositoryRevisionStore.ClockKey)
                    {
                        CheckClock(record);
                        continue;
                    }
                    ValidateBudget(record, count++, bytes, bounds, limits);
                    bytes += record.Payload.Length;
                }
                var rows = new SearchRow<T>[records.Length];
                await OrderedDecodeWindow.RunAsync(records.Length, _options.MaximumBuildConcurrency, i =>
                {
                    var record = records[i];
                    if (record.Key != RepositoryRevisionStore.ClockKey)
                        rows[i] = _decode(record.Key, record.Payload);
                }, token, _options.ReadExecutionPolicy).ConfigureAwait(false);
                for (int i = 0; i < records.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (records[i].Key != RepositoryRevisionStore.ClockKey) Index(records[i], rows[i], floor);
                }
            }
            else
            {
                foreach (var record in records)
                {
                    token.ThrowIfCancellationRequested();
                    if (record.Key == RepositoryRevisionStore.ClockKey)
                    {
                        CheckClock(record);
                    }
                    else
                    {
                        Add(record, source.Projected ? long.MaxValue : floor, bounds, limits);
                        views?.Add(record.Key, record);
                    }
                }
            }
            after = page.NextAfterKey;
        } while (after is not null);
        if (!clockSeen && clock is not null) throw new InvalidDataException("Missing search revision clock.");

        void CheckClock(EncodedRecord record)
        {
            if (clockSeen || clock is null || !record.Payload.AsSpan().SequenceEqual(clock))
                throw new InvalidDataException("Inconsistent search revision clock.");
            clockSeen = true;
        }
    }

    private void Add(EncodedRecord record, long floor, SearchBounds bounds, TransportLimits limits)
    {
        ValidateBudget(record, _directory.Count, _directory.Bytes, bounds, limits);
        if (_readScalars is null)
        {
            Index(record, _decode(record.Key, record.Payload), floor);
            return;
        }
        var reference = TcpRecordProtocol.Reference(record.Key, record.Payload);
        var values = _readScalars(record.Payload.AsMemory(TcpRecordProtocol.HeaderBytes));
        AddIdentity(record, reference.Revision, floor);
        AddScalars(record.Key, values);
    }

    private void AddScalars(string key, object?[] values)
    {
        for (var i = 0; i < values.Length; i++)
            if (values[i] is null && _definitions[i].ValueType == typeof(string))
            {
                var path = _definitions[i].Path;
                _nullTextCounts[path] = _nullTextCounts.GetValueOrDefault(path) + 1;
            }
        _index.UpsertDecodedValues(key, values);
    }

    private static void ValidateBudget(EncodedRecord record, int count, long bytes, SearchBounds bounds, TransportLimits limits)
    {
        if (count >= bounds.Records || record.Payload.Length > bounds.Bytes - bytes
            || record.Payload.Length > bounds.ObjectBytes
            || TcpSearchProtocol.Utf8.GetByteCount(record.Key) > limits.MaximumKeyBytes)
            throw new SearchSemanticsMismatchException();
    }

    private void Index(EncodedRecord record, SearchRow<T> row, long floor)
    {
        AddIdentity(record, row.Revision, floor);
        if (row.Values is { } values) AddScalars(record.Key, values);
        else _index.Upsert(record.Key, row.Item!);
    }

    private void AddIdentity(EncodedRecord record, long revision, long floor)
    {
        if (revision <= 0 || revision > floor)
            throw new InvalidDataException("A search record is outside the committed revision clock.");
        _directory.Add(record.Key, record.Payload.Length, revision);
        _largestPayload = Math.Max(_largestPayload, record.Payload.Length);
    }

    public void Dispose()
    {
        if (_options.LocalIndex is not null) SetIdle(false);
        _index.Dispose();
    }
}

/// <summary>Use the same typed operators as the validated predicate without a second
/// deserialization pass over the candidate set. The source tree is entirely host-built.</summary>
internal sealed class SearchScalarSlots<T>(SearchIndexDefinition[] definitions) : ExpressionVisitor where T : class
{
    // Use a statically referenced method, including on trimmed clients.
    private static readonly System.Reflection.MethodInfo ReadValue =
        ((MethodCallExpression)((Expression<Func<SearchScalarRow, object?>>)(row => row.Get(0))).Body).Method;
    private readonly ParameterExpression _values = Expression.Parameter(typeof(SearchScalarRow), "values");
    private readonly Dictionary<string, int> _ordinals = definitions.Select((field, i) => (field.Path, i))
        .ToDictionary(pair => pair.Path, pair => pair.i, StringComparer.Ordinal);

    internal Func<SearchScalarRow, bool> Compile(Expression<Func<T, bool>> expression)
        => SearchPredicateCompiler<SearchScalarRow>.Compile(
            Expression.Lambda<Func<SearchScalarRow, bool>>(Visit(expression.Body)!, _values));

    protected override Expression VisitMember(MemberExpression node)
    {
        var slot = _ordinals[node.Member.Name];
        var item = Expression.Call(_values, ReadValue, Expression.Constant(slot));
        var type = Nullable.GetUnderlyingType(node.Type) ?? node.Type;
        if (!type.IsEnum) return Expression.Convert(item, node.Type);
        // Local indexes normalize enum values to their underlying integral type.
        var scalar = Enum.GetUnderlyingType(type);
        if (type != node.Type) scalar = typeof(Nullable<>).MakeGenericType(scalar);
        return Expression.Convert(Expression.Convert(item, scalar), node.Type);
    }
}
