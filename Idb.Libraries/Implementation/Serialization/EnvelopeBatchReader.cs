// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Reads;

namespace InterfaceDB.Repositories.Envelopes;

/// <summary>
/// Merges committed cache copies and physical reads without depending on a storage engine.
/// Each unique key owns exactly one result slot, independent of disk or worker order.
/// </summary>
internal sealed class EnvelopeBatchReader<TContract, TRecord>(
    IndexedReadWindow window,
    IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>> cache,
    Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyList<TRecord>>> read,
    Func<TRecord, (string Key, byte[] Payload)> unpack,
    Func<string, byte[], IObjectEnvelope<TContract>?, CancellationToken, ValueTask<IObjectEnvelope<TContract>>> materialize,
    Action<string, IObjectEnvelope<TContract>?> removeIfUnchanged)
    where TContract : class, IStoredContract<TContract>
{
    // Keep the verified read and rotation path. A null expected entry disables cache publication.
    internal async IAsyncEnumerable<TContract> ScanForReportAsync(IAsyncEnumerable<IReadOnlyList<TRecord>> batches,
        [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var records in batches.WithCancellation(token).ConfigureAwait(false))
        {
            foreach (var record in records)
            {
                token.ThrowIfCancellationRequested();
                var (key, payload) = unpack(record);
                var envelope = await materialize(key, payload, null, token).ConfigureAwait(false);
                yield return envelope.ObjectInstance ?? throw new InvalidDataException("The stored record is missing its value.");
            }
        }
    }

    internal IAsyncEnumerable<IObjectEnvelope<TContract>> ScanAsync(
        IAsyncEnumerable<IReadOnlyList<TRecord>> batches,
        IReadOnlyDictionary<string, IObjectEnvelope<TContract>> expectedEntries,
        bool allowParallel, CancellationToken token)
    {
        return ScanOrderedAsync(batches, ReadRecord, allowParallel, token);

        ValueTask<IObjectEnvelope<TContract>> ReadRecord(TRecord record, CancellationToken ct)
        {
            var (key, payload) = unpack(record);
            if (cache.TryGetValue(key, out var cached)
                && StorageObjectCachePolicy.TryGetObjectInstance(cached, out var instance))
                return new(CommittedCacheCopies<TContract>.Copy(cached, pinnedInstance: instance));
            expectedEntries.TryGetValue(key, out var expected);
            return materialize(key, payload, expected, ct);
        }
    }

    // The physical store captures membership once and releases each read reservation
    // before handing us a batch. Never hold a worker or a lock across a caller yield.
    internal async IAsyncEnumerable<TResult> ScanOrderedAsync<TResult>(
        IAsyncEnumerable<IReadOnlyList<TRecord>> batches,
        Func<TRecord, CancellationToken, ValueTask<TResult>> readRecord,
        bool allowParallel, [EnumeratorCancellation] CancellationToken token)
    {
        var first = true;
        await foreach (var records in batches.WithCancellation(token).ConfigureAwait(false))
        {
            var cursor = 0;
            while (cursor < records.Count)
            {
                token.ThrowIfCancellationRequested();
                var count = Math.Min(window.MaximumKeys, records.Count - cursor);
                if (first || !allowParallel || !window.CanParallelize(count))
                {
                    first = false;
                    yield return await readRecord(records[cursor++], token).ConfigureAwait(false);
                    continue;
                }

                var offset = cursor;
                var results = new (TResult? Value, ExceptionDispatchInfo? Fault)[count];
                await window.RunAsync(count, async (start, end, ct) =>
                {
                    for (var i = start; i < end; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        try { results[i].Value = await readRecord(records[offset + i], ct).ConfigureAwait(false); }
                        catch (Exception error) when (!ct.IsCancellationRequested && error is not OutOfMemoryException)
                        {
                            // A later decode error must not prevent access to earlier rows.
                            results[i].Fault = ExceptionDispatchInfo.Capture(error);
                            break;
                        }
                    }
                }, token).ConfigureAwait(false);
                foreach (var result in results)
                {
                    token.ThrowIfCancellationRequested();
                    result.Fault?.Throw();
                    yield return result.Value!;
                }
                cursor += count;
            }
        }
    }

    internal async ValueTask<IReadOnlyList<IObjectEnvelope<TContract>>> ReadAsync(
        IReadOnlyList<string> keys, CancellationToken token)
    {
        var batch = new OrderedReadBatch<IObjectEnvelope<TContract>>(keys, token);
        var parallelCopies = window.CanParallelize(batch.UniqueKeys.Count);
        if (parallelCopies && cache is IConcurrentEnvelopeLookup && batch.UniqueKeys.Count >= 512
            && keys.Count == batch.UniqueKeys.Count)
        {
            return await ReadIndependentAsync(batch, token).ConfigureAwait(false);
        }

        List<(int Slot, IObjectEnvelope<TContract> Envelope, TContract Instance)>? hits = null;
        List<string>? missing = null;
        IObjectEnvelope<TContract>?[]? expected = null;
        foreach (var (key, slot) in batch.UniqueKeys)
        {
            token.ThrowIfCancellationRequested();
            if (cache.TryGetValue(key, out var cached)
                && StorageObjectCachePolicy.TryGetObjectInstance(cached, out var instance)
                && instance is not null)
            {
                // Strongly pin weak hits until their private committed copies are made.
                if (parallelCopies)
                    (hits ??= new(batch.UniqueKeys.Count)).Add((slot, cached, instance));
                else
                    batch.Set(slot, CommittedCacheCopies<TContract>.Copy(cached, pinnedInstance: instance));
            }
            else
            {
                (missing ??= new(batch.UniqueKeys.Count)).Add(key);
                (expected ??= new IObjectEnvelope<TContract>?[keys.Count])[slot] = cached;
            }
        }

        if (hits is not null)
        {
            await window.RunAsync(hits.Count, (start, end, ct) =>
            {
                for (var i = start; i < end; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var hit = hits[i];
                    batch.Set(hit.Slot, CommittedCacheCopies<TContract>.Copy(hit.Envelope, pinnedInstance: hit.Instance));
                }
                return ValueTask.CompletedTask;
            }, token).ConfigureAwait(false);
        }

        if (missing is not null)
            await ReadMissingAsync(batch, missing, expected!, token).ConfigureAwait(false);
        return batch.Complete(token);
    }

    // A unique batch can probe cache entries in parallel. Never pass a caller-owned
    // collection to multiple workers, or carry borrowed workspace across a caller yield.
    private async ValueTask<IReadOnlyList<IObjectEnvelope<TContract>>> ReadIndependentAsync(
        OrderedReadBatch<IObjectEnvelope<TContract>> batch, CancellationToken token)
    {
        var count = batch.UniqueKeys.Count;
        var expected = ArrayPool<IObjectEnvelope<TContract>?>.Shared.Rent(count);
        string[]? names = null;
        try
        {
            names = ArrayPool<string>.Shared.Rent(count);
            foreach (var (key, slot) in batch.UniqueKeys) names[slot] = key;
            await window.RunAsync(count, (start, end, ct) =>
            {
                for (var i = start; i < end; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (cache.TryGetValue(names[i], out var cached)
                        && StorageObjectCachePolicy.TryGetObjectInstance(cached, out var instance)
                        && instance is not null)
                    {
                        batch.Set(i, CommittedCacheCopies<TContract>.Copy(cached, pinnedInstance: instance));
                        expected[i] = null;
                    }
                    else
                    {
                        expected[i] = cached;
                    }
                }
                return ValueTask.CompletedTask;
            }, token).ConfigureAwait(false);

            // Only the names are compacted. Keep each observed cache entry at
            // its original slot so a concurrent replacement always wins.
            var remaining = 0;
            for (var i = 0; i < count; i++)
            {
                if (!batch.HasValue(i)) names[remaining++] = names[i];
            }
            if (remaining != 0)
                await ReadMissingAsync(batch, new ArraySegment<string>(names, 0, remaining), expected, token)
                    .ConfigureAwait(false);
            return batch.Complete(token);
        }
        finally
        {
            ArrayPool<IObjectEnvelope<TContract>?>.Shared.Return(expected, clearArray: true);
            if (names is not null) ArrayPool<string>.Shared.Return(names, clearArray: true);
        }
    }

    private async ValueTask ReadMissingAsync(OrderedReadBatch<IObjectEnvelope<TContract>> batch,
        IReadOnlyList<string> missing, IObjectEnvelope<TContract>?[] expected, CancellationToken token)
    {
        var records = await read(missing, token).ConfigureAwait(false);
        await window.RunAsync(records.Count, async (start, end, ct) =>
        {
            for (var i = start; i < end; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (key, payload) = unpack(records[i]);
                var slot = batch.Slot(key);
                batch.Set(slot, await materialize(key, payload, expected[slot], ct).ConfigureAwait(false));
            }
        }, token).ConfigureAwait(false);

        // These readers can omit missing keys but return at most one record per unique key.
        if (records.Count < missing.Count)
        {
            foreach (var key in missing)
            {
                token.ThrowIfCancellationRequested();
                if (!batch.HasValue(key)) removeIfUnchanged(key, expected[batch.Slot(key)]);
            }
        }
    }
}
