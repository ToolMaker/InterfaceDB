using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Serialization;

namespace Idb.Transport.Repositories;

internal sealed partial class RemoteEnvelopeRepository<TContract>
{
    // For projected edits the host itself reads the authoritative object, verifies
    // the expected revision, applies policy, and returns the accepted view. A fresh
    // change window suffices for the client precondition. Opaque commits still need
    // the client's own verified read because the host cannot inspect their envelopes.
    private async ValueTask<long?> RevisionForMutationAsync(string key, CancellationToken token)
    {
        if (_options.RecordProjection is not null && _directory is not null)
            return _directory.TryGet(key, out var entry) ? entry.Revision : null;
        return (await GetPhysicalAsync(key, token).ConfigureAwait(false))?.RevisionTimestampUtcMicroseconds;
    }

    // Lease-local payload only. This key already counts against the directory's byte
    // and item limits. Do not add it to the change set or advance its revision here.
    private EncodedRecord? _pendingRead;
    private const int MaximumPrefetchItemBytes = 4096;
    private const int MaximumPrefetchBytes = 1024 * 1024;
    private bool _canBatchMutations;
    private Dictionary<string, byte[]?>? _mutationReads;

    // This is a read plan for one admitted lease, never a source of authority.
    // Only request existing keys. Fresh change payloads have already been verified.
    // FetchVerifiedAsync consumes the bytes in the original validation order.
    private async ValueTask ReadMutationBatchAsync(TContract[] inputs, RepositoryKeyDirectory directory,
        CancellationToken token)
    {
        var limits = _options.Connection.Limits;
        int width = RepositoryKeyDirectory.BatchWidth(limits);
        if (width < 2) return;
        long budget = Math.Min(MaximumPrefetchBytes,
            limits.MaximumFrameBytes - TransportValidation.FrameOverheadReserve - limits.MaximumKeyBytes);
        Dictionary<string, byte[]?>? reads = null;
        foreach (var item in inputs)
        {
            token.ThrowIfCancellationRequested();
            var key = item?.Envelope?.EnvelopeCacheKey;
            if (string.IsNullOrWhiteSpace(key) || key == ClockKey || !ScopedEncodedStore.IsUnpartitioned(key)
                || !directory.TryGet(key, out var prior)) return;
            if (_payloads.ContainsKey(key)) continue;
            if (prior.Bytes > MaximumPrefetchItemBytes) return;
            budget -= prior.Bytes + limits.MaximumKeyBytes + ScopedEncodedStore.PrefixBytes
                + TransportValidation.RecordOverheadReserve;
            if (budget < 0) return;
            reads ??= new(StringComparer.Ordinal);
            if (reads.Count == width || !reads.TryAdd(key, null)) return;
        }
        if (reads is null || reads.Count < 2) return;
        try
        {
            await RepositoryKeyDirectory.ReadBatchAsync(_store, reads.Keys.ToArray(), record =>
            {
                if (!reads.TryGetValue(record.Key, out var present) || present is not null)
                    throw new InvalidDataException("Unexpected mutation read response.");
                // A split reply must not accumulate more than the directory allowed.
                if (!directory.TryGet(record.Key, out var entry) || record.Payload.Length != entry.Bytes)
                    throw new InvalidDataException("The stored record does not match the change history.");
                reads[record.Key] = record.Payload;
            }, token).ConfigureAwait(false);
            _mutationReads = reads;
        }
        catch
        {
            directory.Clear();
            throw;
        }
    }

    // Only the exact bytes sent by this call qualify. Validate the same envelope, key,
    // version and clock as a feed refresh. The provider commits the bytes unchanged.
    // A failure here is a metadata miss after a successful write, never a failed commit.
    private void ConfirmBatch(BatchCommitReceipt receipt, List<EncodedMutation> mutations,
        List<IObjectEnvelope<TContract>> candidates)
    {
        if (!_options.UseBatchCommitCursors || _directory is null || !_directory.MatchesBase(receipt)
            || _options.RecordProjection is not null || _serializerConsumesContext
            || _serializer is not IStableIndexValueDecoder { SupportsRetainedIndexValues: true }) return;
        var revisions = new long[mutations.Count];
        try
        {
            for (int i = 0; i < revisions.Length; i++)
            {
                var mutation = mutations[i];
                var decoded = ValidateRevision(Decode(mutation.Key, mutation.Payload!));
                var revision = decoded.RevisionTimestampUtcMicroseconds;
                if (revision != candidates[i].RevisionTimestampUtcMicroseconds) return;
                revisions[i] = revision;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Keep the last valid position. The next operation re-reads the changed rows
            // and reports any persisted decoding failure through its ordinary path.
            return;
        }
        _directory.Confirm(receipt, mutations, revisions);
    }

    // The lease excludes other writers between reading the change cursor and reading
    // the final values. Only an exact matching commit receipt can advance the directory locally.
    private async ValueTask ReadChangesAsync(HashSet<string> keys, bool batchChanges, string? existingKey, CancellationToken token)
    {
        var directory = _directory!;
        var bytes = 0L;
        EncodedRecord? changed = null;
        List<EncodedRecord>? replacements = null;
        var includedChange = false;
        if (_options.RecordProjection is null)
        {
            keys.Remove(ClockKey);
            byte[]? clock = null;
            var width = batchChanges ? RepositoryKeyDirectory.BatchWidth(_options.Connection.Limits) : 1;
            RepositoryKeyDirectory.Entry prior = default;
            // An unchanged target is optional. A target in the change set must
            // go through normal directory replacement and revision validation.
            includedChange = keys.Count == 1 && width >= 2;
            var prefetch = width >= (includedChange ? 3 : 2)
                && !string.IsNullOrWhiteSpace(existingKey) && existingKey != ClockKey
                && !keys.Contains(existingKey) && directory.TryGet(existingKey, out prior)
                && prior.Bytes <= MaximumPrefetchItemBytes && ScopedEncodedStore.IsUnpartitioned(existingKey);
            if (_options.UseConcurrentUpdates && _options.BatchMutationReads
                && keys.Count is > 1 and <= 16 && keys.Count < width
                && existingKey is not null && keys.Contains(existingKey))
            {
                // A previous group can change several keys, including this client's
                // own target. Read the clock and that small delta as one request.
                // Keep the target last so a named update can also request a grant.
                var request = new string[keys.Count + 1];
                request[0] = ClockKey;
                var next = 1;
                foreach (string key in keys)
                    if (key != existingKey) request[next++] = key;
                request[^1] = existingKey;
                replacements = new(keys.Count);
                long buffered = 0;
                await RepositoryKeyDirectory.ReadBatchAsync(_store, request, record =>
                {
                    if (record.Key == ClockKey) { clock = record.Payload; return; }
                    // Even when a large reply splits, retain at most one snapshot.
                    buffered = checked(buffered + record.Payload.Length);
                    if (buffered > _options.MaximumSnapshotBytes || replacements.Count >= _options.MaximumSnapshotRecords)
                        throw new InvalidDataException("The remote delta exceeds the snapshot limits.");
                    replacements.Add(record);
                }, token).ConfigureAwait(false);
            }
            else if (prefetch || includedChange)
            {
                // A journal key can describe a deletion. Keep its absence separate from
                // the clock and accept either provider order. A size split stays leased.
                string[] request = includedChange
                    ? prefetch ? [ClockKey, keys.First(), existingKey!] : [ClockKey, keys.First()]
                    : [ClockKey, existingKey!];
                await RepositoryKeyDirectory.ReadBatchAsync(_store, request, record =>
                {
                    if (record.Key == ClockKey) clock = record.Payload;
                    else if (prefetch && record.Key == existingKey) _pendingRead = record;
                    else changed = record;
                }, token).ConfigureAwait(false);
                if (prefetch && (_pendingRead is null || _pendingRead.Payload.Length != prior.Bytes))
                    throw new InvalidDataException("The stored record does not match the change history.");
            }
            else clock = await _store.GetAsync(ClockKey, token).ConfigureAwait(false);
            _clock.Floor = clock is null ? 0 : RepositoryRevisionStore.DecodeClock(clock);
            if (_clock.Floor < directory.HighestRevision)
                throw new InvalidDataException("The record revision is not covered by the durable repository clock.");
            bytes = clock?.Length ?? 0;
        }
        else
        {
            if (keys.Contains(ClockKey)) throw new InvalidDataException("Unexpected private clock in a record view.");
            _clock.Floor = directory.HighestRevision;
        }

        directory.RemovePrevious(keys);
        bytes = checked(bytes + directory.Bytes);
        if (bytes > _options.MaximumSnapshotBytes) throw new InvalidDataException("The remote snapshot exceeds its byte limit.");
        if (replacements is not null)
        {
            // Missing change keys were deleted. RemovePrevious has already
            // removed their old entries. Add each survivor under the full limits.
            foreach (var record in replacements) Add(record.Key, record.Payload);
        }
        else if (includedChange)
        {
            if (changed is not null) Add(changed.Key, changed.Payload);
        }
        else if (batchChanges && keys.Count > 1)
        {
            var limits = _options.Connection.Limits;
            var width = RepositoryKeyDirectory.BatchWidth(limits);
            Action<EncodedRecord> accept = record => Add(record.Key, record.Payload);
            foreach (var batch in keys.Chunk(width))
                await RepositoryKeyDirectory.ReadBatchAsync(_store, batch, accept, token).ConfigureAwait(false);
        }
        else
        {
            foreach (var key in keys)
                if (await _store.GetAsync(key, token).ConfigureAwait(false) is { } payload) Add(key, payload);
        }

        void Add(string key, byte[] payload)
        {
            token.ThrowIfCancellationRequested();
            bytes = checked(bytes + payload.Length);
            if (bytes > _options.MaximumSnapshotBytes) throw new InvalidDataException("The remote snapshot exceeds its byte limit.");
            if (_payloads.Count >= _options.MaximumSnapshotRecords - directory.Count)
                throw new InvalidDataException("The remote snapshot exceeds its record limit.");
            _payloads.Add(key, payload);
        }
    }

    private async ValueTask<IObjectEnvelope<TContract>> FetchVerifiedAsync(string key,
        RepositoryKeyDirectory.Entry prior, CancellationToken token)
    {
        try
        {
            var payload = _pendingRead?.Key == key ? _pendingRead.Payload
                : _mutationReads is not null && _mutationReads.Remove(key, out var bytes) ? bytes
                : await _store.GetAsync(key, token).ConfigureAwait(false);
            if (payload is null || payload.Length != prior.Bytes)
                throw new InvalidDataException("The stored record does not match the change history.");
            _payloads.Add(key, payload);
            var current = Validate(key);
            if (current.RevisionTimestampUtcMicroseconds != prior.Revision)
                throw new InvalidDataException("The revision does not match the change history.");
            return current;
        }
        catch
        {
            _directory!.Clear();
            throw;
        }
    }
}
