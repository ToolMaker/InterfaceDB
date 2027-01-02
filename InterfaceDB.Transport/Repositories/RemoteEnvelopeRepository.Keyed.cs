// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Serialization;

namespace InterfaceDB.Networking.Tcp.Repositories;

internal sealed partial class RemoteEnvelopeRepository<TContract>
{
    // For projected edits the host itself reads the authoritative object, verifies
    // the expected revision, applies policy, and returns the accepted view. A fresh
    // change window suffices for the client precondition. Opaque commits still need
    // the client's own verified read because the host cannot inspect their envelopes.
    private async ValueTask<long?> RevisionForMutationAsync(string key, CancellationToken token)
    {
        if (_options.RecordProjection is not null && _directory is not null)
            return _directory.TryGet(key, out var projected) ? projected.Revision : null;
        if (!_writeWindow && _codec?.MetadataReader is not null && _directory is not null)
        {
            if (!_directory.TryGet(key, out var entry)) return null;
            // Changed rows already passed validation in this lease. Other rows still
            // require an authoritative read even when the directory has a revision.
            if (!_payloads.ContainsKey(key))
                await FetchVerifiedAsync(key, entry, token, metadataOnly: true).ConfigureAwait(false);
            return entry.Revision;
        }
        return (await GetPhysicalAsync(key, token).ConfigureAwait(false))?.RevisionTimestampUtcMicroseconds;
    }

    private long ValidateMetadata(string key, byte[] payload)
        => _codec!.TryValidateMetadata(key, payload, _options.Contract.ActiveVersion!, out var stamp)
            ? CheckCoverage(stamp) : Validate(key).RevisionTimestampUtcMicroseconds;

    // Lease-local payload only. This key already counts against the directory's byte
    // and item limits. Do not add it to the change set or advance its revision here.
    private EncodedRecord? _pendingRead;
    private const int MaximumPrefetchItemBytes = 4096;
    private const int MaximumPrefetchBytes = 1024 * 1024;
    private bool _canBatchMutations;
    private Dictionary<string, byte[]?>? _mutationReads;

    private readonly record struct MutationReadWindow(int Start, Dictionary<string, byte[]?> Reads);

    // Plan keys only, within one admitted lease. Validate the entire shape before
    // dispatching anything so mixed inserts and duplicate keys retain the ordinary path.
    private Queue<MutationReadWindow>? PlanMutationReads(TContract[] inputs, RepositoryKeyDirectory directory,
        HashSet<string> seen, CancellationToken token)
    {
        var limits = _options.Connection.Limits;
        int width = RepositoryKeyDirectory.BatchWidth(limits);
        if (width < 2) return null;
        long capacity = Math.Min(MaximumPrefetchBytes,
            limits.MaximumFrameBytes - TransportValidation.FrameOverheadReserve - limits.MaximumKeyBytes);
        long remaining = capacity;
        Queue<MutationReadWindow>? windows = null;
        Dictionary<string, byte[]?>? reads = null;
        int start = 0;
        for (int index = 0; index < inputs.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var key = inputs[index]?.Envelope?.EnvelopeCacheKey;
            if (string.IsNullOrWhiteSpace(key) || key == ClockKey || !ScopedEncodedStore.IsUnpartitioned(key)
                || !seen.Add(key) || !directory.TryGet(key, out var prior)) return null;
            if (_payloads.ContainsKey(key)) continue; // Already verified by this lease's change refresh.
            long cost = (long)prior.Bytes + limits.MaximumKeyBytes + ScopedEncodedStore.PrefixBytes
                + TransportValidation.RecordOverheadReserve;
            bool individual = prior.Bytes > MaximumPrefetchItemBytes || cost > capacity;
            if (individual || cost > remaining || reads?.Count == width)
            {
                if (reads is { Count: > 1 }) (windows ??= new()).Enqueue(new(start, reads));
                reads = null;
                remaining = capacity;
            }
            if (individual) continue;
            if (reads is null)
            {
                reads = new(StringComparer.Ordinal);
                start = index;
            }
            reads.Add(key, null);
            remaining -= cost;
        }
        if (reads is { Count: > 1 }) (windows ??= new()).Enqueue(new(start, reads));
        return windows;
    }

    // Fetch only the window about to be consumed. FetchVerifiedAsync checks
    // each payload and revision in input order, including ordinary single reads.
    private async ValueTask ReadMutationWindowAsync(Dictionary<string, byte[]?> reads, RepositoryKeyDirectory directory,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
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
    private void ConfirmBatch(BatchCommitReceipt receipt, EncodedMutation[] mutations,
        List<IObjectEnvelope<TContract>> candidates, long[]? checkedRevisions)
    {
        if (!_options.UseBatchCommitCursors || _directory is null || !_directory.MatchesBase(receipt)
            || _options.RecordProjection is not null || _serializerConsumesContext
            || _serializer is not IStableIndexValueDecoder { SupportsRetainedIndexValues: true }) return;
        var revisions = checkedRevisions ?? CheckBatchRevisions(mutations, candidates, pending: false);
        if (revisions.Length != mutations.Length) return;
        if (checkedRevisions is not null)
        {
            // Recheck the staged metadata after confirmation and publication.
            try
            {
                for (int i = 0; i < revisions.Length; i++)
                    if (revisions[i] != candidates[i].RevisionTimestampUtcMicroseconds) return;
            }
            catch (Exception error) when (error is not OutOfMemoryException) { return; }
        }
        _directory.Confirm(receipt, mutations, revisions);
    }

    // An empty result means verification failed. Never retry the decoder here or
    // infer a revision from the input object. The normal feed will reconcile it.
    private long[] CheckBatchRevisions(EncodedMutation[] mutations,
        List<IObjectEnvelope<TContract>> candidates, bool pending)
    {
        var started = TcpPhaseTrace.Log.Start();
        var revisions = new long[mutations.Length];
        try
        {
            for (int i = 0; i < revisions.Length; i++)
            {
                var mutation = mutations[i];
                var revision = _codec!.TryValidateMetadata(mutation.Key, mutation.Payload!, _options.Contract.ActiveVersion!, out var stamp)
                    ? CheckCoverage(stamp)
                    : ValidateRevision(Decode(mutation.Key, mutation.Payload!)).RevisionTimestampUtcMicroseconds;
                if (revision != candidates[i].RevisionTimestampUtcMicroseconds) return [];
                revisions[i] = revision;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return [];
        }
        finally
        {
            if (started != 0)
                TcpPhaseTrace.Log.BatchVerification(mutations.Length, pending ? 1 : 0,
                    System.Diagnostics.Stopwatch.GetElapsedTime(started).Ticks);
        }
        return revisions;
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
        if (bytes > _options.MaximumSnapshotBytes) throw SnapshotLimit("The remote snapshot exceeds its byte limit.");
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
            if (bytes > _options.MaximumSnapshotBytes) throw SnapshotLimit("The remote snapshot exceeds its byte limit.");
            if (_payloads.Count >= _options.MaximumSnapshotRecords - directory.Count)
                throw SnapshotLimit("The remote snapshot exceeds its record limit.");
            _payloads.Add(key, payload);
        }
    }

    private async ValueTask FetchVerifiedAsync(string key,
        RepositoryKeyDirectory.Entry prior, CancellationToken token, bool metadataOnly)
    {
        try
        {
            var payload = _pendingRead?.Key == key ? _pendingRead.Payload
                : _mutationReads is not null && _mutationReads.Remove(key, out var bytes) ? bytes
                : await _store.GetAsync(key, token).ConfigureAwait(false);
            if (payload is null || payload.Length != prior.Bytes)
                throw new InvalidDataException("The stored record does not match the change history.");
            _payloads.Add(key, payload);
            var revision = metadataOnly ? ValidateMetadata(key, payload) : Validate(key).RevisionTimestampUtcMicroseconds;
            if (revision != prior.Revision)
                throw new InvalidDataException("The revision does not match the change history.");
        }
        catch
        {
            _directory!.Clear();
            throw;
        }
    }
}
