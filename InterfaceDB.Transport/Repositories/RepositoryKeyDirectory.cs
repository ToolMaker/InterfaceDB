using System.Globalization;
using System.Text;

namespace Idb.Transport.Repositories;

/// <summary>
/// Metadata for one account-bound repository. Access only under the repository gate AND
/// a newly authorized exclusive lease. Never retain payloads, decoded objects or grants.
/// A cursor and its directory always describe the same pre-operation snapshot.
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

    internal async ValueTask<(string? Cursor, HashSet<string>? Changes)> RefreshAsync(
        IEncodedEnvelopeStore store, TransportLimits limits, CancellationToken token)
    {
        if (!Supported(store)) return default;
        if (_limits != limits) Clear();
        try
        {
            // Many individual round trips would cost more than a paged snapshot.
            // Switch back to that snapshot under this same lease on large catch-ups.
            var window = await RepositoryChangeWindow.ReadAsync(store, limits, _cursor,
                new(StringComparer.Ordinal), Math.Min(32, limits.MaximumPageItems), allowSnapshot: true, token)
                .ConfigureAwait(false);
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
                throw new InvalidDataException("Invalid change cursor under an exclusive lease.");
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
