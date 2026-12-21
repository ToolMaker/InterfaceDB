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

    // The lease excludes other writers between reading the change cursor and reading
    // the final values. No client change is applied speculatively on acknowledgement.
    private async ValueTask ReadChangesAsync(HashSet<string> keys, CancellationToken token)
    {
        var directory = _directory!;
        var bytes = 0L;
        if (_options.RecordProjection is null)
        {
            keys.Remove(ClockKey);
            var clock = await _store.GetAsync(ClockKey, token).ConfigureAwait(false);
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
        foreach (var key in keys)
        {
            var payload = await _store.GetAsync(key, token).ConfigureAwait(false);
            if (payload is null) continue;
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
            var payload = await _store.GetAsync(key, token).ConfigureAwait(false);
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
