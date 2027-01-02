// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Collections.Immutable;
using System.IO.Hashing;
using InterfaceDB.Engine.Storage.Records;

namespace InterfaceDB.Engine.Storage.Resident;

// No published payload ever belongs to a caller. The only ingress paths are a
// transfer of ownership from a journal, an owned save, or a borrowed-buffer copy.
internal sealed class ResidentValue
{
    private readonly byte[]? _payload;
    // A reference recovered from a verified size directory gets its extra
    // in-memory checksum on the first provider-verified read.
    private long _checksum = -1;
    internal string Key { get; }
    internal int Size { get; }
    internal int WindowBytes { get; }
    internal int Charge => WindowBytes - (Referenced ? Size : 0);
    internal bool Referenced => _payload is null;

    internal ResidentValue(string key, int length)
    {
        Key = key;
        Size = length;
        WindowBytes = checked(8 + Mutation.Utf8.GetByteCount(key) + length);
    }

    internal ResidentValue(string key, byte[] payload, IResidentPayloadPolicy? policy) : this(key, payload.Length)
    {
        _checksum = Crc32.HashToUInt32(payload);
        if (policy?.Retain(Size) != false) _payload = payload;
    }

    internal byte[] Verify(byte[]? owned)
    {
        if (owned is null || owned.Length != Size)
            throw new InvalidDataException("Record length does not match its committed directory entry.");
        var hash = Crc32.HashToUInt32(owned);
        var expected = Volatile.Read(ref _checksum);
        if (expected == -1) expected = Interlocked.CompareExchange(ref _checksum, hash, -1);
        if (expected != -1 && expected != hash)
            throw new InvalidDataException("Record checksum does not match its committed directory entry.");
        return owned;
    }

    internal byte[] Copy() => Verify((byte[])_payload!.Clone());
    internal ResidentRecord Read() => new(Key, Copy());
}

// The immutable map path-copies changed branches. Holding a reference pins a
// whole point in time, including absences, without copying the key inventory.
internal sealed record ResidentRoot(ImmutableDictionary<string, ResidentValue> Records,
    long Bytes, int References, long Publications, long Transactions, long SharedPublications)
{
    internal static async ValueTask<ResidentRoot> LoadAsync<TRecord, TCheckpoint>(
        IDurableWindowedJournal<TRecord, TCheckpoint> journal, ResidentLimits limits,
        ResidentOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var budget = options.MaximumResidentBytes;
        var count = journal.Count;
        if (count > limits.MaximumRecords || 9L * count > budget) throw TooLarge();
        var keys = journal.GetKeysSnapshot();
        if (keys.Count != count) throw InvalidInventory();

        var rows = ImmutableDictionary.CreateBuilder<string, ResidentValue>(StringComparer.Ordinal);
        long bytes = 0;
        int referenced = 0;
        // The backing journal has already recovered and verified its durable
        // state. Plan references from its own directory during exclusive open.
        // Unknown sizes still take the ordinary bounded payload path.
        if (options.PayloadPolicy is { } placement && journal is IJournalPayloadLengths sizes)
        {
            var fetch = new List<string>();
            foreach (var key in keys)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(key) || Mutation.Utf8.GetByteCount(key) > limits.MaximumKeyBytes)
                    throw InvalidInventory();
                if (!sizes.TryGetPayloadLength(key, out var length)) { fetch.Add(key); continue; }
                if (length < 0 || length > limits.MaximumRecordBytes) throw InvalidInventory();
                if (placement.Retain(length)) { fetch.Add(key); continue; }
                var entry = new ResidentValue(key, length);
                bytes += entry.Charge;
                referenced++;
                if (bytes > budget) throw TooLarge();
                if (!rows.TryAdd(key, entry)) throw InvalidInventory();
            }
            keys = fetch;
        }
        for (int start = 0; start < keys.Count;)
        {
            token.ThrowIfCancellationRequested();
            var size = Math.Min(keys.Count - start, Math.Min(limits.ScanBatchRecords, limits.MaximumBatchRecords));
            var window = new string[size];
            for (int i = 0; i < size; i++) window[i] = keys[start + i];
            // Temporary windows obey the provider's byte limit even if the
            // retention policy may discard payloads after validating them.
            var allowed = options.PayloadPolicy is null
                ? (int)Math.Min(limits.MaximumBatchBytes, budget - bytes)
                : limits.MaximumBatchBytes;
            while (!journal.FitsReadWindow(window.AsSpan(0, size), allowed, token))
            {
                if (size == 1) throw TooLarge();
                size /= 2;
            }
            var selected = new ArraySegment<string>(window, 0, size);
            var expected = new HashSet<string>(selected, StringComparer.Ordinal);
            var records = await journal.ReadManyAsync(selected, token)
                .ConfigureAwait(false);
            if (records.Count != size) throw InvalidInventory();
            foreach (var record in records)
            {
                token.ThrowIfCancellationRequested();
                var (key, payload) = journal.Unpack(record);
                if (!expected.Remove(key) || string.IsNullOrWhiteSpace(key) || payload is null ||
                    Mutation.Utf8.GetByteCount(key) > limits.MaximumKeyBytes || payload.Length > limits.MaximumRecordBytes)
                    throw InvalidInventory();
                var value = new ResidentValue(key, payload, options.PayloadPolicy);
                if (value.Referenced) referenced++;
                bytes += value.Charge;
                if (bytes > budget) throw TooLarge();
                if (!rows.TryAdd(key, value)) throw InvalidInventory();
            }
            start += size;
        }
        if (rows.Count != count || journal.Count != count) throw InvalidInventory();
        return new(rows.ToImmutable(), bytes, referenced, 0, 0, 0);

        static InvalidDataException InvalidInventory() => new("Backing journal does not match its exclusive inventory.");
    }

    internal static ResidentAdmissionException TooLarge() => new("The committed working set exceeds the resident limit.");

    internal byte[]? Get(string key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return Records.TryGetValue(key, out var value) ? value.Copy() : null;
    }

    internal bool Contains(string key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return Records.ContainsKey(key);
    }

    internal bool Fits(ReadOnlySpan<string> keys, int budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        foreach (var key in keys)
        {
            token.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            if (!Records.TryGetValue(key, out var value)) continue;
            if (value.WindowBytes > budget) return false;
            budget -= value.WindowBytes;
        }
        return budget >= 0;
    }

    internal IReadOnlyList<ResidentRecord> Many(IReadOnlyList<string> keys, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(keys);
        var result = new List<ResidentRecord>(Math.Min(keys.Count, Records.Count));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            token.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            if (seen.Add(key) && Records.TryGetValue(key, out var value)) result.Add(value.Read());
        }
        return result;
    }

    internal IReadOnlyList<ResidentRecord>? Complete(ReadOnlySpan<string> keys, int budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (budget < 0 || keys.Length > budget / 9) return null;
        var selected = ArrayPool<ResidentValue>.Shared.Rent(keys.Length);
        try
        {
            for (int i = 0; i < keys.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                ArgumentException.ThrowIfNullOrWhiteSpace(keys[i]);
                if (!Records.TryGetValue(keys[i], out var value) || value.Referenced || value.WindowBytes > budget)
                    return null;
                selected[i] = value;
                budget -= value.WindowBytes;
            }
            var result = new ResidentRecord[keys.Length];
            for (int i = 0; i < keys.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                result[i] = selected[i].Read();
            }
            return result;
        }
        finally { ArrayPool<ResidentValue>.Shared.Return(selected, clearArray: true); }
    }
}
