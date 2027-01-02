// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Serialization;

namespace InterfaceDB.Networking.Tcp.Repositories;

internal sealed partial class RemoteEnvelopeRepository<TContract>
{
    private const int ParallelThreshold = 192;
    private const int MaximumDecodeKeys = 1024;

    internal static bool FitsDecodeWindow(int count) => count is >= ParallelThreshold and <= MaximumDecodeKeys;

    private IndexedReadWindow? ParallelWindow()
    {
        if (!_options.UseParallelSnapshotDecoding || _options.RecordProjection is not null
            || _serializer is IRotationAwareObjectSerializer<TContract>
            || _serializer is not IParallelEnvelopeDecoder { SupportsParallelReads: true } decoder
            || _lifecycle is not IParallelEnvelopeLifecycle { SupportsParallelReads: true } lifecycle
            || _options.StoragePolicy.NormalizedReadConcurrency == 1 || Environment.ProcessorCount == 1)
            return null;
        return new(decoder, lifecycle, MaximumDecodeKeys, _options.StoragePolicy.NormalizedReadConcurrency,
            _options.StoragePolicy.ReadExecutionPolicy);
    }

    private async ValueTask<IObjectEnvelope<TContract>[]> DecodeRowsAsync(CancellationToken token)
    {
        var rows = new IObjectEnvelope<TContract>[_payloads.Count];
        if (rows.Length < ParallelThreshold || ParallelWindow() is not { } window)
        {
            int index = 0;
            foreach (var (key, payload) in _payloads)
            {
                token.ThrowIfCancellationRequested();
                rows[index++] = ValidateRevision(Decode(key, payload));
            }
            return rows;
        }

        // The validated clock is immutable on the plain path. Only the calling
        // thread enumerates the dictionary. Each worker owns disjoint output slots.
        var capacity = Math.Min(rows.Length, window.MaximumKeys);
        var pending = ArrayPool<KeyValuePair<string, byte[]>>.Shared.Rent(capacity);
        try
        {
            using var entries = _payloads.GetEnumerator();
            int offset = 0;
            while (offset < rows.Length)
            {
                token.ThrowIfCancellationRequested();
                var count = Math.Min(rows.Length - offset, window.MaximumKeys);
                for (int i = 0; i < count; i++)
                {
                    if (!entries.MoveNext()) throw new InvalidDataException("Incomplete snapshot.");
                    pending[i] = entries.Current;
                    window.ObserveSize(pending[i].Value.Length);
                }

                await OrderedDecodeWindow.RunAsync(count, window.CanParallelize(count) ? window.Degree : 1,
                    i => rows[offset + i] = ValidateRevision(Decode(pending[i].Key, pending[i].Value)),
                    token, window.ExecutionPolicy).ConfigureAwait(false);
                offset += count;
            }
        }
        finally { ArrayPool<KeyValuePair<string, byte[]>>.Shared.Return(pending, clearArray: true); }
        return rows;
    }

    // Only plain, order-independent read-only snapshots are eligible. There is one
    // reader on the socket. Never release the lease with an outstanding response.
    private async ValueTask<IReadOnlyList<IObjectEnvelope<TContract>[]>> ReadAheadAsync(IndexedReadWindow window,
        CancellationToken token, EncodedStoreResponse? firstMatch = null)
    {
        var snapshot = new Snapshot(_options, _payloads);
        var size = _options.Connection.Limits.MaximumPageItems;
        var page = firstMatch ?? await _store.EnumerateAsync(size, null, token).ConfigureAwait(false);
        bool search = firstMatch is not null;
        var after = page.NextAfterKey;
        // Alternate stores can return the clock at the end. Keep the original
        // validation order on these stores and single-page enumerations.
        if (search) snapshot.Add(new(ClockKey, page.Payload!));
        else if (after is null || page.Records is not { Length: > 0 } initial || initial[0].Key != ClockKey)
        {
            _clock.Floor = await ReadSnapshotAsync(_options, _store, _payloads, token, page).ConfigureAwait(false) ?? 0;
            return [await DecodeRowsAsync(token).ConfigureAwait(false)];
        }

        snapshot.ReserveFirstPage(page.Records!.Length);
        var pages = new List<IObjectEnvelope<TContract>[]>();
        int start = search ? 0 : 1;
        while (true)
        {
            var records = page.Records ?? [];
            foreach (var record in records)
            {
                token.ThrowIfCancellationRequested();
                if (search && record.Key == ClockKey) throw new InvalidDataException("Unexpected clock in search records.");
                snapshot.Add(record, retainPayload: false);
                window.ObserveSize(record.Payload.Length);
            }
            _clock.Floor = snapshot.Floor!.Value;
            var pending = after is null ? default : search
                ? Snapshot.ContinueSearchAsync(_store, after, size, token)
                : _store.EnumerateAsync(size, after, token);
            try
            {
                var count = records.Length - start;
                var decoded = new IObjectEnvelope<TContract>[count];
                for (int offset = 0; offset < count; offset += window.MaximumKeys)
                {
                    var length = Math.Min(window.MaximumKeys, count - offset);
                    await OrderedDecodeWindow.RunAsync(length, window.CanParallelize(length) ? window.Degree : 1, i =>
                    {
                        var record = records[start + offset + i];
                        decoded[offset + i] = ValidateRevision(Decode(record.Key, record.Payload));
                    }, token, window.ExecutionPolicy).ConfigureAwait(false);
                }
                pages.Add(decoded);
            }
            catch
            {
                // A failed or cancelled decoder must settle the one in-flight read.
                // Preserve the earlier row error. The failed lease is discarded.
                if (after is not null)
                {
                    try { await pending.ConfigureAwait(false); }
                    catch (Exception) { }
                }
                throw;
            }
            if (after is null) return pages;
            page = await pending.ConfigureAwait(false);
            // Search results follow the index's order. Search continuation identity
            // is checked by the frame validator, repeated keys by Snapshot.Add.
            after = search ? page.NextAfterKey : NextPage(page, after);
            start = 0;
        }
    }
}
