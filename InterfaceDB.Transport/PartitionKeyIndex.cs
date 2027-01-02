// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Networking.Tcp;

public enum PartitionIndexMode { Disabled, Lazy, Eager }

/// <summary>Per-store limits for derived key metadata, never cached permission grants.</summary>
public sealed record PartitionIndexOptions
{
    public PartitionIndexMode Mode { get; init; } = PartitionIndexMode.Lazy;
    public int MaximumKeys { get; init; } = 10_000;
    public int MaximumPartitions { get; init; } = 16;
    public long MaximumEstimatedBytes { get; init; } = 8 * 1024 * 1024;
    /// <summary>Additional scratch limit for one active lease's ordered key walk. Zero disables it.
    /// The smaller of this and MaximumEstimatedBytes applies. No payloads are retained.</summary>
    public long MaximumTraversalBytes { get; init; } = 4 * 1024 * 1024;
    internal void Validate()
    {
        if (!Enum.IsDefined(Mode) || MaximumKeys < 1 || MaximumPartitions < 1 || MaximumEstimatedBytes < 1024
            || MaximumTraversalBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(PartitionIndexOptions));
    }
}

public sealed record PartitionIndexStatistics(long Hits, long Misses, long Evictions, long Fallbacks,
    int CachedKeys, int CachedPartitions, long EstimatedBytes);
public sealed record PartitionKeyPage(int PartitionCount, IReadOnlyList<string> Keys);

/// <summary>
/// Derived ordinal key selection. The owner serializes calls with its commit gate and supplies
/// exclusively owned committed keys. Null means use the provider's ordinary enumeration path.
/// ApplyCommitted is called only after the durable commit. Invalidate discards all derived state.
/// </summary>
public interface IPartitionKeyIndex
{
    /// <summary>True only when every selected array is transferred to the caller and never reused or mutated by this index.
    /// The default protects in-flight pages from producers that recycle their buffers.</summary>
    bool TransfersPageOwnership => false;
    void Initialize(Func<IReadOnlyList<string>> committedKeys, CancellationToken cancellationToken);
    PartitionKeyPage? Select(string partition, string? afterKey, int take,
        Func<IReadOnlyList<string>> committedKeys, CancellationToken cancellationToken);
    void ApplyCommitted(IReadOnlyList<EncodedMutation> mutations);
    void Invalidate();
    PartitionIndexStatistics Statistics { get; }
}

/// <summary>Creates an independent index for each store; the factory may be a DI singleton.</summary>
public interface IPartitionKeyIndexFactory { IPartitionKeyIndex Create(); }

public interface IPartitionIndexDiagnostics { PartitionIndexStatistics PartitionIndexStatistics { get; } }

// An empty scope on the public index means physical access. Only opt in to a
// shared-only view through a separate capability. Both use the same memory budget.
internal interface ISharedKeyIndex
{
    PartitionKeyPage? SelectShared(string? afterKey, int take,
        Func<IReadOnlyList<string>> committedKeys, CancellationToken cancellationToken);
}

// An ordered walk is owned by a single server lease. Neither the cursor nor
// the generation is an access grant. The store still verifies every page.
internal sealed class PartitionKeyTraversal(TransportLimits? limits = null) : IDisposable
{
    // Immutable for this lease, including when a cursor restarts. Leave space
    // for the wire envelope and the continuation key on the smaller peer.
    internal int MaximumPageBytes { get; } = limits is null ? int.MaxValue
        : limits.MaximumFrameBytes - TransportValidation.FrameOverheadReserve - limits.MaximumKeyBytes;
    internal object? Generation;
    internal string? Partition;
    internal List<string>? Keys;
    internal string? NextAfterKey;

    public void Dispose() => Clear();

    internal void Clear()
    {
        Generation = null;
        Partition = NextAfterKey = null;
        Keys = null;
    }
}

internal interface IPartitionTraversalIndex
{
    PartitionKeyPage? SelectPage(PartitionKeyTraversal traversal, string partition, string? afterKey, int take,
        Func<IReadOnlyList<string>> committedKeys, CancellationToken cancellationToken);
}

// Emitted only by the built-in selector before it changes any cached bucket. An arbitrary
// OperationCanceledException from an injected index cannot make this recovery guarantee.
internal sealed class UnchangedPartitionIndexCancellationException(CancellationToken token)
    : OperationCanceledException(token);

public sealed class BoundedPartitionKeyIndexFactory : IPartitionKeyIndexFactory
{
    private readonly PartitionIndexOptions _options;
    public BoundedPartitionKeyIndexFactory(PartitionIndexOptions? options = null)
    { _options = options ?? new(); _options.Validate(); }
    public IPartitionKeyIndex Create() => new BoundedPartitionKeyIndex(_options);
    internal static IPartitionKeyIndexFactory Default { get; } = new BoundedPartitionKeyIndexFactory();
}

internal sealed class BoundedPartitionKeyIndex(PartitionIndexOptions options) : IPartitionKeyIndex, ISharedKeyIndex, IPartitionTraversalIndex
{
    public bool TransfersPageOwnership => true;

    private sealed class Bucket(SortedSet<string> keys, LinkedListNode<string> node, long bytes)
    {
        internal readonly SortedSet<string> Keys = keys;
        internal readonly LinkedListNode<string> Node = node;
        internal long Bytes = bytes;
    }
    private readonly object _sync = new();
    private readonly Dictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _recency = new();
    private long _hits, _misses, _evictions, _fallbacks, _bytes;
    private int _keys;
    private object? _walkGeneration;
    private static long KeyBytes(string key) => 96L + 2L * key.Length;
    private static bool Canonical(string prefix) => ScopedEncodedStore.IsCanonicalPartition(prefix);

    private static void CheckSelectionCancellation(CancellationToken token)
    {
        if (token.IsCancellationRequested) throw new UnchangedPartitionIndexCancellationException(token);
    }

    public PartitionIndexStatistics Statistics
    {
        get { lock (_sync) return new(_hits, _misses, _evictions, _fallbacks, _keys, _buckets.Count, _bytes); }
    }
    public void Initialize(Func<IReadOnlyList<string>> committedKeys, CancellationToken cancellationToken)
    {
        if (options.Mode != PartitionIndexMode.Eager) return;
        lock (_sync)
        {
            var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var key in committedKeys())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ScopedEncodedStore.TryGetPrefix(key, out var prefix)) continue;
                if (!groups.TryGetValue(prefix, out var keys)) groups.Add(prefix, keys = []);
                keys.Add(key);
            }
            foreach (var (prefix, keys) in groups.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Cache(prefix, keys, out _);
            }
        }
    }
    public PartitionKeyPage? Select(string partition, string? afterKey, int take,
        Func<IReadOnlyList<string>> committedKeys, CancellationToken cancellationToken)
    {
        return options.Mode != PartitionIndexMode.Disabled && Canonical(partition)
            ? SelectCore(partition, afterKey, take, committedKeys, cancellationToken) : null;
    }
    public PartitionKeyPage? SelectShared(string? afterKey, int take,
        Func<IReadOnlyList<string>> committedKeys, CancellationToken cancellationToken)
        => SelectCore("", afterKey, take, committedKeys, cancellationToken);

    public PartitionKeyPage? SelectPage(PartitionKeyTraversal traversal, string partition, string? afterKey, int take,
        Func<IReadOnlyList<string>> committedKeys, CancellationToken cancellationToken)
        => partition.Length == 0 || Canonical(partition)
            ? SelectCore(partition, afterKey, take, committedKeys, cancellationToken, traversal) : null;

    private PartitionKeyPage? SelectCore(string partition, string? afterKey, int take,
        Func<IReadOnlyList<string>> committedKeys, CancellationToken cancellationToken,
        PartitionKeyTraversal? traversal = null)
    {
        if (options.Mode == PartitionIndexMode.Disabled) return null;
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        CheckSelectionCancellation(cancellationToken);
        lock (_sync)
        {
            CheckSelectionCancellation(cancellationToken);
            if (traversal is not null)
            {
                if (traversal.Keys is { } ordered && traversal.Partition == partition
                    && _walkGeneration is not null && ReferenceEquals(traversal.Generation, _walkGeneration))
                    return Page(ordered, afterKey, take);
                traversal.Clear();
            }
            if (_buckets.TryGetValue(partition, out var bucket))
            {
                _hits++; _recency.Remove(bucket.Node); _recency.AddLast(bucket.Node);
                return Page(bucket.Keys, afterKey, take);
            }
            _misses++;
            var keys = new List<string>();
            foreach (var key in committedKeys())
            {
                CheckSelectionCancellation(cancellationToken);
                if (partition.Length == 0 ? ScopedEncodedStore.IsUnpartitioned(key)
                    : key.StartsWith(partition, StringComparison.Ordinal)) keys.Add(key);
            }
            if (Cache(partition, keys, out var bytes)) return Page(_buckets[partition].Keys, afterKey, take);
            _fallbacks++;
            keys.Sort(StringComparer.Ordinal);
            CheckSelectionCancellation(cancellationToken);
            if (traversal is not null && bytes <= Math.Min(options.MaximumTraversalBytes, options.MaximumEstimatedBytes))
            {
                traversal.Generation = _walkGeneration ??= new object();
                traversal.Partition = partition;
                traversal.Keys = keys;
            }
            return Page(keys, afterKey, take);
        }
    }

    private static PartitionKeyPage Page(List<string> keys, string? afterKey, int take)
    {
        int start = afterKey is null ? 0 : keys.BinarySearch(afterKey, StringComparer.Ordinal);
        if (afterKey is not null) start = start < 0 ? ~start : start + 1;
        var page = new string[Math.Min(take, keys.Count - start)];
        keys.CopyTo(start, page, 0, page.Length);
        return new(keys.Count, page);
    }

    private bool Cache(string prefix, IReadOnlyCollection<string> keys, out long bytes)
    {
        bytes = 256L + 2L * prefix.Length;
        foreach (var key in keys) bytes += KeyBytes(key);
        if (keys.Count > options.MaximumKeys || bytes > options.MaximumEstimatedBytes) return false;
        var set = new SortedSet<string>(keys, StringComparer.Ordinal);
        if (set.Count != keys.Count)
        {
            bytes = 256L + 2L * prefix.Length;
            foreach (var key in set) bytes += KeyBytes(key);
        }
        var bucket = new Bucket(set, _recency.AddLast(prefix), bytes);
        _buckets.Add(prefix, bucket); _keys += bucket.Keys.Count; _bytes += bucket.Bytes;
        Trim();
        return true;
    }
    private static PartitionKeyPage Page(SortedSet<string> keys, string? after, int take)
    {
        if (keys.Count == 0 || (after is not null && StringComparer.Ordinal.Compare(after, keys.Max) >= 0)) return new(keys.Count, []);
        var result = new string[Math.Min(take, keys.Count)];
        int used = 0;
        foreach (var key in after is null ? keys : keys.GetViewBetween(after, keys.Max!))
        {
            if (after is not null && StringComparer.Ordinal.Compare(key, after) <= 0) continue;
            result[used++] = key; if (used == result.Length) break;
        }
        if (used != result.Length) Array.Resize(ref result, used);
        return new(keys.Count, result);
    }
    public void ApplyCommitted(IReadOnlyList<EncodedMutation> mutations)
    {
        if (options.Mode == PartitionIndexMode.Disabled) return;
        lock (_sync)
        {
            _walkGeneration = null;
            if (_buckets.Count == 0) return;
            foreach (var mutation in mutations)
            {
                if (!ScopedEncodedStore.TryGetPrefix(mutation.Key, out var prefix)
                    && !ScopedEncodedStore.IsUnpartitioned(mutation.Key)) continue;
                if (!_buckets.TryGetValue(prefix, out var bucket)) continue;
                int delta = mutation.Payload is not null ? (bucket.Keys.Add(mutation.Key) ? 1 : 0)
                    : (bucket.Keys.Remove(mutation.Key) ? -1 : 0);
                _keys += delta;
                long bytes = delta * KeyBytes(mutation.Key); _bytes += bytes; bucket.Bytes += bytes;
            }
            Trim();
        }
    }
    private void Trim()
    {
        while (_keys > options.MaximumKeys || _buckets.Count > options.MaximumPartitions || _bytes > options.MaximumEstimatedBytes)
        {
            var node = _recency.First!; var bucket = _buckets[node.Value];
            _keys -= bucket.Keys.Count; _bytes -= bucket.Bytes; _buckets.Remove(node.Value); _recency.RemoveFirst(); _evictions++;
        }
    }
    public void Invalidate()
    { lock (_sync) { _walkGeneration = null; _buckets.Clear(); _recency.Clear(); _bytes = 0; _keys = 0; } }
}
