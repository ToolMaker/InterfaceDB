// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Networking.Tcp;

/// <summary>
/// Exact counts for one exclusively owned journal. The caller holds the commit gate.
/// O(P) state for P live partitions, independent of the evictable page index.
/// </summary>
internal sealed class JournalCapacity
{
    private const string Feed = ScopedEncodedStore.ChangeJournalPrefix;
    private readonly Dictionary<string, Scope> _scopes = new(StringComparer.Ordinal);
    private readonly record struct Scope(int Records, bool HasFeed);
    private int _feeds;
    internal int Records { get; private set; }

    // O(N) once at recovery. Compare slices so a long partition prefix is only
    // materialized on first sight, rather than once per stored record.
    internal static JournalCapacity Recover(IReadOnlyList<string> keys, string auxiliaryPrefix, CancellationToken token)
    {
        var counts = new JournalCapacity();
        var scopes = counts._scopes.GetAlternateLookup<ReadOnlySpan<char>>();
        for (int i = 0; i < keys.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var key = keys[i].AsSpan();
            if (key.StartsWith(Feed, StringComparison.Ordinal))
            {
                var scope = key[Feed.Length..];
                if (scope.StartsWith(auxiliaryPrefix, StringComparison.Ordinal)) continue;
                scopes.TryGetValue(scope, out var old);
                scopes[scope] = old with { HasFeed = true };
                counts._feeds++;
                continue;
            }
            counts.Records++;
            if (key.Length <= ScopedEncodedStore.PrefixBytes) continue;
            var prefix = key[..ScopedEncodedStore.PrefixBytes];
            if (!ScopedEncodedStore.IsCanonicalPartition(prefix)) continue;
            scopes.TryGetValue(prefix, out var prior);
            scopes[prefix] = prior with { Records = prior.Records + 1 };
        }
        return counts;
    }

    // One request cannot span partitions. No change is made before the
    // transaction is acknowledged, even if the batch fails during staging.
    internal void Validate(string partition, int growth, int storeLimit, int partitionLimit, int? legacyCount = null)
    {
        var scope = _scopes.GetValueOrDefault(partition);
        if (!scope.HasFeed && _feeds >= storeLimit)
            throw new EncodedStoreRequestRejectedException(RemoteErrorCode.LimitExceeded,
                "The mutation would exceed the configured change-partition capacity.");
        if (growth > 0 && (long)Records + growth > storeLimit)
            throw new EncodedStoreRequestRejectedException(RemoteErrorCode.LimitExceeded,
                "The mutation would exceed the configured store key capacity.");
        if (growth > 0 && partition.Length != 0 && (long)(legacyCount ?? scope.Records) + growth > partitionLimit)
            throw new EncodedStoreRequestRejectedException(RemoteErrorCode.LimitExceeded,
                "The mutation would exceed the configured partition key capacity.");
    }

    internal void Committed(string partition, int growth)
    {
        var before = _scopes.GetValueOrDefault(partition);
        if (growth == 0 && before.HasFeed) return;
        if (!before.HasFeed) _feeds++;
        Records += growth;
        _scopes[partition] = new(partition.Length == 0 ? 0 : before.Records + growth, true);
    }

    // Generation migration needs an independent set as it replaces its source.
    internal IReadOnlySet<string> CopyFeedScopes()
    {
        var result = new HashSet<string>(_feeds, StringComparer.Ordinal);
        foreach (var (key, scope) in _scopes)
            if (scope.HasFeed) result.Add(key);
        return result;
    }
}
