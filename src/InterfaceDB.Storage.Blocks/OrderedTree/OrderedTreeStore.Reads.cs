// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Runtime.CompilerServices;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Repositories.Adapters.Embedded;

namespace InterfaceDB.Engine.Storage.Orion;

internal sealed partial class OrderedTreeStore : IRecordPayloadComparer
{
    // A single checked node read helped small overflow objects. At larger
    // sizes the extra copy and pool clearing outweighed the saved calls.
    private const int SmallOverflowPayload = 16 * 1024;

    private void CacheLeaf(Address address, Entry[] entries)
    {
        if (_options.CacheBytes == 0) return;
        var charge = address.Bytes + 96;
        foreach (var entry in entries) charge += 72 + entry.Key.Length * 2;
        _cache.Add(address.Offset, entries, charge);
    }

    private Entry[] LoadLeaf(Node node, CancellationToken token)
    {
        if (_cache.TryGet(node.Address.Offset, out var entries))
        {
            Interlocked.Increment(ref _cacheHits);
            return entries;
        }
        try
        {
            var bytes = ReadNode(node.Address, token);
            entries = DecodeLeaf(bytes, node.Address.Offset);
            if (entries.Length != node.Count || entries[^1].Key != node.High)
                throw new InvalidDataException("Leaf contents disagree with the committed tree.");
            Interlocked.Increment(ref _leafReads);
            CacheLeaf(node.Address, entries);
            return entries;
        }
        catch (InvalidDataException error) { Volatile.Write(ref _fault, error); throw; }
    }

    private byte[] CopyValue(Entry entry, CancellationToken token, RecordPayloadRead request = default)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (entry.Overflow == 0)
                return request.Capture(entry.Value.Span);
            // Only rent a larger window when a verified match can avoid an owned copy.
            // Larger objects retain the streaming path and its bounded working space.
            if (entry.Length <= SmallOverflowPayload || ((request.CompareOnly || request.Candidate?.Length == entry.Length) && entry.Length <= 1024 * 1024))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(entry.Length + NodeOverhead);
                try
                {
                    ReadWholeOverflow(entry, buffer, token);
                    var payload = buffer.AsSpan(8, entry.Length);
                    return request.Capture(payload);
                }
                finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
            }
            if (request.CompareOnly)
            {
                var scratch = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try { return ReadOverflowChunks(entry, scratch, token, request.Candidate) ? request.Candidate! : []; }
                finally { ArrayPool<byte>.Shared.Return(scratch, clearArray: true); }
            }
            var value = new byte[entry.Length];
            ReadOverflowChunks(entry, value, token);
            return request.Candidate is { } candidate && value.AsSpan().SequenceEqual(candidate) ? candidate : value;
        }
        catch (InvalidDataException error) { Volatile.Write(ref _fault, error); throw; }
    }

    private static int FirstChild(Node[] children, string lower)
    {
        var lo = 0;
        var hi = children.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (string.CompareOrdinal(children[mid].High, lower) < 0) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private static Node? FindLeaf(Node? node, string key)
    {
        if (node is null || string.CompareOrdinal(key, node.High) > 0) return null;
        while (node.Children is { } children) node = children[FirstChild(children, key)];
        return node;
    }

    private static Entry? FindEntry(Entry[] entries, string key)
    {
        var lo = 0;
        var hi = entries.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            var comparison = string.CompareOrdinal(entries[mid].Key, key);
            if (comparison == 0) return entries[mid];
            if (comparison < 0) lo = mid + 1;
            else hi = mid;
        }
        return null;
    }

    public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default)
        => ReadVerifiedAsync(key, null, cancellationToken);

    public ValueTask<byte[]?> ReadVerifiedAsync(string key, byte[]? candidate, CancellationToken cancellationToken)
        => ReadFromRootAsync(key, new(candidate), cancellationToken, null);

    async ValueTask<bool> IRecordPayloadComparer.MatchesPayloadAsync(string key, byte[] candidate, CancellationToken token)
    {
        var request = RecordPayloadRead.Compare(candidate);
        var result = await ReadFromRootAsync(key, request, token, null).ConfigureAwait(false);
        return request.Matched(result);
    }

    private async ValueTask<byte[]?> ReadFromRootAsync(string key, RecordPayloadRead request, CancellationToken cancellationToken,
        JournalReader? journal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        using var read = await _reads.EnterAsync(cancellationToken).ConfigureAwait(false);
        var leaf = FindLeaf(journal is null ? Capture(cancellationToken) : journal.Root, key);
        var value = leaf is not null && FindEntry(LoadLeaf(leaf, cancellationToken), key) is { } item
            ? CopyValue(item, cancellationToken, request) : null;
        ThrowIfFaulted();
        return value;
    }

    private bool Contains(Node? root, string key, CancellationToken token)
        => FindLeaf(root, key) is { } leaf && FindEntry(LoadLeaf(leaf, token), key).HasValue;

    public async ValueTask<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        using var read = await _reads.EnterAsync(cancellationToken).ConfigureAwait(false);
        var found = Contains(Capture(cancellationToken), key, cancellationToken);
        ThrowIfFaulted();
        return found;
    }

    public ValueTask<IReadOnlyList<OrderedTreeRecord>> ReadManyAsync(IReadOnlyList<string> keys,
        CancellationToken cancellationToken = default)
        => ReadManyFromRootAsync(keys, cancellationToken, null);

    private async ValueTask<IReadOnlyList<OrderedTreeRecord>> ReadManyFromRootAsync(IReadOnlyList<string> keys,
        CancellationToken cancellationToken, JournalReader? journal)
    {
        ArgumentNullException.ThrowIfNull(keys);
        cancellationToken.ThrowIfCancellationRequested();
        var sorted = keys.ToArray();
        Array.Sort(sorted, StringComparer.Ordinal);
        using var read = await _reads.EnterAsync(cancellationToken).ConfigureAwait(false);
        var root = journal is null ? Capture(cancellationToken) : journal.Root;
        var result = new List<OrderedTreeRecord>(Math.Min(sorted.Length, root?.Count ?? 0));
        var cursor = new LeafCursor(this, root);
        string? previous = null;
        foreach (var key in sorted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            if (key == previous) continue;
            previous = key;
            if (cursor.Find(key, cancellationToken) is { } entry)
                result.Add(new(key, CopyValue(entry, cancellationToken)));
            else if (cursor.Exhausted) break;
        }
        ThrowIfFaulted();
        return result;
    }

    private ref struct LeafCursor(OrderedTreeStore store, Node? root)
    {
        private Node? _leaf;
        private Entry[] _entries = [];
        internal bool Exhausted => _leaf is null;

        // Keys are visited in ordinal order, so a leaf is loaded at most once.
        internal Entry? Find(string key, CancellationToken token)
        {
            if (_leaf is null || string.CompareOrdinal(key, _leaf.High) > 0)
            {
                _leaf = FindLeaf(root, key);
                if (_leaf is null) return null;
                _entries = store.LoadLeaf(_leaf, token);
            }
            return FindEntry(_entries, key);
        }
    }

    private OrderedTreeRecord[] ReadComplete(Node? root, ReadOnlySpan<string> keys, CancellationToken token)
    {
        var sorted = ArrayPool<string>.Shared.Rent(keys.Length);
        int[]? order = null;
        try
        {
            order = ArrayPool<int>.Shared.Rent(keys.Length);
            keys.CopyTo(sorted);
            for (int i = 0; i < keys.Length; i++) order[i] = i;
            sorted.AsSpan(0, keys.Length).Sort(order.AsSpan(0, keys.Length), StringComparer.Ordinal);
            var result = new OrderedTreeRecord[keys.Length];
            var cursor = new LeafCursor(this, root);
            for (int i = 0; i < keys.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var key = sorted[i];
                var entry = cursor.Find(key, token)
                    ?? throw new InvalidDataException("A live journal key is missing from the pinned tree.");
                result[order[i]] = new(key, CopyValue(entry, token));
            }
            ThrowIfFaulted();
            return result;
        }
        finally
        {
            ArrayPool<string>.Shared.Return(sorted, clearArray: true);
            if (order is not null) ArrayPool<int>.Shared.Return(order);
        }
    }

    private Node? Capture(CancellationToken token)
    {
        lock (_sync)
        {
            ThrowIfUnavailable();
            token.ThrowIfCancellationRequested();
            return _root;
        }
    }

    public ValueTask<int> CountAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Capture(cancellationToken)?.Count ?? 0);

    public async ValueTask<IReadOnlyList<string>> GetKeysSnapshotAsync(CancellationToken cancellationToken = default)
        => (await GetKeyInventoryAsync(cancellationToken).ConfigureAwait(false)).Keys;

    // A null root is a real (empty) generation. Each operation takes its usual read
    // slot, so an idle view cannot keep the file open or exhaust the reader budget.
    private sealed class JournalReader(OrderedTreeStore store, Node? root, JournalReadIndex<OrderedTreeRecord, int> index,
        JournalVersions<int>.Lease view)
        : IJournalSnapshotPayloads<OrderedTreeRecord>, IOrderedJournalWindow<OrderedTreeRecord>
    {
        internal Node? Root => root;

        public ValueTask<byte[]?> ReadAsync(string key, byte[]? candidate, CancellationToken token)
            => store.ReadFromRootAsync(key, new(candidate), token, this);

        public async ValueTask<IReadOnlyList<OrderedTreeRecord>?> TryReadCompleteWindowAsync(
            ReadOnlyMemory<string> keys, int byteBudget, CancellationToken cancellationToken)
        {
            // Check sizes before touching the tree. A pinned root cannot change
            // while the sorted leaf walk is in progress.
            using var read = await store._reads.EnterAsync(cancellationToken).ConfigureAwait(false);
            if (!index.Fits(keys.Span, byteBudget, cancellationToken, view, requireAll: true)) return null;
            return store.ReadComplete(root, keys.Span, cancellationToken);
        }

        public ValueTask<IReadOnlyList<OrderedTreeRecord>> ReadManyAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
            => store.ReadManyFromRootAsync(keys, cancellationToken, this);
    }

    private JournalReadIndex<OrderedTreeRecord, int>? _journalIndex;

    public async ValueTask<IJournalReadIndex<OrderedTreeRecord>> OpenJournalIndexAsync(CancellationToken token)
    {
        using var read = await _reads.EnterAsync(token).ConfigureAwait(false);
        var snapshot = Capture(token);
        var sizes = new Dictionary<string, int>(snapshot?.Count ?? 0, StringComparer.Ordinal);
        foreach (var leaf in Leaves(snapshot, null, null))
        {
            token.ThrowIfCancellationRequested();
            foreach (var entry in LoadLeaf(leaf, token)) sizes.Add(entry.Key, entry.Length);
        }
        ThrowIfFaulted();
        return _journalIndex = new(_sync, sizes, static (_, length) => length, static length => length,
            (index, view) => new JournalReader(this, _root, index, view));
    }

    public async ValueTask<KeyInventory> GetKeyInventoryAsync(CancellationToken cancellationToken = default)
    {
        using var read = await _reads.EnterAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = Capture(cancellationToken);
        var keys = new string[snapshot?.Count ?? 0];
        var i = 0;
        foreach (var leaf in Leaves(snapshot, null, null))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in LoadLeaf(leaf, cancellationToken)) keys[i++] = entry.Key;
        }
        ThrowIfFaulted();
        return new KeyInventory(keys, snapshot?.Maximum ?? 0);
    }

    private static IEnumerable<Node> Leaves(Node? node, string? lower, string? upper)
    {
        if (node is null || lower is not null && string.CompareOrdinal(node.High, lower) < 0) yield break;
        if (node.Children is not { } children) { yield return node; yield break; }
        for (var i = lower is null ? 0 : FirstChild(children, lower); i < children.Length; i++)
        {
            var child = children[i];
            foreach (var leaf in Leaves(child, lower, upper)) yield return leaf;
            if (upper is not null && string.CompareOrdinal(child.High, upper) >= 0) yield break;
        }
    }

    private async ValueTask<Entry[]> SnapshotLeafAsync(Node leaf, CancellationToken token)
    {
        using var read = await _reads.EnterAsync(token).ConfigureAwait(false);
        ThrowIfUnavailable();
        token.ThrowIfCancellationRequested();
        var entries = LoadLeaf(leaf, token);
        ThrowIfFaulted();
        return entries;
    }

    public IAsyncEnumerable<OrderedTreeRecord> StreamAllAsync(CancellationToken cancellationToken = default)
        => StreamRangeAsync(null, null, cancellationToken);

    public async IAsyncEnumerable<OrderedTreeRecord> StreamRangeAsync(string? fromInclusive, string? toExclusive,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var batch in Scan(fromInclusive, toExclusive, null, cancellationToken).ConfigureAwait(false))
            foreach (var row in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return row;
            }
    }

    public IAsyncEnumerable<IReadOnlyList<OrderedTreeRecord>> StreamBatchesAsync(CancellationToken cancellationToken,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyList<OrderedTreeRecord>>>? readWindow = null)
        => Scan(null, null, readWindow, cancellationToken);

    private async IAsyncEnumerable<IReadOnlyList<OrderedTreeRecord>> Scan(string? lower, string? upper,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyList<OrderedTreeRecord>>>? readWindow,
        [EnumeratorCancellation] CancellationToken token)
    {
        var snapshot = Capture(token);
        if (lower is not null && upper is not null && string.CompareOrdinal(lower, upper) >= 0) yield break;
        var pending = new List<Entry>(_options.ScanBatchRecords);
        long bytes = 0;
        foreach (var leaf in Leaves(snapshot, lower, upper))
        {
            var entries = await SnapshotLeafAsync(leaf, token).ConfigureAwait(false);
            foreach (var entry in entries)
            {
                if (lower is not null && string.CompareOrdinal(entry.Key, lower) < 0) continue;
                if (upper is not null && string.CompareOrdinal(entry.Key, upper) >= 0) break;
                if (pending.Count == _options.ScanBatchRecords || bytes + entry.Length > _options.MaximumBatchBytes)
                {
                    yield return await MaterializeAsync(pending, readWindow, token).ConfigureAwait(false);
                    pending.Clear();
                    bytes = 0;
                }
                pending.Add(entry);
                bytes += entry.Length;
            }
        }
        if (pending.Count > 0) yield return await MaterializeAsync(pending, readWindow, token).ConfigureAwait(false);
    }

    private async ValueTask<IReadOnlyList<OrderedTreeRecord>> MaterializeAsync(List<Entry> entries,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyList<OrderedTreeRecord>>>? readWindow,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ThrowIfUnavailable();
        if (readWindow is not null)
            return await readWindow(entries.Select(e => e.Key).ToArray(), token).ConfigureAwait(false);
        using var read = await _reads.EnterAsync(token).ConfigureAwait(false);
        ThrowIfUnavailable();
        var rows = new OrderedTreeRecord[entries.Count];
        for (var i = 0; i < rows.Length; i++) rows[i] = new(entries[i].Key, CopyValue(entries[i], token));
        ThrowIfFaulted();
        return rows;
    }
}
