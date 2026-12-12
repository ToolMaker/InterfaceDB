using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Cache;
using Idb.Libraries.Abstractions.Services.Serialization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Idb.Libraries.Implementation.Serialization;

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
    // The physical store captures membership once and releases each read reservation
    // before handing us a batch. Never hold a worker or a lock across a caller yield.
    internal async IAsyncEnumerable<IObjectEnvelope<TContract>> ScanAsync(
        IAsyncEnumerable<IReadOnlyList<TRecord>> batches,
        IReadOnlyDictionary<string, IObjectEnvelope<TContract>> expectedEntries,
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
                    yield return await ReadRecord(records[cursor++], token).ConfigureAwait(false);
                    continue;
                }

                var offset = cursor;
                var results = new (IObjectEnvelope<TContract>? Value, ExceptionDispatchInfo? Fault)[count];
                await window.RunAsync(count, async (start, end, ct) =>
                {
                    for (var i = start; i < end; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        try { results[i].Value = await ReadRecord(records[offset + i], ct).ConfigureAwait(false); }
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

    internal async ValueTask<IReadOnlyList<IObjectEnvelope<TContract>>> ReadAsync(
        IReadOnlyList<string> keys, CancellationToken token)
    {
        var batch = new OrderedReadBatch<IObjectEnvelope<TContract>>(keys, token);
        var parallelCopies = window.CanParallelize(batch.UniqueKeys.Count);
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
        {
            var records = await read(missing, token).ConfigureAwait(false);
            await window.RunAsync(records.Count, async (start, end, ct) =>
            {
                for (var i = start; i < end; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (key, payload) = unpack(records[i]);
                    var slot = batch.Slot(key);
                    batch.Set(slot, await materialize(key, payload, expected![slot], ct).ConfigureAwait(false));
                }
            }, token).ConfigureAwait(false);

            // These readers can omit missing keys but return at most one record per unique key.
            if (records.Count < missing.Count)
            {
                foreach (var key in missing)
                {
                    token.ThrowIfCancellationRequested();
                    if (!batch.HasValue(key)) removeIfUnchanged(key, expected![batch.Slot(key)]);
                }
            }
        }
        return batch.Complete(token);
    }
}
