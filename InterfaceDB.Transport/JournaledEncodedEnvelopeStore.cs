// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Text;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Search;

namespace InterfaceDB.Networking.Tcp;

/// <summary>
/// Owns one journal session for opaque transport records and the change feed.
/// Existing record, pagination, authorization-scope and commit-cursor rules apply
/// to every provider. The supplied session must have no other readers or writers.
/// </summary>
public sealed partial class JournaledEncodedEnvelopeStore<TRecord, TCheckpoint> : IEncodedEnvelopeStore, IEncodedStoreLimits, IPartitionIndexDiagnostics, IGenerationStore, IExactBatchJournal, ICurrentChangeBatchReader, InterfaceDB.Engine.Storage.IStorageCommitDiagnostics, Engine.Storage.IStorageCommitBarrier, IChangeJournalDiagnostics
{
    public InterfaceDB.Engine.Storage.StorageCommitInfo? CommitInfo => _store.CommitInfo;

    bool IExactBatchJournal.SupportsCommitCursors => true;
    bool ICurrentChangeBatchReader.SupportsCurrentChangeBatches => true;
    // Covers the wire envelope, fixed response fields and continuation key. Per-record variable
    // UTF-8 key bytes and binary lengths are accounted separately below.
    private const int MinimumWindowKeys = 16;
    private const int FrameOverheadReserve = TransportValidation.FrameOverheadReserve;
    private const int RecordOverheadReserve = TransportValidation.RecordOverheadReserve;
    private readonly IDurableWindowedJournal<TRecord, TCheckpoint> _store;
    private readonly TransportLimits _limits;
    private readonly int _maximumEnumerationKeys;
    private readonly int _maximumPartitionKeys;
    private readonly IPartitionKeyIndex _partitionIndex;
    private JournalCapacity? _capacity;
    private JournalCapacity Capacity(CancellationToken token)
        => _capacity ??= JournalCapacity.Recover(_store.GetKeysSnapshot(), BasePrefix, token);
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Generations are compared under _gate, never used to authorize a request.
    private long _indexVersion;
    private readonly object _disposeLock = new();
    private Task? _disposeTask;
    private int _disposed;

    private JournaledEncodedEnvelopeStore(IDurableWindowedJournal<TRecord, TCheckpoint> store, TransportLimits limits,
        int maximumEnumerationKeys, int maximumPartitionKeys, IPartitionKeyIndex partitionIndex)
        => (_store, _limits, _maximumEnumerationKeys, _maximumPartitionKeys, _partitionIndex)
            = (store, limits, maximumEnumerationKeys, maximumPartitionKeys, partitionIndex);

    /// <summary>Request a checkpoint on this same live session. A failure leaves durability unconfirmed.</summary>
    public async ValueTask FlushCommitsAsync(CancellationToken cancellationToken = default)
        => _ = await ExecuteAsync(new() { Command = EncodedStoreCommand.Checkpoint }, cancellationToken).ConfigureAwait(false);

    public TransportLimits Limits => _limits;
    public EncodedStoreCapabilities Capabilities => (CommitInfo is { ConfirmsDurability: false }
        ? EncodedStoreCapabilities.AllAfterWrite : EncodedStoreCapabilities.All) & ~EncodedStoreCapabilities.ReserveRevisions;
    public PartitionIndexStatistics PartitionIndexStatistics => _partitionIndex.Statistics;

    /// <summary>Validate limits, open a fresh session, then seed its partition index.
    /// Uses <see cref="ChangeJournalLayout.Automatic"/>. Choose Preserve explicitly for older servers.
    /// A failed open never leaves the session or exclusive file lock with the caller.</summary>
    public static ValueTask<JournaledEncodedEnvelopeStore<TRecord, TCheckpoint>> OpenAsync<TOptions, TSession>(
        IStorageSessionFactory<TOptions, TSession> factory, string path, TOptions options,
        TransportLimits? limits = null, int maximumEnumerationKeys = 100_000,
        CancellationToken cancellationToken = default, int retainedChangeCount = 2048,
        int? maximumPartitionKeys = null, IPartitionKeyIndexFactory? keyIndexFactory = null)
        where TSession : class, IDurableWindowedJournal<TRecord, TCheckpoint>
        => OpenWithJournalLayoutAsync(factory, path, options, ChangeJournalLayout.Automatic, limits, maximumEnumerationKeys,
            cancellationToken, retainedChangeCount, maximumPartitionKeys, keyIndexFactory);

    /// <summary>Choose a retention layout for change feeds. See <see cref="ChangeJournalLayout"/>
    /// before switching a store that needs to remain readable by older servers.</summary>
    public static async ValueTask<JournaledEncodedEnvelopeStore<TRecord, TCheckpoint>> OpenWithJournalLayoutAsync<TOptions, TSession>(
        IStorageSessionFactory<TOptions, TSession> factory, string path, TOptions options, ChangeJournalLayout layout,
        TransportLimits? limits = null, int maximumEnumerationKeys = 100_000,
        CancellationToken cancellationToken = default, int retainedChangeCount = 2048,
        int? maximumPartitionKeys = null, IPartitionKeyIndexFactory? keyIndexFactory = null)
        where TSession : class, IDurableWindowedJournal<TRecord, TCheckpoint>
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Enum.IsDefined(layout)) throw new ArgumentOutOfRangeException(nameof(layout));
        limits ??= new TransportLimits();
        limits.Validate();
        if (retainedChangeCount is < 1 or > 100_000) throw new ArgumentOutOfRangeException(nameof(retainedChangeCount));
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumEnumerationKeys, 1);
        maximumPartitionKeys ??= Math.Min(maximumEnumerationKeys, 10_000);
        if (maximumPartitionKeys is < 1 || maximumPartitionKeys > maximumEnumerationKeys)
            throw new ArgumentOutOfRangeException(nameof(maximumPartitionKeys));
        cancellationToken.ThrowIfCancellationRequested();
        var store = await factory.OpenAsync(path, options, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The journal factory returned no session.");
        try
        {
            if (store.CommitInfo is { ConfirmsDurability: false } info
                && (info.Barrier != Engine.Storage.CommitBarrier.AfterWrite
                    || info.Writes.Acknowledgement != Engine.Storage.WriteAcknowledgement.AfterWrite))
                throw new InvalidOperationException("A transport journal must be durable or explicitly support AfterWrite.");
            var index = (keyIndexFactory ?? BoundedPartitionKeyIndexFactory.Default).Create()
                ?? throw new InvalidOperationException("The partition index factory returned no index.");
            var selection = await SelectLayoutAsync(layout, store, limits, maximumEnumerationKeys,
                retainedChangeCount, cancellationToken).ConfigureAwait(false);
            // Share the startup inventory with eager indexes. Drop it immediately
            // afterwards, even if a custom index retains the loader delegate.
            IReadOnlyList<string>? inventory = store.Count == 0 ? [] : store.GetKeysSnapshot();
            var capacity = JournalCapacity.Recover(inventory, BasePrefix, cancellationToken);
            index.Initialize(() => inventory ?? store.GetKeysSnapshot(), cancellationToken);
            inventory = null;
            if (TcpPhaseTrace.Log.IsEnabled())
                TcpPhaseTrace.Log.HistorySelection((long)layout, (long)selection.Effective, (long)selection.Reason);
            return new JournaledEncodedEnvelopeStore<TRecord, TCheckpoint>(store, limits, maximumEnumerationKeys, maximumPartitionKeys.Value, index)
            {
                RetainedChangeCount = retainedChangeCount,
                JournalSelection = selection,
                _capacity = capacity,
                _marker = selection.Reason == ChangeJournalReason.EmptyStore ? MarkerChange.Record
                    : selection.RecordedOnOpen && layout == ChangeJournalLayout.SingleRecord ? MarkerChange.Retire
                    : MarkerChange.None
            };
        }
        catch { await store.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public async ValueTask<EncodedStoreResponse> ExecuteAsync(
        EncodedStoreRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        var owned = SnapshotRequest(request);
        // Concurrent access is promised on the provider's read views only.
        // Keep even split or size-limited windows on the captured generation.
        if (_store is IJournalSnapshotSource<TRecord> source)
        {
            if (owned.Command is EncodedStoreCommand.Get or EncodedStoreCommand.GetMany)
            {
                using var view = source.OpenReadSnapshot();
                return owned.Command == EncodedStoreCommand.Get
                    ? await ReadOneAsync(view, owned.Key!, cancellationToken).ConfigureAwait(false)
                    : await ReadManyAsync(view, owned.Keys!, cancellationToken).ConfigureAwait(false);
            }
            if (owned.Command is EncodedStoreCommand.Enumerate or EncodedStoreCommand.Changes or EncodedStoreCommand.Ping)
            {
                await using var read = OpenCommittedRead(source);
                return await read.ExecuteOwnedAsync(owned, cancellationToken).ConfigureAwait(false);
            }
        }
        var waiting = TcpPhaseTrace.Log.Start();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var acquired = waiting == 0 ? 0 : Stopwatch.GetTimestamp();
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            switch (owned.Command)
            {
                case EncodedStoreCommand.Get:
                    return await ReadOneAsync(_store, owned.Key!, cancellationToken).ConfigureAwait(false);
                case EncodedStoreCommand.Put:
                    return await ApplyTrackedBatchAsync([new(owned.Key!, owned.Payload!)], owned.Partition, cancellationToken).ConfigureAwait(false);
                case EncodedStoreCommand.Delete:
                    var removed = await ApplyTrackedBatchAsync([new(owned.Key!, null)], owned.Partition, cancellationToken).ConfigureAwait(false);
                    return removed with { Found = removed.AffectedCount != 0 };
                case EncodedStoreCommand.Changes:
                    return await ReadChangesAsync(_store, owned, cancellationToken).ConfigureAwait(false);
                case EncodedStoreCommand.GetMany:
                    return await ReadManyAsync(_store, owned.Keys!, cancellationToken).ConfigureAwait(false);
                case EncodedStoreCommand.ApplyBatch:
                    return await ApplyTrackedBatchAsync(owned.Mutations!, owned.Partition, cancellationToken, owned.CaptureCommitCursors).ConfigureAwait(false);
                case EncodedStoreCommand.Enumerate:
                    return await EnumerateAsync(owned.PageSize, owned.AfterKey, owned.Partition,
                        owned.UnpartitionedOnly, owned.Traversal, cancellationToken).ConfigureAwait(false);
                case EncodedStoreCommand.Checkpoint:
                    await _store.CheckpointAsync(cancellationToken).ConfigureAwait(false);
                    return new();
                case EncodedStoreCommand.Ping:
                    return new();
                default:
                    throw new ArgumentException("Unknown storage command.", nameof(request));
            }
        }
        finally
        {
            _gate.Release();
            if (waiting != 0) TcpPhaseTrace.Log.JournalGate(Stopwatch.GetElapsedTime(waiting, acquired).Ticks);
        }
    }

    private EncodedStoreRequest SnapshotRequest(EncodedStoreRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Mutations is { } batch && batch.Length > _limits.MaximumBatchItems)
            throw new EncodedStoreRequestRejectedException(RemoteErrorCode.LimitExceeded, "The batch exceeds the physical store capacity.");
        // Snapshot the arrays of immutable records once up front, so changing a caller's array
        // slots cannot replace a validated entry before its owned payload copy is made.
        var keysCopy = request.Keys?.ToArray();
        var mutationsCopy = request.Mutations?.ToArray();
        var snapshot = keysCopy is null && mutationsCopy is null
            ? request
            : request with { Keys = keysCopy, Mutations = mutationsCopy };
        TransportValidation.Request(snapshot, _limits);

        static void CheckReservedKey(string key, string partition)
        {
            if (ScopedEncodedStore.TryGetPrefix(key, out var prefix)
                && !string.Equals(prefix, partition, StringComparison.Ordinal))
                throw new ArgumentException("The subject partition namespace is reserved.");
            if (key.StartsWith(FeedPrefix, StringComparison.Ordinal))
                throw new ArgumentException("Reserved storage key.");
        }

        long bytes = FrameOverheadReserve + _limits.MaximumKeyBytes;
        if (snapshot.Key is { } singleKey)
        {
            CheckReservedKey(singleKey, snapshot.Partition);
            bytes += Encoding.UTF8.GetByteCount(singleKey);
        }
        if (snapshot.Payload is { } singlePayload)
            bytes += singlePayload.Length;
        if (keysCopy is not null)
        {
            for (int i = 0; i < keysCopy.Length; i++)
            {
                var key = keysCopy[i];
                CheckReservedKey(key, snapshot.Partition);
                bytes += RecordOverheadReserve + Encoding.UTF8.GetByteCount(key);
            }
        }
        if (mutationsCopy is not null)
        {
            long batchBytes = FrameOverheadReserve + _limits.MaximumKeyBytes;
            for (int i = 0; i < mutationsCopy.Length; i++)
            {
                var mutation = mutationsCopy[i];
                CheckReservedKey(mutation.Key, snapshot.Partition);
                batchBytes += RecordOverheadReserve + Encoding.UTF8.GetByteCount(mutation.Key) + (mutation.Payload?.Length ?? 0);
            }
            if (mutationsCopy.Length > _limits.MaximumBatchItems || batchBytes > _limits.MaximumFrameBytes)
                throw new EncodedStoreRequestRejectedException(RemoteErrorCode.LimitExceeded,
                    "The atomic batch exceeds the configured capacity.");
        }
        if (bytes > _limits.MaximumFrameBytes)
            throw new EncodedStoreRequestRejectedException(RemoteErrorCode.LimitExceeded,
                "The aggregate request exceeds the frame budget.");
        if (snapshot.Payload is null && mutationsCopy is null)
            return snapshot;
        if (mutationsCopy is not null)
        {
            for (int i = 0; i < mutationsCopy.Length; i++)
            {
                var m = mutationsCopy[i];
                if (m.Payload is not null) mutationsCopy[i] = new EncodedMutation(m.Key, m.Payload.ToArray());
            }
        }
        return snapshot.Payload is null ? snapshot : snapshot with { Payload = snapshot.Payload.ToArray() };
    }

    private async ValueTask<EncodedStoreResponse> ReadOneAsync(IRecordReader reader, string key, CancellationToken token)
    {
        var payload = await reader.GetAsync(key, token).ConfigureAwait(false);
        if (payload is not null) ValidateResponseRecord(key, payload);
        return new() { Found = payload is not null, Payload = payload };
    }

    private async ValueTask<EncodedStoreResponse> ReadManyAsync(IJournalReadWindow<TRecord> reader, string[] keys, CancellationToken token)
    {
        var window = await TryReadWindowAsync(reader, keys, ordered: false, _limits.MaximumFrameBytes - ResponseOverhead, token).ConfigureAwait(false);
        var records = new EncodedRecord[keys.Length];
        int count = 0;
        long bytes = ResponseOverhead;
        for (int i = 0; i < keys.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var key = keys[i];
            var payload = await window.ReadAsync(_store, reader, key, i, token).ConfigureAwait(false);
            if (payload is null) continue;
            bytes += ValidateResponseRecord(key, payload);
            if (bytes > _limits.MaximumFrameBytes) throw LimitExceeded("The aggregate read response exceeds the frame budget.");
            records[count++] = new(key, payload);
        }
        if (count != records.Length) Array.Resize(ref records, count);
        return new() { Records = records };
    }

    private readonly record struct ReadWindow(IReadOnlyList<TRecord>? Ordered, Dictionary<string, byte[]?>? ByKey)
    {
        public ValueTask<byte[]?> ReadAsync(IDurableWindowedJournal<TRecord, TCheckpoint> store, IRecordReader reader, string key,
            int index, CancellationToken token)
        {
            if (Ordered is not null)
            {
                var item = Ordered[index];
                if (item is null) throw new InvalidDataException("Null record in ordered storage window.");
                var record = store.Unpack(item);
                if (record.Key != key || record.Payload is null)
                    throw new InvalidDataException("Unexpected record in ordered storage window.");
                return ValueTask.FromResult<byte[]?>(record.Payload);
            }
            return ByKey is null ? reader.GetAsync(key, token) : ValueTask.FromResult(ByKey.GetValueOrDefault(key));
        }
    }

    private async ValueTask<ReadWindow> TryReadWindowAsync(IJournalReadWindow<TRecord> view, ArraySegment<string> keys,
        bool ordered, int pageBytes, CancellationToken token)
    {
        // Plan and read against the same generation, held either by a
        // committed view or the exclusive journal gate.
        var payloadBudget = pageBytes - RecordOverheadReserve * keys.Count;
        if (keys.Count < MinimumWindowKeys || payloadBudget <= 0) return default;
        if (view is IOrderedJournalWindow<TRecord> reader)
        {
            var complete = await reader.TryReadCompleteWindowAsync(keys, payloadBudget, token).ConfigureAwait(false);
            if (complete is not null)
            {
                if (complete.Count != keys.Count) throw new InvalidDataException("Incomplete ordered storage window.");
                return new(complete, null);
            }
        }
        if (!view.FitsReadWindow(keys.AsSpan(), payloadBudget, token)) return default;
        // Physical reads can reorder hits and omit misses. Use the same
        // table for duplicate detection and restoring the requested order.
        // A null slot is a missing key. Repeated keys still need independent bytes.
        var byKey = new Dictionary<string, byte[]?>(keys.Count, StringComparer.Ordinal);
        if (!ordered)
            foreach (var key in keys)
                if (!byKey.TryAdd(key, null)) return default;
        var records = await view.ReadManyAsync(keys, token).ConfigureAwait(false);
        foreach (var item in records)
        {
            var record = _store.Unpack(item);
            if (ordered)
            {
                byKey.Add(record.Key, record.Payload);
                continue;
            }
            // The duplicate check above already created one empty slot per key.
            ref var slot = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(
                byKey, record.Key, out bool present);
            if (!present || slot is not null)
                throw new InvalidDataException("Unexpected or duplicate record in storage window.");
            slot = record.Payload;
        }
        return new(null, byKey);
    }

    private async ValueTask<EncodedStoreResponse> EnumerateAsync(
        int pageSize, string? afterKey, string partition, bool unpartitionedOnly,
        PartitionKeyTraversal? traversal, CancellationToken token)
    {
        var (keys, start) = SelectLivePage(pageSize, afterKey, partition, unpartitionedOnly, traversal, token);
        return await ReadPageAsync(_store, keys, start, pageSize, traversal, token).ConfigureAwait(false);
    }

    private (string[] Keys, int Start) SelectLivePage(int pageSize, string? afterKey, string partition,
        bool unpartitionedOnly, PartitionKeyTraversal? traversal, CancellationToken token)
    {
        string[] keys;
        int start;
        PartitionKeyPage? indexed;
        var sharedOnly = unpartitionedOnly && partition.Length == 0;
        // Enforce the physical ceiling before populating any shared-only bucket.
        // The primary count can overestimate live user keys by journal keys.
        if (sharedOnly && Capacity(token).Records > _maximumEnumerationKeys)
            throw LimitExceeded("This store exceeds the configured enumeration key ceiling.");
        try
        {
            // A partition index's empty-scope contract describes physical enumeration, not
            // shared-only keys. Do not let an injected index hide shared records behind tenants.
            if (traversal is not null && (sharedOnly || partition.Length > 0)
                && _partitionIndex is IPartitionTraversalIndex walker)
                indexed = walker.SelectPage(traversal, partition, afterKey, pageSize + 1, _store.GetKeysSnapshot, token);
            else
                indexed = sharedOnly
                    ? (_partitionIndex as ISharedKeyIndex)?.SelectShared(afterKey, pageSize + 1, _store.GetKeysSnapshot, token)
                    : _partitionIndex.Select(partition, afterKey, pageSize + 1, _store.GetKeysSnapshot, token);
            if (indexed is not null)
            {
                if (indexed.PartitionCount < indexed.Keys.Count || indexed.Keys.Count > pageSize + 1)
                    throw new InvalidDataException("Invalid partition index page.");
                string? previous = afterKey;
                foreach (var key in indexed.Keys)
                {
                    if (!key.StartsWith(partition, StringComparison.Ordinal)
                        || (sharedOnly && !ScopedEncodedStore.IsUnpartitioned(key))
                        || (previous is not null && StringComparer.Ordinal.Compare(key, previous) <= 0))
                        throw new InvalidDataException("The partition index returned an out-of-scope or unordered key.");
                    previous = key;
                }
            }
        }
        catch (UnchangedPartitionIndexCancellationException) { throw; }
        catch
        {
            // A custom index can partially mutate derived state before failing selection.
            _partitionIndex.Invalidate();
            throw;
        }
        if (indexed is not null)
        {
            if (!sharedOnly && indexed.PartitionCount > _maximumPartitionKeys)
                throw LimitExceeded("This store exceeds the configured enumeration key ceiling.");
            keys = _partitionIndex.TransfersPageOwnership && indexed.Keys is string[] ownedKeys
                ? ownedKeys : indexed.Keys.ToArray();
            start = 0;
        }
        else
        {
            keys = SelectKeys(_store.GetKeysSnapshot(), partition, sharedOnly, token);
            start = FirstAfter(keys, afterKey);
        }
        return (keys, start);
    }

    private string[] SelectKeys(IReadOnlyList<string> snapshot, string partition, bool sharedOnly, CancellationToken token)
    {
        var ceiling = partition.Length == 0 ? _maximumEnumerationKeys : _maximumPartitionKeys;
        var filtered = new List<string>(partition.Length == 0 ? snapshot.Count : Math.Min(snapshot.Count, 64));
        int physical = 0;
        foreach (var key in snapshot)
        {
            token.ThrowIfCancellationRequested();
            if (key.StartsWith(FeedPrefix, StringComparison.Ordinal)) continue;
            if (sharedOnly && ++physical > _maximumEnumerationKeys)
                throw LimitExceeded("This store exceeds the configured enumeration key ceiling.");
            if (sharedOnly ? !ScopedEncodedStore.IsUnpartitioned(key) : !key.StartsWith(partition, StringComparison.Ordinal))
                continue;
            if (filtered.Count == ceiling)
                throw LimitExceeded("This store exceeds the configured enumeration key ceiling.");
            filtered.Add(key);
        }
        var keys = filtered.ToArray();
        Array.Sort(keys, StringComparer.Ordinal);
        return keys;
    }

    private static int FirstAfter(string[] keys, string? afterKey)
    {
        if (afterKey is null) return 0;
        var index = Array.BinarySearch(keys, afterKey, StringComparer.Ordinal);
        return index < 0 ? ~index : index + 1;
    }

    private async ValueTask<EncodedStoreResponse> ReadPageAsync(IJournalReadWindow<TRecord> reader,
        string[] keys, int start, int pageSize, PartitionKeyTraversal? traversal, CancellationToken token)
    {
        var count = Math.Min(pageSize, keys.Length - start);
        var records = new EncodedRecord[count];
        var budget = Math.Min(_limits.MaximumFrameBytes - ResponseOverhead, traversal?.MaximumPageBytes ?? int.MaxValue);
        var window = await TryReadWindowAsync(reader, new ArraySegment<string>(keys, start, count), ordered: true, budget, token)
            .ConfigureAwait(false);
        long bytes = 0;
        var next = start;
        while (next - start < count)
        {
            token.ThrowIfCancellationRequested();
            var key = keys[next];
            var payload = await window.ReadAsync(_store, reader, key, next - start, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("A stable store view lost an enumerated key.");
            var recordBytes = ValidateResponseRecord(key, payload);
            // The store's per-record limit has already been checked. Do not
            // reject a single item on a conservative estimate of the peer's
            // framing and cursor overhead. The codec enforces the actual size.
            if (next > start && bytes + recordBytes > budget) break;
            records[next - start] = new(key, payload);
            bytes += recordBytes;
            next++;
            if (bytes >= budget) break;
        }
        if (next - start != count) Array.Resize(ref records, next - start);
        return new()
        {
            Records = records,
            NextAfterKey = next < keys.Length && records.Length > 0 ? records[^1].Key : null
        };
    }

    private int ResponseOverhead => FrameOverheadReserve + _limits.MaximumKeyBytes;

    private long ValidateResponseRecord(string key, byte[] payload)
    {
        var keyBytes = Encoding.UTF8.GetByteCount(key);
        var size = (long)RecordOverheadReserve + keyBytes + payload.Length;
        if (payload.Length > _limits.MaximumPayloadBytes || keyBytes > _limits.MaximumKeyBytes
            || ResponseOverhead + size > _limits.MaximumFrameBytes)
            throw LimitExceeded("A stored record exceeds the configured response limits.");
        return size;
    }

    private static RemoteStoreException LimitExceeded(string message) => new(RemoteErrorCode.LimitExceeded, message);

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock)
        {
            if (_disposeTask is null)
            {
                Volatile.Write(ref _disposed, 1);
                _disposeTask = DisposeCoreAsync();
            }
            return new(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await _store.DisposeAsync().ConfigureAwait(false); }
        finally { ClearDecodedJournals(); _partitionIndex.Invalidate(); _gate.Release(); }
    }
}
