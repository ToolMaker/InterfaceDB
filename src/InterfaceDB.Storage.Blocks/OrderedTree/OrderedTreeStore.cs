// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Transactions;
using static InterfaceDB.Engine.Storage.Records.Mutation;
using static InterfaceDB.Engine.Storage.Records.StoreFile;

namespace InterfaceDB.Engine.Storage.Orion;

/// <summary>
/// Immutable packed leaves with an ordinal fence-key tree. A commit appends a
/// replacement path and a root. Readers keep their original root across writes.
/// Only the internal directory and the bounded hot leaf cache stay resident.
/// </summary>
internal sealed partial class OrderedTreeStore : IOrderedTreeStore, IStorageCommitBarrier, IMutationTarget, IJournalRecordSession<OrderedTreeRecord, long>
{
    internal const string FileName = "records.idbtree";
    private const int FileHeader = 64, Header = 24, Trailer = 32, NodeOverhead = 12;
    private const int Fanout = 32, MaxDepth = 24;
    private const uint FrameMagic = 0x31584E54, CommitMagic = 0x31544D43;
    private const uint LeafMagic = 0x3146414C, BranchMagic = 0x314E5242, OverflowMagic = 0x31564F46;

    private readonly record struct Address(long Offset, int Bytes);
    private sealed record Node(Address Address, string High, int Count, int Maximum, int Height, Node[]? Children);
    private readonly record struct Entry(string Key, ReadOnlyMemory<byte> Value, long Overflow, int Length);
    public StorageCommitInfo CommitInfo { get; }
    private readonly StoreFile _file;
    private readonly OrderedTreeStoreOptions _options;
    private readonly IPageCache<Entry[]> _cache;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly SharedPutWriter _puts;
    private readonly Lock _sync = new();
    private readonly ReadSlots _reads;
    private Node? _root;
    private long _end, _sequence, _tailRemoved, _leafReads, _cacheHits, _overflowReads, _combinedPuts, _sharedFlushes;
    private Exception? _fault;

    private OrderedTreeStore(StoreFile file, OrderedTreeStoreOptions options)
    {
        (_file, _options) = (file, options);
        CommitInfo = file.CommitInfo(StorageLog.OrderedTree, options.CommitMethod);
        _reads = new(options.MaximumParallelReads);
        _cache = (options.CacheFactory ?? PageCacheFactory.Default).Create<Entry[]>(options.CacheBytes)
            ?? throw new InvalidOperationException("The page cache factory returned no cache.");
        _puts = new(_writer, Math.Min(options.MaximumPutsPerFlush, options.MaximumBatchRecords),
            options.MaximumBatchBytes, (changes, token) => CommitLocked(changes, token, singlePuts: true));
    }

    internal static OrderedTreeStore Open(string directory, OrderedTreeStoreOptions options,
        IDurableFileSystem files, ISegmentWindowReader reader, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        token.ThrowIfCancellationRequested();
        var file = StoreFile.Open(directory, FileName, "tree.lock", () =>
        {
            var bytes = new byte[FileHeader];
            "IDBTRE01"u8.CopyTo(bytes);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), 1);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), options.LeafBytes);
            Guid.NewGuid().TryWriteBytes(bytes.AsSpan(16));
            Seal(bytes);
            return PreparedJournal.ForNew(files, StorageLog.OrderedTree)?.Stamp(bytes) ?? bytes;
        }, files, reader, options.Writes);
        try { return Attach(file, options, token); }
        catch { file.Dispose(); throw; }
    }

    private static OrderedTreeStore Attach(StoreFile file, OrderedTreeStoreOptions options, CancellationToken token)
    {
        var store = new OrderedTreeStore(file, options);
        store.Recover(token);
        return store;
    }

    internal static ValueTask<CompactionResult> CompactAsync(string directory, OrderedTreeStoreOptions options,
        IDurableFileSystem files, ISegmentWindowReader reader, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        return OfflineCompaction.RunAsync<OrderedTreeRecord>(directory, FileName, "tree.lock", FileHeader, files, reader,
            options.MaximumBatchRecords, options.MaximumBatchBytes, options.MaximumKeyBytes,
            (file, ct) => Attach(file, options, ct), static row => (row.Key, row.Payload), token);
    }

    public OrderedTreeStatistics Statistics
    {
        get
        {
            lock (_sync)
            {
                ThrowIfUnavailable();
                return new(_root?.Count ?? 0, _root?.Height ?? 0, _end, _sequence, _tailRemoved,
                    Interlocked.Read(ref _leafReads), Interlocked.Read(ref _cacheHits), _cache.Bytes,
                    Interlocked.Read(ref _overflowReads), _combinedPuts, _sharedFlushes);
            }
        }
    }

    public void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(_reads.IsClosing, this);
        ThrowIfFaulted();
    }

    private void ThrowIfFaulted()
    {
        if (Volatile.Read(ref _fault) is { } fault)
            throw new IOException("Ordered tree outcome is uncertain or data is corrupt. Dispose and reopen for recovery.", fault);
    }

    public (string Key, byte[] Payload) Unpack(OrderedTreeRecord record) => (record.Key, record.Payload);

    public bool IsCapacityRejection(Exception error, bool staging)
    {
        if (error is not StorageAdmissionException) return false;
        // Even a provider-supplied exception during durable publication is uncertain.
        return Volatile.Read(ref _fault) is null;
    }

    // A checkpoint also confirms writes acknowledged before a disk flush.
    public async ValueTask<long> CheckpointAsync(CancellationToken cancellationToken)
    {
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable();
            try { _file.FlushPending(); }
            catch (Exception error) { Volatile.Write(ref _fault, error); throw; }
            return _sequence;
        }
        finally { _writer.Release(); }
    }

    int IMutationTarget.BatchRecordLimit => _options.MaximumBatchRecords;
    int IMutationTarget.BatchByteLimit => _options.MaximumBatchBytes;
    StorageAdmissionException IMutationTarget.Reject(string reason) => new(reason);
    void IMutationTarget.ValidateMutation(string key, int? length) => ValidateMutation(key, length);

    private void ValidateMutation(string key, int? length)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key.Length > _options.MaximumKeyBytes || Utf8.GetByteCount(key) > _options.MaximumKeyBytes)
            throw new StorageAdmissionException("Key exceeds the configured UTF-8 limit.");
        if (length > _options.MaximumRecordBytes)
            throw new StorageAdmissionException("Record exceeds the configured byte limit.");
    }

    public ValueTask SaveOwnedAsync(string key, byte[] payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ValidateMutation(key, payload.Length);
        ThrowIfUnavailable();
        return _puts.SaveAsync(new(key, payload), cancellationToken);
    }

    public async ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        ValidateMutation(key, null);
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The writer already owns the file lifetime. It need not wait for
            // a reader slot to examine the current immutable tree.
            if (!Contains(Capture(cancellationToken), key, cancellationToken)) return false;
            CommitLocked([new(key, null)], cancellationToken);
            return true;
        }
        finally { _writer.Release(); }
    }

    public ValueTask<IOwnedRecordBatch> BeginBatchAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfUnavailable();
        return ValueTask.FromResult<IOwnedRecordBatch>(new MutationBatch(this));
    }

    async ValueTask IMutationTarget.CommitAsync(Mutation[] mutations, CancellationToken token)
    {
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try { CommitLocked(mutations, token); }
        finally { _writer.Release(); }
    }

    private void CommitLocked(Mutation[] changes, CancellationToken token, bool singlePuts = false)
    {
        ThrowIfUnavailable();
        token.ThrowIfCancellationRequested();
        if (changes.Length == 0) return;
        var sequence = checked(_sequence + 1);
        // Reserve room once for large payloads. Small edits still grow a small
        // buffer on demand, independent of the configured maximum transaction.
        var estimate = changes.Sum(static edit => edit.StagedBytes + 18);
        var initial = estimate < 65_536 ? 0 : Math.Min(_options.MaximumCommitBytes, estimate + 2 * _options.LeafBytes);
        using var frame = new Frame(_end, _options.MaximumCommitBytes, initial);
        // Only the writer changes the root. Building its replacement may read
        // several old leaves, so keep that I/O outside the publication lock.
        var level = Rewrite(Capture(token), changes, frame, token);
        while (level.Count > 1) level = PackBranches(level, frame);
        var next = level.Count == 0 ? null : level[0];
        while (next?.Children is { Length: 1 } child) next = child[0];
        if (next?.Count > _options.MaximumRecords)
            throw new StorageAdmissionException("Tree record limit exceeded.");
        var bytes = frame.Complete(sequence, next);
        ThrowIfFaulted();
        token.ThrowIfCancellationRequested();
        try
        {
            _file.WriteAndFlush(bytes, _end, StorageLog.OrderedTree);
            lock (_sync)
            {
                ThrowIfUnavailable();
                // The immutable root and its byte budgets must become visible together.
                if (_journalIndex is { } journal)
                {
                    try
                    {
                        foreach (var change in changes) journal.Publish(change.Key, change.Payload?.Length);
                    }
                    catch (Exception error)
                    {
                        // Latch an incomplete index before releasing the publication lock.
                        Volatile.Write(ref _fault, error);
                        throw;
                    }
                }
                _root = next;
                _sequence = sequence;
                _end += bytes.Length;
                if (singlePuts && changes.Length > 1)
                {
                    _combinedPuts += changes.Length;
                    _sharedFlushes++;
                }
            }
        }
        catch (Exception error) { Volatile.Write(ref _fault, error); throw; }
    }

    public async ValueTask FlushCommitsAsync(CancellationToken cancellationToken = default)
        => _ = await ((ICheckpointStore<long>)this).CheckpointAsync(cancellationToken).ConfigureAwait(false);

    public async ValueTask DisposeAsync()
    {
        await _writer.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_reads.IsClosing) return;
            await _reads.CloseAsync().ConfigureAwait(false);
            lock (_sync) _root = null;
            _cache.Clear();
            _file.Dispose();
        }
        finally { _writer.Release(); }
    }
}
