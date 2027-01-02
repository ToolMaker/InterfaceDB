// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage.Memory;

namespace InterfaceDB.Repositories.Adapters.Memory;

/// <summary>Single writer, short read locks. Never hold a monitor while materializing, awaiting or yielding.</summary>
internal sealed class MemoryCatalog<T>(MemoryRepositoryOptions options, MemoryCodec<T> codec,
    IRevisionTimestampGenerator clock, IResidentStore<MemoryRecord<T>> store) where T : class, IStoredContract<T>
{
    internal (int Count, long Bytes) State => store.State;
    internal MemoryRecord<T>? Find(string key) => store.Find(key);
    internal bool Exists(string key) => store.Exists(key);
    internal MemoryRecord<T>? SelectFirst(string key) => store.SelectFirst(key);
    internal MemoryRecord<T>[] Select(string key) => store.Select(key);
    internal MemoryRecord<T>[] Capture() => store.Capture();
    internal void Clear() => store.Clear();
    internal void Apply(MemoryChange<T>[] changes) => store.Apply<MemoryChange<T>>(changes);
    internal void ApplyOne(MemoryChange<T> change) => store.Apply<MemoryChange<T>>([change]);

    internal string Allocate(string logical, Dictionary<string, int>? suffixes, HashSet<string>? reserved)
    {
        if (suffixes is null || !suffixes.TryGetValue(logical, out var next))
        {
            next = store.GroupCount(logical);
        }
        while (true)
        {
            var key = EnvelopeCacheKey.ToPhysicalKey(logical, next);
            next = checked(next + 1);
            if (reserved?.Contains(key) == true || Find(key) is not null) continue;
            if (suffixes is not null) suffixes[logical] = next;
            return key;
        }
    }

    internal void CheckCapacity(int additionalRows, long additionalBytes)
    {
        var (count, bytes) = store.State;
        if (additionalRows > options.MaximumRecords - count)
            throw new MemoryRepositoryLimitException(nameof(options.MaximumRecords));
        if (additionalBytes > options.MaximumBytes - bytes)
            throw new MemoryRepositoryLimitException(nameof(options.MaximumBytes));
    }

    // Called before exposure. The startup result is published only after EVERY target agrees.
    internal async Task LoadAsync(IReadOnlyList<IMemoryBacking<T>> targets, CancellationToken token)
    {
        long floor = 0;
        for (int index = 0; index < targets.Count; index++)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var value in targets[index].LoadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                var key = value.Envelope?.EnvelopeCacheKey;
                if (string.IsNullOrWhiteSpace(key) || !seen.Add(key))
                    throw new InvalidDataException("Backing repository has a missing or duplicate physical key.");
                if (index == 0)
                {
                    var row = await codec.LoadAsync(value).ConfigureAwait(false);
                    CheckCapacity(1, row.Snapshot.ByteLength);
                    store.Seed(row);
                    floor = Math.Max(floor, row.Revision);
                }
                else if (store.Find(key) is not { } record || !codec.Matches(record, value))
                    throw new InvalidDataException("Backing repositories disagree. Reconcile them before loading memory.");
            }
            if (seen.Count != store.State.Count)
                throw new InvalidDataException("Backing repositories have different record sets.");
            // Empty stores may have deleted their highest revision before this restart.
            floor = Math.Max(floor, targets[index].ReadRevisionFloor());
        }
        if (floor > 0) _ = clock.Next(floor);
    }
}
