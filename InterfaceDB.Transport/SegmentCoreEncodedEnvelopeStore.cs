using Idb.Storage.Abstractions.Records;
using Idb.Storage.SegmentCore.Sessions;
using System.Text;
using Idb.Storage.SegmentCore;
using Idb.Storage.SegmentCore.ObjectLog;

namespace Idb.Transport;

/// <summary>
/// Owns a durable SegmentCore store of opaque values. All access is serialized through this
/// adapter. Enumeration is ordinal keyset pagination of current state, not a durable snapshot.
/// </summary>
public sealed partial class SegmentCoreEncodedEnvelopeStore : IEncodedEnvelopeStore, IPartitionIndexDiagnostics, IGenerationStore, IExactBatchJournal, ICurrentChangeBatchReader
{
    bool IExactBatchJournal.SupportsCommitCursors => true;
    bool ICurrentChangeBatchReader.SupportsCurrentChangeBatches => true;
    // Covers the wire envelope, fixed response fields and continuation key. Per-record variable
    // UTF-8 key bytes and binary lengths are accounted separately below.
    private const int FrameOverheadReserve = TransportValidation.FrameOverheadReserve;
    private const int RecordOverheadReserve = TransportValidation.RecordOverheadReserve;
    private readonly IWindowedJournalSession _store;
    private readonly TransportLimits _limits;
    private readonly int _maximumEnumerationKeys;
    private readonly int _maximumPartitionKeys;
    private readonly IPartitionKeyIndex _partitionIndex;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _disposeLock = new();
    private Task? _disposeTask;
    private int _disposed;

    private SegmentCoreEncodedEnvelopeStore(IWindowedJournalSession store, TransportLimits limits,
        int maximumEnumerationKeys, int maximumPartitionKeys, IPartitionKeyIndex partitionIndex)
        => (_store, _limits, _maximumEnumerationKeys, _maximumPartitionKeys, _partitionIndex)
            = (store, limits, maximumEnumerationKeys, maximumPartitionKeys, partitionIndex);

    public EncodedStoreCapabilities Capabilities => EncodedStoreCapabilities.All & ~EncodedStoreCapabilities.ReserveRevisions;
    public PartitionIndexStatistics PartitionIndexStatistics => _partitionIndex.Statistics;

    /// <summary>Opens an exclusively owned store with durable writes; no relaxed durability override is exposed.</summary>
    // Preserve the original six-parameter method for already compiled consumers.
    public static ValueTask<SegmentCoreEncodedEnvelopeStore> OpenAsync(
        string path, TransportLimits? limits, int maximumEnumerationKeys,
        CancellationToken cancellationToken, int retainedChangeCount, int? maximumPartitionKeys)
        => OpenAsync(path, limits, maximumEnumerationKeys, cancellationToken, retainedChangeCount, maximumPartitionKeys, telemetry: null);

    // Preserve the previous seven-parameter binary entry point.
    public static ValueTask<SegmentCoreEncodedEnvelopeStore> OpenAsync(
        string path, TransportLimits? limits, int maximumEnumerationKeys, CancellationToken cancellationToken,
        int retainedChangeCount, int? maximumPartitionKeys, Idb.Diagnostics.IDatabaseTelemetry? telemetry)
        => OpenAsync(path, limits, maximumEnumerationKeys, cancellationToken, retainedChangeCount,
            maximumPartitionKeys, telemetry, keyIndexFactory: null);

    // Preserve the original eight-parameter method for already compiled consumers.
    public static ValueTask<SegmentCoreEncodedEnvelopeStore> OpenAsync(
        string path, TransportLimits? limits, int maximumEnumerationKeys, CancellationToken cancellationToken,
        int retainedChangeCount, int? maximumPartitionKeys, Idb.Diagnostics.IDatabaseTelemetry? telemetry,
        IPartitionKeyIndexFactory? keyIndexFactory)
        => OpenAsync(path, limits, maximumEnumerationKeys, cancellationToken, retainedChangeCount,
            maximumPartitionKeys, telemetry, keyIndexFactory, SegmentCoreTransactionProtocol.ParticipantCommit);

    /// <summary>Choose the durable transaction protocol when creating a store. The selected
    /// protocol is part of the on-disk identity and must match on every subsequent open.</summary>
    public static ValueTask<SegmentCoreEncodedEnvelopeStore> OpenAsync(
        string path, TransportLimits? limits = null, int maximumEnumerationKeys = 100_000,
        CancellationToken cancellationToken = default, int retainedChangeCount = 2048,
        int? maximumPartitionKeys = null, Idb.Diagnostics.IDatabaseTelemetry? telemetry = null,
        IPartitionKeyIndexFactory? keyIndexFactory = null,
        SegmentCoreTransactionProtocol transactionProtocol = SegmentCoreTransactionProtocol.ParticipantCommit)
        => OpenSessionAsync(SegmentCoreSessionFactory.Instance, path, limits, maximumEnumerationKeys,
            cancellationToken, retainedChangeCount, maximumPartitionKeys, telemetry, keyIndexFactory, transactionProtocol);

    internal static async ValueTask<SegmentCoreEncodedEnvelopeStore> OpenSessionAsync(
        IStorageSessionFactory<SegmentCoreOptions, IWindowedJournalSession> factory,
        string path, TransportLimits? limits, int maximumEnumerationKeys, CancellationToken cancellationToken,
        int retainedChangeCount, int? maximumPartitionKeys, Idb.Diagnostics.IDatabaseTelemetry? telemetry,
        IPartitionKeyIndexFactory? keyIndexFactory,
        SegmentCoreTransactionProtocol transactionProtocol = SegmentCoreTransactionProtocol.ParticipantCommit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Enum.IsDefined(transactionProtocol)) throw new ArgumentOutOfRangeException(nameof(transactionProtocol));
        limits ??= new TransportLimits();
        limits.Validate();
        if (retainedChangeCount is < 1 or > 100_000) throw new ArgumentOutOfRangeException(nameof(retainedChangeCount));
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumEnumerationKeys, 1);
        maximumPartitionKeys ??= Math.Min(maximumEnumerationKeys, 10_000);
        if (maximumPartitionKeys is < 1 || maximumPartitionKeys > maximumEnumerationKeys)
            throw new ArgumentOutOfRangeException(nameof(maximumPartitionKeys));
        cancellationToken.ThrowIfCancellationRequested();
        var store = await factory.OpenAsync(path, new SegmentCoreOptions
        {
            Telemetry = telemetry,
            TransactionProtocol = transactionProtocol,
            LogOptions = new StripedObjectLogProbeOptions
            {
                // With a mutation WAL the complete transaction (including history and
                // clock) is flushed before publication. Derived stripes are flushed
                // before checkpointing. Never expose a relaxed durability override.
                DurabilityStrategy = transactionProtocol == SegmentCoreTransactionProtocol.MutationWriteAheadLog
                    ? ObjectLogDurabilityStrategy.ExplicitFlush : ObjectLogDurabilityStrategy.WriteThrough
            }
        }, cancellationToken).ConfigureAwait(false);
        try
        {
            var index = (keyIndexFactory ?? BoundedPartitionKeyIndexFactory.Default).Create()
                ?? throw new InvalidOperationException("The partition index factory returned no index.");
            index.Initialize(store.GetKeysSnapshot, cancellationToken);
            return new SegmentCoreEncodedEnvelopeStore(store, limits, maximumEnumerationKeys, maximumPartitionKeys.Value, index)
                { RetainedChangeCount = retainedChangeCount };
        }
        catch { await store.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public async ValueTask<EncodedStoreResponse> ExecuteAsync(
        EncodedStoreRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        var owned = SnapshotRequest(request);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            switch (owned.Command)
            {
                case EncodedStoreCommand.Get:
                    var payload = await _store.GetAsync(owned.Key!, cancellationToken).ConfigureAwait(false);
                    if (payload is not null) ValidateResponseRecord(owned.Key!, payload);
                    return new() { Found = payload is not null, Payload = payload };
                case EncodedStoreCommand.Put:
                    return await ApplyTrackedBatchAsync([new(owned.Key!, owned.Payload!)], owned.Partition, cancellationToken).ConfigureAwait(false);
                case EncodedStoreCommand.Delete:
                    var removed = await ApplyTrackedBatchAsync([new(owned.Key!, null)], owned.Partition, cancellationToken).ConfigureAwait(false);
                    return removed with { Found = removed.AffectedCount != 0 };
                case EncodedStoreCommand.Changes:
                    return await ReadChangesAsync(owned, cancellationToken).ConfigureAwait(false);
                case EncodedStoreCommand.GetMany:
                    return await ReadManyAsync(owned.Keys!, cancellationToken).ConfigureAwait(false);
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
        finally { _gate.Release(); }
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

    private async ValueTask<EncodedStoreResponse> ReadManyAsync(string[] keys, CancellationToken token)
    {
        var window = await TryReadWindowAsync(keys, ordered: false, token).ConfigureAwait(false);
        var records = new EncodedRecord[keys.Length];
        int count = 0;
        long bytes = ResponseOverhead;
        foreach (var key in keys)
        {
            token.ThrowIfCancellationRequested();
            var payload = window is null ? await _store.GetAsync(key, token).ConfigureAwait(false) : window.GetValueOrDefault(key);
            if (payload is null) continue;
            bytes += ValidateResponseRecord(key, payload);
            if (bytes > _limits.MaximumFrameBytes) throw LimitExceeded("The aggregate read response exceeds the frame budget.");
            records[count++] = new(key, payload);
        }
        if (count != records.Length) Array.Resize(ref records, count);
        return new() { Records = records };
    }

    private async ValueTask<Dictionary<string, byte[]?>?> TryReadWindowAsync(ArraySegment<string> keys,
        bool ordered, CancellationToken token)
    {
        // Never materialize a whole page of maximum-sized payloads speculatively.
        // The store gate prevents mutation between the size check and read. Small
        // requests, repeated keys and large pages keep the bounded point loop.
        if (keys.Count < 16 || !_store.FitsReadWindow(keys.AsSpan(),
                _limits.MaximumFrameBytes - ResponseOverhead - RecordOverheadReserve * keys.Count, token))
            return null;
        // SegmentCore returns physical order and omits misses. Use the same
        // table for duplicate detection and restoring the requested order.
        // A null slot is a missing key. Repeated keys still need independent bytes.
        var byKey = new Dictionary<string, byte[]?>(keys.Count, StringComparer.Ordinal);
        if (!ordered)
            foreach (var key in keys)
                if (!byKey.TryAdd(key, null)) return null;
        var records = await _store.ReadManyAsync(keys, token).ConfigureAwait(false);
        foreach (var record in records)
        {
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
        return byKey;
    }

    private async ValueTask<EncodedStoreResponse> EnumerateAsync(
        int pageSize, string? afterKey, string partition, bool unpartitionedOnly,
        PartitionKeyTraversal? traversal, CancellationToken token)
    {
        string[] keys;
        int start;
        PartitionKeyPage? indexed;
        var sharedOnly = unpartitionedOnly && partition.Length == 0;
        // Enforce the physical ceiling before populating any shared-only bucket.
        // The primary count can overestimate live user keys by journal keys.
        if (sharedOnly && _store.Count > _maximumEnumerationKeys && ExceedsPhysicalKeyLimit(token))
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
            keys = _partitionIndex is BoundedPartitionKeyIndex && indexed.Keys is string[] ownedKeys
                ? ownedKeys : indexed.Keys.ToArray();
            start = 0;
        }
        else
        {
            var snapshot = _store.GetKeysSnapshot();
            var ceiling = partition.Length == 0 ? _maximumEnumerationKeys : _maximumPartitionKeys;
            if (sharedOnly)
            {
                var visible = new List<string>(snapshot.Count);
                for (int i = 0; i < snapshot.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var key = snapshot[i];
                    if (ScopedEncodedStore.IsUnpartitioned(key)) visible.Add(key);
                }
                keys = visible.ToArray();
            }
            else
            {
                var filtered = new List<string>(partition.Length == 0 ? snapshot.Count : Math.Min(snapshot.Count, 64));
                for (int i = 0; i < snapshot.Count; i++)
                {
                    var key = snapshot[i];
                    if (!key.StartsWith(FeedPrefix, StringComparison.Ordinal)
                        && (partition.Length == 0 || key.StartsWith(partition, StringComparison.Ordinal)))
                        filtered.Add(key);
                }
                if (filtered.Count > ceiling)
                    throw LimitExceeded("This store exceeds the configured enumeration key ceiling.");
                keys = filtered.ToArray();
            }
            Array.Sort(keys, StringComparer.Ordinal);
            start = afterKey is null ? 0 : Array.BinarySearch(keys, afterKey, StringComparer.Ordinal);
            if (afterKey is not null) start = start < 0 ? ~start : start + 1;
        }
        var count = Math.Min(pageSize, keys.Length - start);
        var records = new EncodedRecord[count];
        var window = await TryReadWindowAsync(new ArraySegment<string>(keys, start, count), ordered: true, token).ConfigureAwait(false);
        long bytes = ResponseOverhead;
        var next = start;
        while (next - start < count)
        {
            token.ThrowIfCancellationRequested();
            var key = keys[next];
            var payload = (window is null ? await _store.GetAsync(key, token).ConfigureAwait(false) : window.GetValueOrDefault(key))
                ?? throw new InvalidDataException("An exclusively owned store lost an enumerated key.");
            var recordBytes = ValidateResponseRecord(key, payload);
            if (bytes + recordBytes > _limits.MaximumFrameBytes)
            {
                if (next == start) throw LimitExceeded("A stored record cannot fit in a response frame.");
                break;
            }
            records[next - start] = new(key, payload);
            bytes += recordBytes;
            next++;
        }
        if (next - start != count) Array.Resize(ref records, next - start);
        return new()
        {
            Records = records,
            NextAfterKey = next < keys.Length && records.Length > 0 ? records[^1].Key : null
        };
    }

    private bool ExceedsPhysicalKeyLimit(CancellationToken token)
    {
        var count = 0;
        foreach (var key in _store.GetKeysSnapshot())
        {
            token.ThrowIfCancellationRequested();
            if (!key.StartsWith(FeedPrefix, StringComparison.Ordinal) && ++count > _maximumEnumerationKeys)
                return true;
        }
        return false;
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
