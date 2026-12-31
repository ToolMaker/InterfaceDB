using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Transactions;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Serialization;

namespace InterfaceDB.Networking.Tcp;

public sealed partial class JournaledEncodedEnvelopeStore<TRecord, TCheckpoint>
{
    private const string FeedPrefix = ScopedEncodedStore.ChangeJournalPrefix;
    private const int MaximumJournalBytes = 16 * 1024 * 1024;
    private const int MaximumCachedJournalBytesPerEntry = 1024 * 1024;
    private const int MaximumCachedJournalTotalBytes = 2 * 1024 * 1024;
    private const int MaximumCachedJournalPartitions = 8;
    private static readonly JsonEncodedText PropEpoch = JsonEncodedText.Encode("Epoch");
    private static readonly JsonEncodedText PropSequence = JsonEncodedText.Encode("Sequence");
    private static readonly JsonEncodedText PropEntries = JsonEncodedText.Encode("Entries");
    private static readonly JsonEncodedText PropKey = JsonEncodedText.Encode("Key");

    /// <summary>Maximum retained mutation keys per authenticated partition. Expired cursors require a snapshot.</summary>
    public int RetainedChangeCount { get; private init; } = 2048;
    private sealed record Change(long Sequence, string Key);
    private sealed record Journal(Guid Epoch, long Sequence, Change[] Entries);

    // Bounded LRU. Hold its lock only for immutable reference bookkeeping. Always reread the
    // durable bytes (including the provider's integrity checks). Never reuse decoded
    // history across partitions or when even a single byte differs.
    private sealed record DecodedJournal(string Partition, byte[] Bytes, Journal Value, int[] EntryStartOffsets, int LastEntryEndOffset);
    private readonly List<DecodedJournal> _decodedJournals = new(MaximumCachedJournalPartitions);
    private long _decodedJournalBytes;

    private void ClearDecodedJournals()
    {
        lock (_decodedJournals)
        {
            _decodedJournals.Clear();
            _decodedJournalBytes = 0;
        }
    }

    private int FindJournal(string partition)
    {
        for (int i = _decodedJournals.Count - 1; i >= 0; i--)
            if (_decodedJournals[i].Partition == partition) return i;
        return -1;
    }

    private DecodedJournal? RememberJournal(string partition, byte[] bytes, Journal value, int[] entryStartOffsets, int lastEntryEndOffset)
    {
        var index = FindJournal(partition);
        if (index >= 0)
        {
            _decodedJournalBytes -= _decodedJournals[index].Bytes.Length;
            _decodedJournals.RemoveAt(index);
        }
        if (bytes.Length > MaximumCachedJournalBytesPerEntry || value.Entries.Length > 8192) return null;
        while (_decodedJournals.Count >= MaximumCachedJournalPartitions
            || (_decodedJournals.Count > 0 && _decodedJournalBytes + bytes.Length > MaximumCachedJournalTotalBytes))
        {
            _decodedJournalBytes -= _decodedJournals[0].Bytes.Length;
            _decodedJournals.RemoveAt(0);
        }
        _decodedJournals.Add(new(partition, bytes, value, entryStartOffsets, lastEntryEndOffset));
        _decodedJournalBytes += bytes.Length;
        return _decodedJournals[^1];
    }

    private static string Cursor(Journal journal, long sequence) => $"{journal.Epoch:N}:{sequence.ToString(CultureInfo.InvariantCulture)}";

    internal static ValueTask<byte[]?> ReadJournalBytesAsync(IRecordReader store, string key, byte[]? candidate, CancellationToken token)
        => candidate is not null && store is IVerifiedJournalReader reader
            ? reader.ReadVerifiedAsync(key, candidate, token)
            : store.GetAsync(key, token);

    private async ValueTask<(Journal Journal, DecodedJournal? Cached)> ReadJournalWithCacheAsync(
        IRecordReader reader, string partition, CancellationToken token)
    {
        DecodedJournal? cached;
        lock (_decodedJournals)
        {
            var index = FindJournal(partition);
            cached = index < 0 ? null : _decodedJournals[index];
            if (cached is not null && index != _decodedJournals.Count - 1)
            {
                _decodedJournals.RemoveAt(index);
                _decodedJournals.Add(cached);
            }
        }
        var bytes = await ReadJournalBytesAsync(reader, FeedPrefix + partition, cached?.Bytes, token).ConfigureAwait(false);
        if (bytes is null) return (new(Guid.Empty, 0, []), null);
        if (bytes.Length > MaximumJournalBytes) throw new InvalidDataException("Change journal exceeds its bound.");
        if (cached is not null && (ReferenceEquals(bytes, cached.Bytes) || bytes.AsSpan().SequenceEqual(cached.Bytes)))
        {
            if (TcpPhaseTrace.Log.IsEnabled()) TcpPhaseTrace.Log.HistoryRead(bytes.Length, 0);
            return (cached.Value, cached);
        }
        if (TcpPhaseTrace.Log.IsEnabled()) TcpPhaseTrace.Log.HistoryRead(bytes.Length, 1);
        var journal = DecodeJournal(bytes, partition, out var entryStartOffsets, out var lastEntryEndOffset);
        lock (_decodedJournals)
        {
            // A reader of an earlier generation may warm a cold cache but
            // must not replace the writer's newer decoded history.
            if (Volatile.Read(ref _disposed) != 0 || !ReferenceEquals(reader, _store) && FindJournal(partition) >= 0)
                return (journal, null);
            return (journal, RememberJournal(partition, bytes, journal, entryStartOffsets, lastEntryEndOffset));
        }
    }

    private static Journal DecodeJournal(byte[] bytes, string partition, out int[] entryStartOffsets, out int lastEntryEndOffset)
    {
        var reader = new Utf8JsonReader(bytes, isFinalBlock: true, state: default);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("Invalid change journal.");
        Guid epoch = default;
        long sequence = 0;
        Change[]? entries = null;
        int[] offsets = [];
        int endOffset = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new InvalidDataException("Invalid change journal.");
            if (reader.ValueTextEquals("Epoch"u8))
            {
                if (!reader.Read() || !reader.TryGetGuid(out epoch))
                    throw new InvalidDataException("Invalid change journal.");
            }
            else if (reader.ValueTextEquals("Sequence"u8))
            {
                if (!reader.Read() || !reader.TryGetInt64(out sequence))
                    throw new InvalidDataException("Invalid change journal.");
            }
            else if (reader.ValueTextEquals("Entries"u8))
            {
                if (!reader.Read()) throw new InvalidDataException("Invalid change journal.");
                if (reader.TokenType == JsonTokenType.Null)
                {
                    entries = null;
                    continue;
                }
                if (reader.TokenType != JsonTokenType.StartArray)
                    throw new InvalidDataException("Invalid change journal.");
                var list = new List<Change>();
                var offsetList = new List<int>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.StartObject)
                        throw new InvalidDataException("Invalid change journal.");
                    if (list.Count >= 100_000)
                        throw new InvalidDataException("Invalid change journal.");
                    offsetList.Add((int)reader.TokenStartIndex);
                    long entrySeq = 0;
                    string? entryKey = null;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName)
                            throw new InvalidDataException("Invalid change journal.");
                        if (reader.ValueTextEquals("Sequence"u8))
                        {
                            if (!reader.Read() || !reader.TryGetInt64(out entrySeq))
                                throw new InvalidDataException("Invalid change journal.");
                        }
                        else if (reader.ValueTextEquals("Key"u8))
                        {
                            if (!reader.Read()) throw new InvalidDataException("Invalid change journal.");
                            entryKey = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
                        }
                        else
                        {
                            reader.Skip();
                        }
                    }
                    endOffset = (int)reader.BytesConsumed;
                    list.Add(new(entrySeq, entryKey!));
                }
                entries = list.ToArray();
                offsets = offsetList.ToArray();
            }
            else
            {
                reader.Skip();
            }
        }
        // Consume the entire final block before caching it or reusing its encoded entries.
        // The default reader permits trailing JSON whitespace and rejects a second value.
        if (reader.Read()) throw new JsonException("Unexpected content after the change journal.");
        if (sequence < 0 || entries is null || entries.Length > 100_000)
            throw new InvalidDataException("Invalid change journal.");
        long previous = 0;
        for (int i = 0; i < entries.Length; i++)
        {
            var change = entries[i];
            if (change.Sequence <= previous || change.Sequence > sequence || string.IsNullOrEmpty(change.Key)
                || !change.Key.StartsWith(partition, StringComparison.Ordinal))
                throw new InvalidDataException("Invalid change journal order or partition.");
            previous = change.Sequence;
        }
        entryStartOffsets = offsets;
        lastEntryEndOffset = endOffset;
        return new(epoch, sequence, entries);
    }

    private static byte[] EncodeJournal(Guid epoch, long sequence, Change[] entries, int previousCount,
        DecodedJournal? prior, out int[] entryStartOffsets, out int lastEntryEndOffset)
    {
        if (prior is not null && previousCount > 0 && prior.EntryStartOffsets.Length == prior.Value.Entries.Length)
        {
            int dropCount = prior.Value.Entries.Length - previousCount;
            int retainedStart = prior.EntryStartOffsets[dropCount];
            int retainedLength = prior.LastEntryEndOffset - retainedStart;
            int newCount = entries.Length - previousCount;

            Span<byte> prefix = stackalloc byte[128];
            int prefixLen = WriteJournalPrefix(prefix, epoch, sequence);

            // Encode only the newly appended entries into a temporary pooled writer.
            using var suffixWriter = new PooledByteBufferWriter(Math.Max(256, newCount * 96));
            // The prefix and retained slice already fix the destination of the
            // new entries. Record final offsets directly, without a second array.
            int suffixOffset = checked(prefixLen + retainedLength);
            var offsets = new int[entries.Length];
            if (newCount > 0)
            {
                using var json = new Utf8JsonWriter(suffixWriter, new JsonWriterOptions { SkipValidation = true });
                for (int i = 0; i < newCount; i++)
                {
                    suffixWriter.Write(","u8);
                    offsets[previousCount + i] = checked(suffixOffset + suffixWriter.WrittenCount);
                    WriteChangeEntry(json, entries[previousCount + i]);
                    json.Flush();
                    json.Reset();
                }
            }

            long totalLength = (long)prefixLen + retainedLength + suffixWriter.WrittenCount + 2;
            if (totalLength <= MaximumJournalBytes)
            {
                var result = new byte[(int)totalLength];
                prefix[..prefixLen].CopyTo(result);
                prior.Bytes.AsSpan(retainedStart, retainedLength).CopyTo(result.AsSpan(prefixLen));
                suffixWriter.WrittenSpan.CopyTo(result.AsSpan(suffixOffset));
                int endOfEntries = suffixOffset + suffixWriter.WrittenCount;
                result[endOfEntries] = (byte)']';
                result[endOfEntries + 1] = (byte)'}';

                int shift = prefixLen - retainedStart;
                var priorOffsets = prior.EntryStartOffsets;
                for (int i = 0; i < previousCount; i++)
                    offsets[i] = priorOffsets[dropCount + i] + shift;

                entryStartOffsets = offsets;
                lastEntryEndOffset = endOfEntries;
                return result;
            }
        }

        return EncodeJournalFull(epoch, sequence, entries, out entryStartOffsets, out lastEntryEndOffset);
    }

    private static byte[] EncodeJournalFull(Guid epoch, long sequence, Change[] entries,
        out int[] entryStartOffsets, out int lastEntryEndOffset)
    {
        using var buffer = new PooledByteBufferWriter(Math.Max(256, 96 + entries.Length * 96));
        Span<byte> prefix = stackalloc byte[128];
        int prefixLen = WriteJournalPrefix(prefix, epoch, sequence);
        prefix[..prefixLen].CopyTo(buffer.GetSpan(prefixLen));
        buffer.Advance(prefixLen);

        var offsets = new int[entries.Length];
        if (entries.Length > 0)
        {
            using var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true });
            for (int i = 0; i < entries.Length; i++)
            {
                if (i > 0) buffer.Write(","u8);
                offsets[i] = buffer.WrittenCount;
                WriteChangeEntry(json, entries[i]);
                json.Flush();
                json.Reset();
            }
        }
        int endOfEntries = buffer.WrittenCount;
        var tail = buffer.GetSpan(2);
        tail[0] = (byte)']';
        tail[1] = (byte)'}';
        buffer.Advance(2);

        entryStartOffsets = offsets;
        lastEntryEndOffset = endOfEntries;
        return buffer.WrittenSpan.ToArray();
    }

    private static int WriteJournalPrefix(Span<byte> destination, Guid epoch, long sequence)
    {
        // {"Epoch":"xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx","Sequence":123,"Entries":[
        int pos = 0;
        "{\"Epoch\":\""u8.CopyTo(destination);
        pos += 10;
        Utf8Formatter.TryFormat(epoch, destination[pos..], out int guidLen, 'D');
        pos += guidLen;
        "\",\"Sequence\":"u8.CopyTo(destination[pos..]);
        pos += 13;
        Utf8Formatter.TryFormat(sequence, destination[pos..], out int seqLen);
        pos += seqLen;
        ",\"Entries\":["u8.CopyTo(destination[pos..]);
        pos += 12;
        return pos;
    }

    private static void WriteChangeEntry(Utf8JsonWriter writer, Change entry)
    {
        writer.WriteStartObject();
        writer.WriteNumber(PropSequence, entry.Sequence);
        writer.WriteString(PropKey, entry.Key);
        writer.WriteEndObject();
    }

    // Only our freshly encoded history can be shared with the decoded journal
    // cache. Mutation payloads are visible to the injected partition index.
    internal static ValueTask StageJournalAsync(IAtomicRecordBatch batch, string key, byte[] snapshot, CancellationToken token)
        => batch is IImmutableJournalBatch journal
            ? journal.SaveJournalAsync(key, snapshot, token)
            : batch.SaveAsync(key, snapshot, token);

    private async ValueTask<EncodedStoreResponse> ApplyTrackedBatchAsync(EncodedMutation[] mutations, string partition, CancellationToken token,
        bool captureCommitCursors = false)
    {
        if (RetainedChangeCount is < 1 or > 100_000) throw new InvalidOperationException("Invalid change retention.");
        await ValidateMutationCapacityAsync(mutations, partition, token).ConfigureAwait(false);
        var (journal, cached) = await ReadJournalWithCacheAsync(_store, partition, token).ConfigureAwait(false);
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
        int[] entryStartOffsets;
        int lastEntryEndOffset;
        Journal next;
        var epoch = journal.Epoch == Guid.Empty ? Guid.NewGuid() : journal.Epoch;
        var usePrior = cached;
        var usePrevious = previous;
        do
        {
            next = new(epoch, sequence, entries);
            encoded = EncodeJournal(epoch, sequence, entries, usePrevious, usePrior, out entryStartOffsets, out lastEntryEndOffset);
            if (encoded.Length <= MaximumJournalBytes) break;
            entries = entries[Math.Max(1, entries.Length / 2)..];
            usePrior = null;
            // Re-encoding invalidates reuse of prior offsets. The newest entries
            // can still include previous changes after trimming to the byte limit.
            usePrevious = Math.Max(0, entries.Length - mutations.Length);
        } while (true);
        if (TcpPhaseTrace.Log.IsEnabled())
        {
            // Include separators with their following entry. Even when retained
            // bytes are reused during encoding, the complete journal is written.
            int oldBytes = usePrevious > 0
                ? (usePrevious < entries.Length ? entryStartOffsets[usePrevious] - 1 : lastEntryEndOffset)
                    - entryStartOffsets[0]
                : 0;
            TcpPhaseTrace.Log.HistoryLayout(encoded.Length, oldBytes, entries.Length - usePrevious);
        }
        // Payload and sequence history commit in one engine transaction. Uncertain acknowledgement
        // cannot leave committed data absent from catch-up history.
        await using var transaction = await _store.BeginBatchAsync(token).ConfigureAwait(false);
        int affected = 0;
        bool attempting = false, committed = false;
        try
        {
            for (int i = 0; i < mutations.Length; i++)
            {
                var mutation = mutations[i];
                if (mutation.Payload is not null) { await transaction.SaveAsync(mutation.Key, mutation.Payload, token).ConfigureAwait(false); affected++; }
                else if (await transaction.DeleteAsync(mutation.Key, token).ConfigureAwait(false)) affected++;
            }
            await StageJournalAsync(transaction, FeedPrefix + partition, encoded, token).ConfigureAwait(false);
            attempting = true;
            await transaction.CommitAsync(token).ConfigureAwait(false);
            committed = true;
            if (TcpPhaseTrace.Log.IsEnabled()) TcpPhaseTrace.Log.HistoryCommit(encoded.Length, entries.Length);
            _partitionIndex.ApplyCommitted(mutations);
            lock (_decodedJournals) RememberJournal(partition, encoded, next, entryStartOffsets, lastEntryEndOffset);
        }
        catch (Exception error) when (!committed && _store.IsCapacityRejection(error))
        {
            throw new EncodedStoreRequestRejectedException(RemoteErrorCode.LimitExceeded,
                "The batch exceeds the physical store capacity.");
        }
        catch (Exception exception) when (attempting)
        {
            // Only a commit attempt or failed derived-state update can make committed keys
            // disagree with this index. Validation/read failures must not evict other tenants.
            ClearDecodedJournals();
            _partitionIndex.Invalidate();
            if (exception is EncodedStoreRequestRejectedException)
                throw new IOException("A derived-state update failed after a commit attempt.", exception);
            throw;
        }
        finally
        {
            // A snapshot pinned before this commit may still read its old
            // records but must never select a page from the new key index.
            if (attempting) Interlocked.Increment(ref _indexVersion);
        }
        // Both positions come from this gate and transaction, even if retention trimmed the batch.
        return new()
        {
            AffectedCount = affected,
            CommitCursors = captureCommitCursors ? new(Cursor(journal, journal.Sequence), Cursor(next, next.Sequence)) : null
        };
    }

    private async ValueTask ValidateMutationCapacityAsync(EncodedMutation[] mutations, string partition, CancellationToken token)
    {
        // The adapter owns the store exclusively and holds its gate through commit.
        // Request validation rejected duplicate keys, so the same net change applies
        // to the physical key count and to this one authorized partition.
        var growth = 0;
        for (int i = 0; i < mutations.Length; i++)
        {
            var mutation = mutations[i];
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
        for (int i = 0; i < snapshot.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var key = snapshot[i];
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

    IReadOnlySet<string> IGenerationStore.GetChangePartitions() => GetChangePartitions();

    internal IReadOnlySet<string> GetChangePartitions()
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in _store.GetKeysSnapshot())
            if (key.StartsWith(FeedPrefix, StringComparison.Ordinal))
                result.Add(key[FeedPrefix.Length..]);
        return result;
    }

    private async ValueTask<EncodedStoreResponse> ReadChangesAsync(IRecordReader reader, EncodedStoreRequest request, CancellationToken token)
    {
        var (journal, _) = await ReadJournalWithCacheAsync(reader, request.Partition, token).ConfigureAwait(false);
        long after = 0;
        bool reset = request.AfterKey is null;
        if (request.AfterKey is { } cursor)
        {
            var span = cursor.AsSpan();
            int colon = span.IndexOf(':');
            if (colon <= 0 || colon == span.Length - 1 || span[(colon + 1)..].IndexOf(':') >= 0
                || !Guid.TryParseExact(span[..colon], "N", out var epoch)
                || !long.TryParse(span[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out after))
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
            int mid = start + ((end - start) >> 1);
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
