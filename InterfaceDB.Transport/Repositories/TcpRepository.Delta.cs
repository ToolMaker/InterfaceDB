// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Repositories.Synchronization;

namespace InterfaceDB.Networking.Tcp.Repositories;

public sealed partial class TcpRepository<TContract> : IRepositoryDeltaSource<TContract>
    where TContract : class, IStoredContract<TContract>
{
    public async ValueTask<RepositoryDelta<TContract>> ReadDeltaAsync(string? cursor,
        IReadOnlyCollection<string> includePhysicalKeys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(includePhysicalKeys);
        if (includePhysicalKeys.Count > _options.MaximumSnapshotRecords) throw new ArgumentException("Pending key bound exceeded.");
        string nextCursor = "";
        bool snapshot = false;
        var missing = new List<string>();
        return await WithRepositoryAsync(async repository =>
        {
            var records = new List<TContract>();
            await foreach (var entity in repository.QueryManyAsync(_ => true, cancellationToken).ConfigureAwait(false)) records.Add(entity);
            return new RepositoryDelta<TContract>(nextCursor, snapshot, records, missing);
        }, cancellationToken, new ReadPlan(async (session, token) =>
        {
            var keys = new HashSet<string>(includePhysicalKeys, StringComparer.Ordinal);
            var window = await RepositoryChangeWindow.ReadAsync(session, session.Limits, cursor, keys,
                (long)_options.MaximumSnapshotRecords + 1, allowSnapshot: false, token).ConfigureAwait(false);
            nextCursor = window.Cursor;
            snapshot = window.Reset;
            if (snapshot) return new(session, nextCursor);
            if (_options.RecordProjection is null) keys.Add(RepositoryRevisionStore.ClockKey);
            var encoded = new List<EncodedRecord>(keys.Count);
            long bytes = 0;
            if (keys.Count > 1 && (session.Capabilities & EncodedStoreCapabilities.GetMany) != 0)
            {
                var width = RepositoryKeyDirectory.BatchWidth(session.Limits);
                var requested = new string[keys.Count];
                keys.CopyTo(requested);
                for (int offset = 0; offset < requested.Length; offset += width)
                {
                    var count = Math.Min(width, requested.Length - offset);
                    var batch = offset == 0 && count == requested.Length
                        ? requested : requested[offset..(offset + count)];
                    bytes = await ReadDeltaBatchAsync(session, batch, encoded, missing, bytes, token).ConfigureAwait(false);
                }
            }
            else
            {
                foreach (var key in keys)
                {
                    var payload = await session.GetAsync(key, token).ConfigureAwait(false);
                    if (payload is null)
                    {
                        // A partition with no saves has no clock. It is metadata, never a deleted entity.
                        if (key != RepositoryRevisionStore.ClockKey) missing.Add(key);
                        continue;
                    }
                    bytes = checked(bytes + payload.Length);
                    if (bytes > _options.MaximumSnapshotBytes) throw new InvalidDataException("Catch-up byte bound exceeded.");
                    encoded.Add(new(key, payload));
                }
            }
            return new(new SnapshotStore(session, encoded));
        }), Access.UnindexedSnapshot).ConfigureAwait(false);
    }

    private async ValueTask<long> ReadDeltaBatchAsync(IEncodedEnvelopeStore session, string[] batch,
        List<EncodedRecord> encoded, List<string> missing, long bytes, CancellationToken token)
    {
        EncodedStoreResponse result;
        try
        {
            result = await session.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany, Keys = batch },
                token).ConfigureAwait(false);
        }
        catch (RemoteStoreException ex) when (ex.Code == RemoteErrorCode.LimitExceeded && batch.Length > 1)
        {
            var middle = batch.Length / 2;
            bytes = await ReadDeltaBatchAsync(session, batch[..middle], encoded, missing, bytes, token).ConfigureAwait(false);
            return await ReadDeltaBatchAsync(session, batch[middle..], encoded, missing, bytes, token).ConfigureAwait(false);
        }
        var records = result.Records!;
        HashSet<string>? present = records.Length < batch.Length
            ? new HashSet<string>(records.Length, StringComparer.Ordinal) : null;
        for (int i = 0; i < records.Length; i++)
        {
            var record = records[i];
            present?.Add(record.Key);
            bytes = checked(bytes + record.Payload.Length);
            if (bytes > _options.MaximumSnapshotBytes) throw new InvalidDataException("Catch-up byte bound exceeded.");
            encoded.Add(record);
        }
        if (present is not null)
        {
            for (int i = 0; i < batch.Length; i++)
            {
                var key = batch[i];
                if (key != RepositoryRevisionStore.ClockKey && !present.Contains(key))
                    missing.Add(key);
            }
        }
        return bytes;
    }
    private sealed class SnapshotStore(IEncodedEnvelopeStore session, List<EncodedRecord> records) : IEncodedEnvelopeStore
    {
        private readonly EncodedRecord[] _ordered = records.OrderBy(record => record.Key, StringComparer.Ordinal).ToArray();
        public EncodedStoreCapabilities Capabilities => session.Capabilities;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Command != EncodedStoreCommand.Enumerate) return session.ExecuteAsync(request, cancellationToken);
            int lo = 0, hi = _ordered.Length;
            while (request.AfterKey is not null && lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (StringComparer.Ordinal.Compare(_ordered[mid].Key, request.AfterKey) <= 0) lo = mid + 1;
                else hi = mid;
            }
            var end = Math.Min(lo + request.PageSize, _ordered.Length);
            var page = _ordered[lo..end];
            return ValueTask.FromResult(new EncodedStoreResponse { Records = page,
                NextAfterKey = end < _ordered.Length ? page[^1].Key : null });
        }
    }
}
