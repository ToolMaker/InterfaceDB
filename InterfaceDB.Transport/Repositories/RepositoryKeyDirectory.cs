// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Globalization;
using System.Text;
using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Networking.Tcp.Repositories;

/// <summary>
/// Metadata for one account-bound repository. Access only under the repository gate AND
/// a newly authorized operation lease. Never retain payloads, decoded objects or grants.
/// A cursor and its directory always describe the same validated snapshot or confirmed batch.
/// </summary>
internal sealed class RepositoryKeyDirectory
{
    internal readonly record struct Entry(int Bytes, long Revision);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private SortedSet<string>? _ordered;
    private TransportLimits? _limits;
    private string? _cursor;
    private long _highestRevision;
    private bool _unsupported;

    internal int Count => _entries.Count;
    internal IEnumerable<string> Keys => _entries.Keys;
    internal long Bytes { get; private set; }
    internal long HighestRevision => _highestRevision;
    internal bool Contains(string key) => _entries.ContainsKey(key);
    internal bool TryGet(string key, out Entry entry) => _entries.TryGetValue(key, out entry);

    internal static bool Matches(string physical, string logical, bool multiple)
        => physical == logical || (multiple && physical.Length > logical.Length + 1
            && logical.Length > 0 && physical[logical.Length] == '-'
            && physical.StartsWith(logical, StringComparison.Ordinal)
            && int.TryParse(physical.AsSpan(logical.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _));

    internal IEnumerable<string> Matches(string logical, bool multiple)
    {
        if (Contains(logical)) yield return logical;
        if (!multiple) yield break;
        // Physical point reads stop at the exact match. Only build a range index when
        // someone actually requests a logical family, in the provider's ordinal order.
        _ordered ??= new(_entries.Keys, StringComparer.Ordinal);
        foreach (var key in _ordered.GetViewBetween(logical + "-", logical + "."))
            if (Matches(key, logical, true)) yield return key;
    }

    internal void Clear()
    {
        _cursor = null;
        _limits = null;
        _entries.Clear();
        _ordered = null;
        _highestRevision = Bytes = 0;
    }

    internal void Add(string key, int bytes, long revision)
    {
        _entries.Add(key, new(bytes, revision));
        _ordered?.Add(key);
        Bytes = checked(Bytes + bytes);
        _highestRevision = Math.Max(_highestRevision, revision);
    }

    internal void Complete(string cursor, TransportLimits limits)
    {
        _cursor = cursor;
        _limits = limits;
    }

    // Only the operation holding this directory can advance it. Missing metadata,
    // another writer and a new epoch without a matching baseline leave it untouched.
    internal bool MatchesBase(BatchCommitReceipt receipt) => _cursor is not null
        && _cursor == receipt.Before && _cursor != receipt.After;

    internal void Confirm(BatchCommitReceipt receipt, IReadOnlyList<EncodedMutation> batch, ReadOnlySpan<long> revisions)
    {
        if (!MatchesBase(receipt) || batch.Count != revisions.Length) return;
        try
        {
            for (int i = 0; i < batch.Count; i++)
            {
                var row = batch[i];
                if (_entries.Remove(row.Key, out var previous)) Bytes -= previous.Bytes;
                Add(row.Key, row.Payload!.Length, revisions[i]);
            }
            // Never expose the new position before every entry is accounted for.
            _cursor = receipt.After;
        }
        catch
        {
            Clear();
            throw;
        }
    }

    // Seed both independent readers from one validated initialization snapshot.
    internal void CopyFrom(RepositoryKeyDirectory source)
    {
        Clear();
        _unsupported = source._unsupported;
        if (source._cursor is null) return;
        foreach (var pair in source._entries) _entries.Add(pair.Key, pair.Value);
        _highestRevision = source._highestRevision;
        Bytes = source.Bytes;
        Complete(source._cursor, source._limits!);
    }

    // Remove all old contributions first. A delete can make room for a different
    // record in the same atomic batch, irrespective of the journal's key order.
    internal void RemovePrevious(IEnumerable<string> keys)
    {
        foreach (var key in keys)
            if (_entries.Remove(key, out var prior))
            {
                Bytes -= prior.Bytes;
                _ordered?.Remove(key);
            }
    }

    internal bool Supported(IEncodedEnvelopeStore store)
    {
        const EncodedStoreCapabilities required = EncodedStoreCapabilities.Read | EncodedStoreCapabilities.Enumerate;
        return !_unsupported && (store.Capabilities & required) == required;
    }

    internal static int BatchWidth(TransportLimits limits)
    {
        var requestBudget = limits.MaximumFrameBytes - TransportValidation.FrameOverheadReserve
            - limits.MaximumKeyBytes - ScopedEncodedStore.PrefixBytes;
        var keyBudget = limits.MaximumKeyBytes + ScopedEncodedStore.PrefixBytes + TransportValidation.RecordOverheadReserve;
        return Math.Clamp(requestBudget / keyBudget, 1, limits.MaximumBatchItems);
    }

    // A large or resized payload can exceed one response. Only an explicit size
    // rejection can subdivide a read, never an authorization or transport error.
    internal static async ValueTask ReadBatchAsync(IEncodedEnvelopeStore store, string[] keys,
        Action<EncodedRecord> add, CancellationToken token)
    {
        EncodedStoreResponse result;
        try
        {
            result = await store.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany, Keys = keys },
                token).ConfigureAwait(false);
        }
        catch (RemoteStoreException ex) when (ex.Code == RemoteErrorCode.LimitExceeded && keys.Length > 1)
        {
            var middle = keys.Length / 2;
            await ReadBatchAsync(store, keys[..middle], add, token).ConfigureAwait(false);
            await ReadBatchAsync(store, keys[middle..], add, token).ConfigureAwait(false);
            return;
        }
        foreach (var record in result.Records!)
        {
            token.ThrowIfCancellationRequested();
            add(record);
        }
    }

    internal readonly record struct Position(string Cursor, int Count);

    internal Position? PublishedAt(TransportLimits limits) =>
        _cursor is not null && _limits == limits ? new(_cursor, Count) : null;

    // The caller may hold a pinned store version while a different search refreshes
    // the index. A detached position suffices for I/O, never for serving results.
    internal static ValueTask<RepositoryChangeWindow> ReadWindowAsync(IEncodedEnvelopeStore store,
        TransportLimits limits, string? cursor, int count, bool batchChanges, CancellationToken token)
    {
        // A batched refresh can update a much larger window than a sequence
        // of point reads. Switch to a snapshot for widespread changes.
        var threshold = Math.Min(32, limits.MaximumPageItems);
        if (batchChanges)
        {
            var pageSize = limits.MaximumPageItems;
            var pages = ((long)count + pageSize - 1) / pageSize;
            threshold = Math.Max(threshold, (int)Math.Min(count / 2, pages * limits.MaximumBatchItems / 2));
        }
        return RepositoryChangeWindow.ReadAsync(store, limits, cursor,
            new(StringComparer.Ordinal), threshold, allowSnapshot: true, token);
    }

    internal async ValueTask<(string? Cursor, HashSet<string>? Changes)> RefreshAsync(
        IEncodedEnvelopeStore store, TransportLimits limits, CancellationToken token, bool batchChanges = false)
    {
        if (!Supported(store)) return default;
        if (_limits != limits) Clear();
        try
        {
            var window = await ReadWindowAsync(store, limits, _cursor, Count, batchChanges, token).ConfigureAwait(false);
            return (window.Cursor, window.Reset || _cursor is null ? null : window.Keys);
        }
        catch (RemoteStoreException ex) when (ex.Code == RemoteErrorCode.UnsupportedCapability)
        {
            Clear();
            _unsupported = true;
            return default;
        }
    }
}

/// <summary>Reads a bounded change window for a single authorized lease. Cursors are opaque.</summary>
internal readonly record struct RepositoryChangeWindow(string Cursor, bool Reset, HashSet<string> Keys)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal static async ValueTask<RepositoryChangeWindow> ReadAsync(IEncodedEnvelopeStore store,
        TransportLimits limits, string? cursor, HashSet<string> keys, long maximumKeys, bool allowSnapshot,
        CancellationToken token)
    {
        string? high = null, after = cursor;
        int pages = 0;
        do
        {
            var page = await store.ExecuteAsync(new() { Command = EncodedStoreCommand.Changes,
                AfterKey = after, PageSize = Math.Min(256, limits.MaximumPageItems) }, token).ConfigureAwait(false);
            var next = StrictUtf8.GetString(page.Payload!);
            if (string.IsNullOrWhiteSpace(next) || page.Payload!.Length > limits.MaximumKeyBytes
                || (high is not null && high != next))
                throw new InvalidDataException("Invalid change cursor under a stable lease.");
            high = next;
            if (page.Found) return new(high, true, keys);
            if (page.NextAfterKey == after && after is not null)
                throw new InvalidDataException("Change cursor did not advance.");
            foreach (var record in page.Records!) keys.Add(record.Key);
            if (keys.Count > maximumKeys || ++pages > (allowSnapshot ? 32 : 100_000))
            {
                if (allowSnapshot) return new(high, true, keys);
                throw new InvalidDataException("Catch-up exceeds the snapshot bound.");
            }
            after = page.NextAfterKey;
        } while (after is not null);
        return new(high, false, keys);
    }
}
