// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Networking.Tcp;

/// <summary>
/// Retention format for durable TCP change feeds. Changes to the format take effect on the next
/// mutation of each partition, in the same transaction as the mutation. Existing cursors survive.
/// Older servers reject segmented feeds. Before downgrading, restore a compatible backup or
/// convert every segmented partition by writing to it in <see cref="SingleRecord"/> mode.
/// </summary>
public enum ChangeJournalLayout
{
    /// <summary>Continue existing segmented histories. New feeds use a single JSON document.</summary>
    Preserve,
    /// <summary>Consolidate retained changes into a single backwards-compatible JSON document.</summary>
    SingleRecord,
    /// <summary>Allow a second record for long histories. Reserve capacity for an extra key per partition
    /// and up to two history records per transaction. Short or byte-limited histories may use one document.</summary>
    Segmented,
    /// <summary>Remember the layout of an eligible new store with its first mutation.
    /// Existing stores without this decision keep their current layout.</summary>
    Automatic
}

/// <summary>Reason for the open-time choice. No partition name or data is exposed.</summary>
public enum ChangeJournalReason { Explicit, EmptyStore, Recorded, UnmarkedStore, ShortRetention, UnknownLimits, Capacity }

/// <summary>Applies to every partition. Segmented histories still use one record until rollover.</summary>
public readonly record struct ChangeJournalSelection(ChangeJournalLayout Requested, ChangeJournalLayout Effective,
    ChangeJournalReason Reason, bool RecordedOnOpen);

public interface IChangeJournalDiagnostics
{
    ChangeJournalSelection JournalSelection { get; }
}

public sealed partial class JournaledEncodedEnvelopeStore<TRecord, TCheckpoint>
{
    // A base suffix cannot be a partition unless it is empty or a canonical idbp1. prefix.
    // Existing servers ignore this key when listing both user data and change partitions.
    internal const string LayoutKey = FeedPrefix + BasePrefix + "@layout";
    private static ReadOnlySpan<byte> LayoutV1 => "IDBCJL1\n"u8;
    private enum MarkerChange { None, Record, Retire }

    // Only changed behind the same writer gate as the journal.
    private MarkerChange _marker;
    public ChangeJournalSelection JournalSelection { get; private init; }
    private ChangeJournalLayout Layout => JournalSelection.Effective;

    private static async ValueTask<ChangeJournalSelection> SelectLayoutAsync(ChangeJournalLayout requested,
        IDurableWindowedJournal<TRecord, TCheckpoint> store, TransportLimits limits, int maximumKeys, int retention,
        CancellationToken token)
    {
        // Older journal providers never advertised a layout budget. They must not
        // acquire an extra point lookup (some serve only ordered read windows).
        if (store.WriteLimits is not { } budget)
            return requested == ChangeJournalLayout.Automatic
                ? new(requested, ChangeJournalLayout.Preserve, ChangeJournalReason.UnknownLimits, false)
                : new(requested, requested, ChangeJournalReason.Explicit, false);
        bool empty = store.Count == 0;
        byte[]? marker = empty || budget.MaximumKeyBytes < LayoutKey.Length
            ? null : await store.GetAsync(LayoutKey, token).ConfigureAwait(false);
        if (marker is not null && !marker.AsSpan().SequenceEqual(LayoutV1))
            throw new InvalidDataException("Unsupported or damaged change history layout.");

        if (requested != ChangeJournalLayout.Automatic)
            return new(requested, requested, ChangeJournalReason.Explicit, marker is not null);
        if (!empty && marker is null) return Preserve(ChangeJournalReason.UnmarkedStore);
        if (retention <= MinimumTailEntries) return Preserve(ChangeJournalReason.ShortRetention);

        // Visible keys, one root and at most one base per partition, and one store marker.
        // Reserve the largest downgrade too (head, old base deletion, marker retirement).
        int batch = limits.MaximumBatchItems + 3;
        int keyBytes = Math.Max(LayoutKey.Length, limits.MaximumKeyBytes + FeedPrefix.Length + BasePrefix.Length);
        long bytes = (long)limits.MaximumFrameBytes + MaximumJournalBytes + 2L * keyBytes + 256
            + LayoutKey.Length + LayoutV1.Length + 64L * batch;
        if (budget.MaximumRecords < 3L * maximumKeys + 1 || budget.MaximumBatchRecords < batch
            || budget.MaximumKeyBytes < keyBytes || budget.MaximumBatchBytes < bytes)
            return Preserve(ChangeJournalReason.Capacity);

        return new(requested, ChangeJournalLayout.Segmented,
            empty ? ChangeJournalReason.EmptyStore : ChangeJournalReason.Recorded, marker is not null);

        ChangeJournalSelection Preserve(ChangeJournalReason reason)
            => new(requested, ChangeJournalLayout.Preserve, reason, marker is not null);
    }

    private const int MinimumTailEntries = 64;
    // Partition prefixes are empty or begin with "idbp1.". This suffix lives in the
    // reserved change-feed namespace and can never identify a user partition.
    private const string BasePrefix = "base:";
    private static ReadOnlySpan<byte> SegmentMagic => "IDBCJ2\r\n"u8;
    private const int SegmentHeaderSize = 20;
    private static readonly Journal EmptyJournal = new(Guid.Empty, 0, []);

    // The root is either the legacy JSON document or a non-JSON header followed by
    // a JSON tail. Older readers cannot mistake the tail for the complete history.
    private static int ReadSegmentHeader(ReadOnlySpan<byte> bytes, bool isBase, out int baseCount, out long baseSequence)
    {
        baseCount = 0;
        baseSequence = 0;
        if (!bytes.StartsWith(SegmentMagic)) return 0;
        if (isBase || bytes.Length <= SegmentHeaderSize)
            throw new InvalidDataException("Invalid segmented change journal header.");
        baseSequence = BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]);
        baseCount = BinaryPrimitives.ReadInt32LittleEndian(bytes[16..]);
        if (baseSequence <= 0 || baseCount is < 1 or > 100_000)
            throw new InvalidDataException("Invalid segmented change journal reference.");
        return SegmentHeaderSize;
    }

    // Only a suffix of the stable base is live. A cursor can seek across the
    // boundary without concatenating entries or exposing their expired prefix.
    private readonly record struct JournalWindow(DecodedJournal? Head, DecodedJournal? Base)
    {
        public Journal Latest => Head?.Value ?? EmptyJournal;
        public int BaseCount => Head?.BaseCount ?? 0;
        public int Count => BaseCount + Latest.Entries.Length;
        public Change this[int index] => index >= BaseCount ? Latest.Entries[index - BaseCount]
            : Base!.Value.Entries[Base.Value.Entries.Length - BaseCount + index];

        public void CopyLast(Span<Change> destination)
        {
            var tail = Latest.Entries;
            var headCount = Math.Min(destination.Length, tail.Length);
            var baseCount = destination.Length - headCount;
            if (baseCount > 0) Base!.Value.Entries.AsSpan(^baseCount).CopyTo(destination);
            tail.AsSpan(^headCount).CopyTo(destination[baseCount..]);
        }
    }

    private async ValueTask<JournalWindow> ReadJournalWithCacheAsync(
        IRecordReader reader, string partition, CancellationToken token)
    {
        var head = await ReadPartAsync(reader, partition, isBase: false, token).ConfigureAwait(false);
        if (head is null)
        {
            // Never create a new epoch over an incomplete segmented history.
            if (await reader.ContainsKeyAsync(FeedPrefix + BasePrefix + partition, token).ConfigureAwait(false))
                throw new InvalidDataException("Missing segmented change journal root.");
            return default;
        }
        if (head.BaseCount == 0) return new(head, null);

        // Both pieces must come from the same writer gate or pinned generation.
        var stable = await ReadPartAsync(reader, partition, isBase: true, token).ConfigureAwait(false);
        var tail = head.Value.Entries;
        if (stable is null || stable.Value.Epoch != head.Value.Epoch || head.Value.Epoch == Guid.Empty
            || stable.Value.Sequence != head.BaseSequence || stable.Value.Entries.Length < head.BaseCount
            || head.BaseCount + tail.Length > 100_000 || tail.Length == 0
            || tail[0].Sequence - 1 != head.BaseSequence || tail[^1].Sequence != head.Value.Sequence
            || head.Value.Sequence - head.BaseSequence != tail.Length
            || LogicalBytes(stable, head.BaseCount, head.Bytes) > MaximumJournalBytes)
            throw new InvalidDataException("Inconsistent segmented change journal.");
        return new(head, stable);
    }

    // Retention counts logical bytes in the legacy JSON representation. Expired
    // base entries and the private segment header do not consume cursor history.
    private static int LogicalBytes(DecodedJournal stable, int baseCount, byte[] head)
        => head.Length - SegmentHeaderSize + 1 + stable.LastEntryEndOffset
            - stable.EntryStartOffsets[stable.Value.Entries.Length - baseCount];

    private readonly record struct PendingJournal(DecodedJournal Head, DecodedJournal? WriteBase, bool DeleteBase)
    {
        public int WrittenBytes => Head.Bytes.Length + (WriteBase?.Bytes.Length ?? 0);
        public int Count => Head.BaseCount + Head.Value.Entries.Length;

        public void TraceLayout(int mutationCount)
        {
            var entries = Head.Value.Entries.Length;
            var previous = Math.Max(0, entries - mutationCount);
            var oldBytes = previous == 0 ? 0
                : (previous < entries ? Head.EntryStartOffsets[previous] - 1 : Head.LastEntryEndOffset)
                    - Head.EntryStartOffsets[0];
            if (WriteBase is not null)
                oldBytes += WriteBase.LastEntryEndOffset - WriteBase.EntryStartOffsets[0];
            TcpPhaseTrace.Log.HistoryLayout(WrittenBytes, oldBytes, entries - previous);
        }
    }

    private PendingJournal AppendChanges(string partition, JournalWindow current, EncodedMutation[] mutations)
    {
        var journal = current.Latest;
        var epoch = journal.Epoch == Guid.Empty ? Guid.NewGuid() : journal.Epoch;
        long sequence = checked(journal.Sequence + mutations.Length);
        int retained = Math.Min(RetainedChangeCount, current.Count + mutations.Length);
        int previous = Math.Max(0, retained - mutations.Length);
        var split = Layout == ChangeJournalLayout.Segmented
            || Layout == ChangeJournalLayout.Preserve && current.Base is not null;

        if (split && previous > 0 && mutations.Length > 0)
        {
            int baseCount = Math.Max(0, previous - journal.Entries.Length);
            // With retention R and batch size B, a tail of size T costs up to
            // T entries per append plus a base rewrite of R every ~T/B appends.
            // A floor avoids extra storage records for short histories.
            int threshold = Math.Max(MinimumTailEntries, (int)Math.Sqrt(2.0 * RetainedChangeCount * mutations.Length));
            DecodedJournal? writeBase = null;
            if (previous - baseCount >= threshold)
            {
                baseCount = previous;
                var entries = new Change[baseCount];
                current.CopyLast(entries);
                var bytes = EncodeJournalFull(epoch, journal.Sequence, entries, out var offsets, out var end);
                writeBase = new(BasePrefix + partition, bytes, new(epoch, journal.Sequence, entries), offsets, end);
            }

            if (baseCount > 0)
            {
                var stable = writeBase ?? current.Base!;
                var head = EncodeHead(retained, baseCount, stable.Value.Sequence);
                if (head.Bytes.Length <= MaximumJournalBytes && stable.Bytes.Length <= MaximumJournalBytes
                    && LogicalBytes(stable, baseCount, head.Bytes) <= MaximumJournalBytes)
                    return new(head, writeBase, false);
                // Apply the existing byte-limit trim to the whole logical window.
            }
        }

        while (true)
        {
            var head = EncodeHead(retained, 0, 0);
            if (head.Bytes.Length <= MaximumJournalBytes) return new(head, null, current.Base is not null);
            retained -= Math.Max(1, retained / 2);
        }

        DecodedJournal EncodeHead(int count, int baseCount, long baseSequence)
        {
            int headCount = count - baseCount;
            var entries = new Change[headCount];
            int oldCount = Math.Max(0, headCount - mutations.Length);
            current.CopyLast(entries.AsSpan(0, oldCount));
            int skipped = Math.Max(0, mutations.Length - headCount);
            for (int i = skipped; i < mutations.Length; i++)
                entries[oldCount + i - skipped] = new(journal.Sequence + i + 1, mutations[i].Key);

            var prior = oldCount <= journal.Entries.Length ? current.Head : null;
            var bytes = EncodeJournal(epoch, sequence, entries, oldCount, prior, out var offsets, out var end,
                baseCount > 0 ? SegmentHeaderSize : 0);
            if (baseCount > 0)
            {
                SegmentMagic.CopyTo(bytes);
                BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), baseSequence);
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), baseCount);
            }
            return new(partition, bytes, new(epoch, sequence, entries), offsets, end, baseCount, baseSequence);
        }
    }
}
