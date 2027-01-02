// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Records;
using static InterfaceDB.Engine.Storage.Records.Mutation;
using static InterfaceDB.Engine.Storage.Records.StoreFile;

namespace InterfaceDB.Engine.Storage.Titan;

/// <summary>
/// Immutable, checksummed block groups. One complete group is one atomic commit. The
/// directory is rebuilt on open; only incomplete final groups are discarded. This is
/// an independent experimental format, not an implementation of InterSystems globals.
/// </summary>
public sealed partial class BlockStore : IBlockStore, IStorageCommitBarrier, IRecordPayloadComparer
{
    internal const int FileHeaderBytes = 64;
    internal const int PageHeaderBytes = 28;
    private const uint PageMagic = 0x314B4C42;
    internal const string FileName = "records.idbblocks";
    public StorageCommitInfo CommitInfo { get; }
    private readonly StoreFile _file;
    private readonly BlockStoreOptions _options;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly SharedPutWriter _puts;
    private long _combinedPuts, _sharedFlushes;
    private readonly IPageCache<byte[]> _cache;
    private readonly Dictionary<string, Location> _index = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();
    private readonly ReadSlots _reads;
    private long _sequence, _end, _recoveryPages, _pageReads, _cacheHits, _tailRemoved, _windowHits;
    private Exception? _fault;
    private int PageCapacity => _options.BlockSize - PageHeaderBytes - 4;
    private readonly record struct Location(long GroupOffset, long Sequence, int Offset, int Length);

    private BlockStore(StoreFile file, BlockStoreOptions options)
    {
        (_file, _options) = (file, options);
        CommitInfo = file.CommitInfo(StorageLog.Titan, options.CommitMethod);
        _reads = new(options.MaximumParallelReads);
        _cache = (options.CacheFactory ?? PageCacheFactory.Default).Create<byte[]>(options.CacheBytes)
            ?? throw new InvalidOperationException("The page cache factory returned no cache.");
        _puts = new(_writer, Math.Min(options.MaximumPutsPerFlush, options.MaximumBatchRecords),
            options.MaximumBatchBytes, CommitPuts);
    }

    internal static BlockStore Open(string directory, BlockStoreOptions options,
        IDurableFileSystem files, ISegmentWindowReader reader, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        token.ThrowIfCancellationRequested();
        var file = StoreFile.Open(directory, FileName, "blocks.lock", () =>
        {
            bool aligned = options.Writes.Path == StorageWritePath.PreferDirect;
            var header = new byte[aligned ? AlignedHeader : FileHeaderBytes];
            "IDBBLK01"u8.CopyTo(header);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), aligned ? AlignedVersion : 1);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), options.BlockSize);
            Guid.NewGuid().TryWriteBytes(header.AsSpan(16, 16));
            Seal(header.AsSpan(0, FileHeaderBytes));
            if (aligned) return header;
            return PreparedJournal.ForNew(files, StorageLog.Titan)?.Stamp(header) ?? header;
        }, files, reader, options.Writes);
        try { return Attach(file, options, token); }
        catch { file.Dispose(); throw; }
    }

    private static BlockStore Attach(StoreFile file, BlockStoreOptions options, CancellationToken token)
    {
        var store = new BlockStore(file, options);
        store.Recover(token);
        return store;
    }

    internal static ValueTask<CompactionResult> CompactAsync(string directory, BlockStoreOptions options,
        IDurableFileSystem files, ISegmentWindowReader reader, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        return OfflineCompaction.RunAsync<BlockRecord>(directory, FileName, "blocks.lock", FileHeaderBytes, files, reader,
            options.MaximumBatchRecords, options.MaximumBatchBytes, options.MaximumKeyBytes,
            (file, ct) => Attach(file, options, ct), static row => (row.Key, row.Payload), token);
    }

    public BlockStoreStatistics Statistics
    {
        get
        {
            lock (_sync)
            {
                ThrowIfUnavailable();
                return new(_index.Count, _end, _sequence, _recoveryPages,
                    Interlocked.Read(ref _pageReads), Interlocked.Read(ref _cacheHits), _cache.Bytes,
                    _tailRemoved, Interlocked.Read(ref _windowHits))
                {
                    CombinedPuts = Interlocked.Read(ref _combinedPuts),
                    SharedFlushes = Interlocked.Read(ref _sharedFlushes)
                };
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
            throw new IOException("Block store outcome is uncertain or data is corrupt. Dispose and reopen for recovery.", fault);
    }

    private int ValidateMutation(string key, int? length)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        int keyBytes;
        if (key.Length > _options.MaximumKeyBytes || (keyBytes = Utf8.GetByteCount(key)) > _options.MaximumKeyBytes)
            throw new BlockStoreAdmissionException("Key exceeds the configured UTF-8 limit.");
        if (length > _options.MaximumRecordBytes)
            throw new BlockStoreAdmissionException("Record exceeds the configured byte limit.");
        return keyBytes;
    }

    public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default)
        => GetAsync(key, null, cancellationToken);

    async ValueTask<bool> IRecordPayloadComparer.MatchesPayloadAsync(string key, byte[] candidate, CancellationToken token)
    {
        var comparison = RecordPayloadRead.Compare(candidate);
        var result = await ReadPointAsync(key, null, token, comparison).ConfigureAwait(false);
        return comparison.Matched(result);
    }

    private ValueTask<byte[]?> GetAsync(string key, ReadSnapshot? snapshot, CancellationToken cancellationToken,
        byte[]? candidate = null) => ReadPointAsync(key, snapshot, cancellationToken, new(candidate));

    private async ValueTask<byte[]?> ReadPointAsync(string key, ReadSnapshot? snapshot, CancellationToken cancellationToken,
        RecordPayloadRead request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        using var read = await _reads.EnterAsync(cancellationToken).ConfigureAwait(false);
        Location location;
        lock (_sync)
        {
            ThrowIfUnavailable();
            if (!Locate(key, snapshot, out location)) return null;
        }
        var bytes = ReadPayload(location, cancellationToken, request: request);
        ThrowIfFaulted();
        return bytes;
    }

    public ValueTask<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken = default)
        => ContainsKeyAsync(key, null, cancellationToken);

    private ValueTask<bool> ContainsKeyAsync(string key, ReadSnapshot? snapshot, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfUnavailable();
            return ValueTask.FromResult(Locate(key, snapshot, out _));
        }
    }

    public ValueTask<IReadOnlyList<BlockRecord>> ReadManyAsync(IReadOnlyList<string> keys,
        CancellationToken cancellationToken = default)
        => ReadManyAsync(keys, null, cancellationToken);

    private async ValueTask<IReadOnlyList<BlockRecord>> ReadManyAsync(IReadOnlyList<string> keys,
        ReadSnapshot? snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        snapshot?.ThrowIfUnavailable();
        cancellationToken.ThrowIfCancellationRequested();
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            distinct.Add(key);
        }

        using var read = await _reads.EnterAsync(cancellationToken).ConfigureAwait(false);
        // One directory version for the entire request. Sorting, verified page
        // reads and copying use immutable offsets outside the publication lock.
        List<KeyValuePair<string, Location>> selected;
        lock (_sync)
        {
            ThrowIfUnavailable();
            selected = new(Math.Min(distinct.Count, _index.Count));
            foreach (var key in distinct)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Locate(key, snapshot, out var location)) selected.Add(new(key, location));
            }
        }
        selected.Sort(CompareLocations);
        var result = new BlockRecord[selected.Count];
        var window = new PageReadCursor();
        for (var i = 0; i < selected.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result[i] = new(selected[i].Key, ReadPayload(selected[i].Value, cancellationToken, window));
        }
        ThrowIfFaulted();
        return result;
    }

    private static int CompareLocations(KeyValuePair<string, Location> left, KeyValuePair<string, Location> right)
    {
        var byGroup = left.Value.GroupOffset.CompareTo(right.Value.GroupOffset);
        return byGroup != 0 ? byGroup : left.Value.Offset.CompareTo(right.Value.Offset);
    }

    public ValueTask<int> CountAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfUnavailable();
            return ValueTask.FromResult(_index.Count);
        }
    }

    public async ValueTask<IReadOnlyList<string>> GetKeysSnapshotAsync(CancellationToken cancellationToken = default)
        => (await GetKeyInventoryAsync(cancellationToken).ConfigureAwait(false)).Keys;

    public ValueTask<KeyInventory> GetKeyInventoryAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfUnavailable();
            return ValueTask.FromResult(new KeyInventory(_index.Keys.ToArray(),
                _index.Count == 0 ? 0 : _index.Values.Max(v => v.Length)));
        }
    }

    public async IAsyncEnumerable<BlockRecord> StreamAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var batch in StreamBatchesAsync(cancellationToken).ConfigureAwait(false))
            foreach (var record in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return record;
            }
    }

    public async IAsyncEnumerable<IReadOnlyList<BlockRecord>> StreamBatchesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyList<BlockRecord>>>? readWindow = null)
    {
        KeyValuePair<string, Location>[] membership;
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfUnavailable();
            membership = _index.ToArray();
        }
        // Initial loads are usually already ordered. Sort only after a rewrite
        // disturbed physical locality, and do the work outside the read gate.
        for (var i = 1; i < membership.Length; i++)
        {
            if (CompareLocations(membership[i - 1], membership[i]) <= 0) continue;
            Array.Sort(membership, CompareLocations);
            break;
        }
        for (var start = 0; start < membership.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = 0;
            long bytes = 0;
            while (start + count < membership.Length && count < _options.ScanBatchRecords)
            {
                var nextBytes = bytes + membership[start + count].Value.Length;
                if (count != 0 && nextBytes > _options.MaximumBatchBytes) break;
                bytes = nextBytes;
                count++;
            }
            IReadOnlyList<BlockRecord> result;
            if (readWindow is not null)
            {
                ThrowIfUnavailable();
                var keys = new string[count];
                for (var i = 0; i < count; i++) keys[i] = membership[start + i].Key;
                result = await readWindow(keys, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                using var read = await _reads.EnterAsync(cancellationToken).ConfigureAwait(false);
                ThrowIfUnavailable();
                var records = new BlockRecord[count];
                var window = new PageReadCursor();
                for (var i = 0; i < count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = membership[start + i];
                    records[i] = new(entry.Key, ReadPayload(entry.Value, cancellationToken, window));
                }
                result = records;
                ThrowIfFaulted();
            }
            // No engine gate or read lease crosses yield: callers may save while enumerating.
            yield return result;
            start += count;
        }
    }

    // Only the writer owns append offsets. Committed locators are immutable.
    // Reads can use the old directory until the barrier and publication finish.
    private void CommitLocked(Mutation[] mutations, CancellationToken token)
    {
        ThrowIfUnavailable();
        token.ThrowIfCancellationRequested();
        if (mutations.Length == 0) return;
        if (mutations.Length > _options.MaximumBatchRecords) throw new BlockStoreAdmissionException("Batch record limit exceeded.");
        var bodyLength = 4;
        var resultingCount = _index.Count;
        var layout = new (int KeyBytes, int Offset)[mutations.Length];
        for (int i = 0; i < mutations.Length; i++)
        {
            var m = mutations[i];
            var keyBytes = ValidateMutation(m.Key, m.Payload?.Length);
            layout[i].KeyBytes = keyBytes;
            bodyLength = checked(bodyLength + 8 + keyBytes + (m.Payload?.Length ?? 0));
            var exists = _index.ContainsKey(m.Key);
            if (m.Payload is null && exists) resultingCount--;
            if (m.Payload is not null && !exists) resultingCount++;
        }
        if (bodyLength > _options.MaximumBatchBytes || resultingCount > _options.MaximumRecords)
            throw new BlockStoreAdmissionException("Batch byte or store record limit exceeded.");
        var sequence = checked(_sequence + 1);
        var pages = checked((bodyLength + PageCapacity - 1) / PageCapacity);
        var frame = new byte[checked(pages * _options.BlockSize)];
        // Write the logical body straight into the final frame. Even the length
        // fields may straddle a page boundary, so all fragments use this cursor.
        var position = 0;
        void Append(ReadOnlySpan<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                var within = position % PageCapacity;
                var offset = position / PageCapacity * _options.BlockSize + PageHeaderBytes + within;
                var take = Math.Min(PageCapacity - within, bytes.Length);
                bytes[..take].CopyTo(frame.AsSpan(offset, take));
                position += take;
                bytes = bytes[take..];
            }
        }
        Span<byte> lengths = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(lengths, mutations.Length);
        Append(lengths[..4]);
        for (var i = 0; i < mutations.Length; i++)
        {
            var m = mutations[i];
            var keyBytes = layout[i].KeyBytes;
            BinaryPrimitives.WriteInt32LittleEndian(lengths, keyBytes);
            BinaryPrimitives.WriteInt32LittleEndian(lengths[4..], m.Payload?.Length ?? -1);
            Append(lengths);
            var within = position % PageCapacity;
            if (keyBytes <= PageCapacity - within)
            {
                var offset = position / PageCapacity * _options.BlockSize + PageHeaderBytes + within;
                position += Utf8.GetBytes(m.Key, frame.AsSpan(offset, keyBytes));
            }
            else Append(Utf8.GetBytes(m.Key));
            layout[i].Offset = position;
            if (m.Payload is not null) Append(m.Payload);
        }
        if (position != bodyLength) throw new InvalidDataException("Block encoded to an unexpected length.");
        for (var i = 0; i < pages; i++)
        {
            var page = frame.AsSpan(i * _options.BlockSize, _options.BlockSize);
            BinaryPrimitives.WriteUInt32LittleEndian(page, PageMagic);
            BinaryPrimitives.WriteInt64LittleEndian(page[4..], sequence);
            BinaryPrimitives.WriteInt32LittleEndian(page[12..], i);
            BinaryPrimitives.WriteInt32LittleEndian(page[16..], pages);
            var used = Math.Min(PageCapacity, bodyLength - i * PageCapacity);
            BinaryPrimitives.WriteInt32LittleEndian(page[20..], used);
            BinaryPrimitives.WriteInt32LittleEndian(page[24..], bodyLength);
            Seal(page);
        }
        token.ThrowIfCancellationRequested();
        ThrowIfFaulted();
        // No cancellation after the first write. A barrier failure has an uncertain outcome.
        try
        {
            _file.WriteAndFlush(frame, _end, StorageLog.Titan);
            lock (_sync)
            {
                ThrowIfUnavailable();
                RetireGeneration();
                for (int i = 0; i < mutations.Length; i++)
                {
                    var m = mutations[i];
                    PublishLocation(m.Key, m.Payload is null ? null : new(_end, sequence, layout[i].Offset, m.Payload.Length));
                }
                _end += frame.Length;
                _sequence = sequence;
            }
        }
        catch (Exception error) { Volatile.Write(ref _fault, error); throw; }
    }

    // A physically ordered read window needs at most the most recently visited page.
    // This also amortizes reads with CacheBytes=0; it retains nothing across operations.
    private sealed class PageReadCursor
    {
        public long Offset = -1;
        public byte[]? Page;
    }

    private byte[] ReadPayload(Location location, CancellationToken token, PageReadCursor? window = null,
        RecordPayloadRead request = default, PageObservation? observation = null)
    {
        var candidate = request.Candidate;
        var result = candidate?.Length == location.Length ? candidate :
            request.CompareOnly ? [] : new byte[location.Length];
        if (_options.CacheBytes < _options.BlockSize) window ??= new PageReadCursor();
        var position = location.Offset;
        var written = 0;
        while (written < location.Length)
        {
            token.ThrowIfCancellationRequested();
            var pageNumber = position / PageCapacity;
            var inPage = position % PageCapacity;
            var offset = location.GroupOffset + (long)pageNumber * _options.BlockSize;
            byte[] page;
            if (window is not null && window.Offset == offset)
            {
                page = window.Page!;
                Interlocked.Increment(ref _windowHits);
            }
            else if (!_cache.TryGet(offset, out page!))
            {
                // The previous page is disposable only when the LRU cannot
                // retain it. A page visible in the cache must never be reused.
                page = _options.CacheBytes < _options.BlockSize && window?.Page is { } reusable
                    ? reusable : new byte[_options.BlockSize];
                try
                {
                    _file.ReadExactly(page, offset, token);
                    Interlocked.Increment(ref _pageReads);
                    ValidatePage(page, location.Sequence, pageNumber);
                }
                catch (InvalidDataException error) { Volatile.Write(ref _fault, error); throw; }
                _cache.Add(offset, page, page.Length);
            }
            else Interlocked.Increment(ref _cacheHits);
            if (window is not null) { window.Offset = offset; window.Page = page; }
            if (observation is { IsValid: true }) _cache.Observe(offset, page, observation);
            var count = Math.Min(location.Length - written, PageCapacity - inPage);
            // A page only enters the cache after its sequence, checksum and ordinal
            // have been verified. Its append-only offset never changes under a read lease.
            var source = page.AsSpan(PageHeaderBytes + inPage, count);
            if (ReferenceEquals(result, candidate) && !source.SequenceEqual(result.AsSpan(written, count)))
            {
                // A mismatch ends the comparison but still validate all remaining pages.
                if (request.CompareOnly) result = [];
                else
                {
                    // Previous fragments matched exactly. Never mutate a retained buffer.
                    var copy = new byte[result.Length];
                    result.AsSpan(0, written).CopyTo(copy);
                    result = copy;
                }
            }
            if (!request.CompareOnly && !ReferenceEquals(result, candidate)) source.CopyTo(result.AsSpan(written));
            position += count;
            written += count;
        }
        return result;
    }

    private void ValidatePage(ReadOnlySpan<byte> page, long sequence, int ordinal)
    {
        VerifyChecksum(page);
        var pages = BinaryPrimitives.ReadInt32LittleEndian(page[16..]);
        var used = BinaryPrimitives.ReadInt32LittleEndian(page[20..]);
        var length = BinaryPrimitives.ReadInt32LittleEndian(page[24..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(page) != PageMagic
            || BinaryPrimitives.ReadInt64LittleEndian(page[4..]) != sequence
            || BinaryPrimitives.ReadInt32LittleEndian(page[12..]) != ordinal
            || length < 4 || length > _options.MaximumBatchBytes
            || pages != (length + PageCapacity - 1) / PageCapacity || ordinal >= pages
            || used != Math.Min(PageCapacity, length - ordinal * PageCapacity))
            throw new InvalidDataException("Invalid block group header.");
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
            lock (_sync)
            {
                _index.Clear();
                _currentGeneration = null;
                _olderGenerations.Clear();
            }
            _cache.Clear();
            _file.Dispose();
        }
        finally { _writer.Release(); }
    }
}
