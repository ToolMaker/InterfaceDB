using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Idb.Transport;

public sealed partial class SegmentCoreEncodedEnvelopeStore
{
    private const string FeedPrefix = ScopedEncodedStore.ChangeJournalPrefix;
    /// <summary>Maximum retained mutation keys per authenticated partition. Expired cursors require a snapshot.</summary>
    public int RetainedChangeCount { get; private init; } = 2048;
    private sealed record Change(long Sequence, string Key);
    private sealed record Journal(Guid Epoch, long Sequence, Change[] Entries);
    // One bounded entry per physical store, used only under its gate. Always reread
    // the durable bytes (including SegmentCore's integrity checks). Never reuse
    // decoded history across partitions or when even a single byte differs.
    private sealed record DecodedJournal(string Partition, byte[] Bytes, Journal Value);
    private DecodedJournal? _decodedJournal;
    private void RememberJournal(string partition, byte[] bytes, Journal value)
        => _decodedJournal = bytes.Length <= 1024 * 1024 && value.Entries.Length <= 8192
            ? new(partition, bytes, value) : null;
    private static string Cursor(Journal journal, long sequence) => $"{journal.Epoch:N}:{sequence.ToString(CultureInfo.InvariantCulture)}";
    private async ValueTask<Journal> ReadJournalAsync(string partition, CancellationToken token)
    {
        var bytes = await _store.GetAsync(FeedPrefix + partition, token).ConfigureAwait(false);
        if (bytes is null) return new(Guid.Empty, 0, []);
        if (bytes.Length > 16 * 1024 * 1024) throw new InvalidDataException("Change journal exceeds its bound.");
        if (_decodedJournal is { } cached && cached.Partition == partition && bytes.AsSpan().SequenceEqual(cached.Bytes))
            return cached.Value;
        var journal = JsonSerializer.Deserialize<Journal>(bytes) ?? throw new InvalidDataException("Invalid change journal.");
        if (journal.Sequence < 0 || journal.Entries is null || journal.Entries.Length > 100_000)
            throw new InvalidDataException("Invalid change journal.");
        long previous = 0;
        foreach (var change in journal.Entries)
        {
            if (change.Sequence <= previous || change.Sequence > journal.Sequence || string.IsNullOrEmpty(change.Key)
                || !change.Key.StartsWith(partition, StringComparison.Ordinal))
                throw new InvalidDataException("Invalid change journal order or partition.");
            previous = change.Sequence;
        }
        RememberJournal(partition, bytes, journal);
        return journal;
    }

    private async ValueTask<EncodedStoreResponse> ApplyTrackedBatchAsync(EncodedMutation[] mutations, string partition, CancellationToken token)
    {
        if (RetainedChangeCount is < 1 or > 100_000) throw new InvalidOperationException("Invalid change retention.");
        await ValidateMutationCapacityAsync(mutations, partition, token).ConfigureAwait(false);
        var journal = await ReadJournalAsync(partition, token).ConfigureAwait(false);
        long sequence = journal.Sequence;
        var retained = Math.Min(RetainedChangeCount, journal.Entries.Length + mutations.Length);
        var entries = new Change[retained];
        var previous = Math.Max(0, retained - mutations.Length);
        journal.Entries.AsSpan(journal.Entries.Length - previous).CopyTo(entries);
        var skipped = Math.Max(0, mutations.Length - retained);
        sequence = checked(sequence + skipped);
        for (int i = skipped; i < mutations.Length; i++)
            entries[previous + i - skipped] = new(checked(++sequence), mutations[i].Key);
        byte[] encoded;
        Journal next;
        var epoch = journal.Epoch == Guid.Empty ? Guid.NewGuid() : journal.Epoch;
        do
        {
            next = new(epoch, sequence, entries);
            encoded = JsonSerializer.SerializeToUtf8Bytes(next);
            if (encoded.Length <= 16 * 1024 * 1024) break;
            entries = entries[Math.Max(1, entries.Length / 2)..];
        } while (true);
        // Payload and sequence history commit in one engine transaction. Uncertain acknowledgement
        // cannot leave committed data absent from catch-up history.
        await using var transaction = await _store.BeginBatchAsync(token).ConfigureAwait(false);
        int affected = 0;
        foreach (var mutation in mutations)
        {
            if (mutation.Payload is not null) { await transaction.SaveAsync(mutation.Key, mutation.Payload, token).ConfigureAwait(false); affected++; }
            else if (await transaction.DeleteAsync(mutation.Key, token).ConfigureAwait(false)) affected++;
        }
        await transaction.SaveAsync(FeedPrefix + partition, encoded, token).ConfigureAwait(false);
        try
        {
            await transaction.CommitAsync(token).ConfigureAwait(false);
            _partitionIndex.ApplyCommitted(mutations);
            RememberJournal(partition, encoded, next);
        }
        catch (Exception exception)
        {
            // Only a commit attempt or failed derived-state update can make committed keys
            // disagree with this index. Validation/read failures must not evict other tenants.
            _decodedJournal = null;
            _partitionIndex.Invalidate();
            if (exception is EncodedStoreRequestRejectedException)
                throw new IOException("A derived-state update failed after a commit attempt.", exception);
            throw;
        }
        return new() { AffectedCount = affected };
    }

    private async ValueTask ValidateMutationCapacityAsync(EncodedMutation[] mutations, string partition, CancellationToken token)
    {
        // The adapter owns the store exclusively and holds its gate through commit.
        // Request validation rejected duplicate keys, so the same net change applies
        // to the physical key count and to this one authorized partition.
        var growth = 0;
        foreach (var mutation in mutations)
        {
            if (partition.Length != 0 && !mutation.Key.StartsWith(partition, StringComparison.Ordinal))
                throw new ArgumentException("A partitioned mutation escaped its authenticated partition.");
            var exists = await _store.ContainsKeyAsync(mutation.Key, token).ConfigureAwait(false);
            if (mutation.Payload is null) { if (exists) growth--; }
            else if (!exists) growth++;
        }

        // A delete of a missing key can still create a new change journal.
        var newJournal = !await _store.ContainsKeyAsync(FeedPrefix + partition, token).ConfigureAwait(false);
        if (growth <= 0 && !newJournal) return;

        // The primary index counts journal keys too. It is a conservative upper
        // bound for each limit. Count exact scopes only when the bound is ambiguous.
        var upperBound = (long)_store.Count;
        if ((!newJournal || upperBound < _maximumEnumerationKeys)
            && (growth <= 0 || (upperBound + growth <= _maximumEnumerationKeys
                && (partition.Length == 0 || upperBound + growth <= _maximumPartitionKeys))))
            return;

        var snapshot = _store.GetKeysSnapshot();
        var feedCount = 0;
        var partitionCount = 0;
        foreach (var key in snapshot)
        {
            token.ThrowIfCancellationRequested();
            if (key.StartsWith(FeedPrefix, StringComparison.Ordinal)) feedCount++;
            else if (partition.Length != 0 && key.StartsWith(partition, StringComparison.Ordinal)) partitionCount++;
        }
        if (newJournal && feedCount >= _maximumEnumerationKeys)
            throw new EncodedStoreRequestRejectedException(RemoteErrorCode.LimitExceeded,
                "The mutation would exceed the configured change-partition capacity.");
        if (growth > 0 && (long)snapshot.Count - feedCount + growth > _maximumEnumerationKeys)
            throw new EncodedStoreRequestRejectedException(RemoteErrorCode.LimitExceeded,
                "The mutation would exceed the configured store key capacity.");
        if (partition.Length != 0 && growth > 0 && (long)partitionCount + growth > _maximumPartitionKeys)
            throw new EncodedStoreRequestRejectedException(RemoteErrorCode.LimitExceeded,
                "The mutation would exceed the configured partition key capacity.");
    }

    IReadOnlySet<string> IGenerationStore.GetChangePartitions() => _store.GetKeysSnapshot()
        .Where(key => key.StartsWith(FeedPrefix, StringComparison.Ordinal))
        .Select(key => key[FeedPrefix.Length..])
        .ToHashSet(StringComparer.Ordinal);

    private async ValueTask<EncodedStoreResponse> ReadChangesAsync(EncodedStoreRequest request, CancellationToken token)
    {
        var journal = await ReadJournalAsync(request.Partition, token).ConfigureAwait(false);
        long after = 0;
        bool reset = request.AfterKey is null;
        if (request.AfterKey is { } cursor)
        {
            var pieces = cursor.Split(':');
            if (pieces.Length != 2 || !Guid.TryParseExact(pieces[0], "N", out var epoch)
                || !long.TryParse(pieces[1], NumberStyles.None, CultureInfo.InvariantCulture, out after))
                throw new ArgumentException("Invalid change cursor.");
            reset = epoch != journal.Epoch || after > journal.Sequence
                || (journal.Entries.Length > 0 && after < journal.Entries[0].Sequence - 1);
        }
        var high = Cursor(journal, journal.Sequence);
        if (reset) return new() { Found = true, Records = [], Payload = Encoding.UTF8.GetBytes(high) };
        if (after == journal.Sequence) return new() { Records = [], Payload = Encoding.UTF8.GetBytes(high) };
        // Validation guarantees increasing sequence numbers. A short catch-up
        // should visit only its suffix, even with a large retained history.
        int start = 0, end = journal.Entries.Length;
        while (start < end)
        {
            int mid = start + (end - start) / 2;
            if (journal.Entries[mid].Sequence <= after) start = mid + 1;
            else end = mid;
        }
        var selected = new List<EncodedRecord>(Math.Min(request.PageSize, journal.Entries.Length - start));
        long responseBytes = FrameOverheadReserve;
        for (int i = start; i < journal.Entries.Length && selected.Count < request.PageSize; i++)
        {
            var entry = journal.Entries[i];
            var bytes = Encoding.UTF8.GetByteCount(entry.Key) + RecordOverheadReserve;
            if (responseBytes + bytes > _limits.MaximumFrameBytes) break;
            selected.Add(new(entry.Key, [])); responseBytes += bytes;
        }
        var last = selected.Count == 0 ? after : journal.Entries[start + selected.Count - 1].Sequence;
        return new()
        {
            Records = selected.ToArray(),
            Payload = Encoding.UTF8.GetBytes(high),
            NextAfterKey = selected.Count > 0 && last < journal.Sequence ? Cursor(journal, last) : null
        };
    }
}
