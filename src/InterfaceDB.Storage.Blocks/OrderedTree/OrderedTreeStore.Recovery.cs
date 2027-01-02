// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using static InterfaceDB.Engine.Storage.Records.Mutation;
using static InterfaceDB.Engine.Storage.Records.StoreFile;

namespace InterfaceDB.Engine.Storage.Orion;

internal sealed partial class OrderedTreeStore
{
    private const int OverflowWindowBytes = 64 * 1024;

    private void Recover(CancellationToken token)
    {
        Span<byte> header = stackalloc byte[FileHeader];
        _file.ReadExactly(header, 0, token);
        _file.DecodeLayout(header);
        VerifyChecksum(header);
        if (!header[..8].SequenceEqual("IDBTRE01"u8) || BinaryPrimitives.ReadInt32LittleEndian(header[8..]) != 1 ||
            BinaryPrimitives.ReadInt32LittleEndian(header[12..]) != _options.LeafBytes)
            throw new InvalidDataException("Unsupported ordered tree format or wrong leaf size.");

        _end = FileHeader;
        var length = _file.Length;
        var scratch = new byte[OverflowWindowBytes];
        var checksum = new Crc32();
        Span<byte> trailer = stackalloc byte[Trailer];
        var root = default(Address);
        var expected = 0;
        while (length - _end >= Header)
        {
            _file.ReadExactly(header[..Header], _end, token);
            if (_file.IsFree(header[0])) break;
            VerifyChecksum(header[..Header]);
            var bytes = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            var sequence = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != FrameMagic ||
                sequence != checked(_sequence + 1) || bytes < Header + Trailer || bytes > _options.MaximumCommitBytes)
                throw new InvalidDataException("Invalid tree transaction header.");
            if (length - _end < bytes) break;

            // Bound recovery memory independently of the largest allowed transaction.
            checksum.Reset();
            checksum.Append(header[..Header]);
            for (var pos = Header; pos < bytes - Trailer;)
            {
                var take = Math.Min(scratch.Length, bytes - Trailer - pos);
                _file.ReadExactly(scratch.AsSpan(0, take), _end + pos, token);
                checksum.Append(scratch.AsSpan(0, take));
                pos += take;
            }
            _file.ReadExactly(trailer, _end + bytes - Trailer, token);
            checksum.Append(trailer[..^4]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(trailer) != CommitMagic ||
                BinaryPrimitives.ReadInt64LittleEndian(trailer[20..]) != sequence ||
                BinaryPrimitives.ReadUInt32LittleEndian(trailer[^4..]) != checksum.GetCurrentHashAsUInt32())
                throw new InvalidDataException("Invalid tree transaction checksum or trailer.");

            root = ReadAddress(trailer[4..]);
            expected = BinaryPrimitives.ReadInt32LittleEndian(trailer[16..]);
            if (expected < 0 || expected > _options.MaximumRecords || (expected == 0) != (root == default))
                throw new InvalidDataException("Invalid root record count.");
            if (expected != 0) ValidateAddress(root, _end + bytes - Trailer, _options.LargestLeaf);
            _sequence = sequence;
            _end += bytes;
        }

        if (expected > 0)
        {
            string? previous = null;
            var remaining = expected;
            _root = LoadDirectory(root, _end - Trailer, 1, ref previous, ref remaining, scratch, token);
            if (remaining != 0 || _root.Count != expected)
                throw new InvalidDataException("Tree root count differs from its contents.");
        }
        token.ThrowIfCancellationRequested();
        if (_end != length)
        {
            // Never truncate until ALL complete frames and the current tree have passed.
            _tailRemoved = _file.FinishTail(_end, length, token);
        }
    }

    private static Address ReadAddress(ReadOnlySpan<byte> bytes)
        => new(BinaryPrimitives.ReadInt64LittleEndian(bytes), BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]));

    private static void ValidateAddress(Address address, long before, int maximumBytes)
    {
        if (address.Offset < FileHeader + Header || address.Bytes < NodeOverhead ||
            address.Bytes > maximumBytes || address.Offset > before - address.Bytes)
            throw new InvalidDataException("Invalid ordered tree address.");
    }

    private byte[] ReadNode(Address address, CancellationToken token)
    {
        var bytes = new byte[address.Bytes];
        _file.ReadExactly(bytes, address.Offset, token);
        VerifyChecksum(bytes);
        return bytes;
    }

    private Node LoadDirectory(Address address, long before, int depth, ref string? previous, ref int remaining,
        byte[] scratch, CancellationToken token)
    {
        if (depth > MaxDepth || remaining < 1) throw new InvalidDataException("Invalid tree size or height.");
        ValidateAddress(address, before, _options.LargestLeaf);
        var bytes = ReadNode(address, token);
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes) == BranchMagic)
        {
            var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4));
            if (count is < 1 or > Fanout || address.Bytes != NodeOverhead + 12 * count)
                throw new InvalidDataException("Invalid branch size.");
            var children = new Node[count];
            for (var i = 0; i < count; i++)
                children[i] = LoadDirectory(ReadAddress(bytes.AsSpan(8 + i * 12)), address.Offset, depth + 1,
                    ref previous, ref remaining, scratch, token);
            return Branch(address, children);
        }

        var entries = DecodeLeaf(bytes, address.Offset);
        if (entries.Length > remaining || (previous is not null && string.CompareOrdinal(previous, entries[0].Key) >= 0))
            throw new InvalidDataException("Overlapping or excessive tree entries.");
        remaining -= entries.Length;
        previous = entries[^1].Key;
        var maximum = 0;
        foreach (var entry in entries)
        {
            maximum = Math.Max(maximum, entry.Length);
            if (entry.Overflow == 0) continue;
            if (entry.Length <= scratch.Length - NodeOverhead) ReadWholeOverflow(entry, scratch, token);
            else ReadOverflowChunks(entry, scratch, token);
        }
        CacheLeaf(address, entries);
        return new(address, previous, entries.Length, maximum, 1, null);
    }

    private Entry[] DecodeLeaf(byte[] bytes, long offset)
    {
        var body = bytes.AsSpan(0, bytes.Length - 4);
        var count = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(body) != LeafMagic || body.Length < 10 ||
            count < 1 || count > (body.Length - 10) / 6)
            throw new InvalidDataException("Invalid ordered leaf.");
        var prefixBytes = BinaryPrimitives.ReadUInt16LittleEndian(body[8..]);
        if (prefixBytes > _options.MaximumKeyBytes || prefixBytes > body.Length - 10 ||
            (count > 1 && bytes.Length + (long)(count - 1) * prefixBytes > _options.LeafBytes))
            throw new InvalidDataException("Invalid expanded leaf size.");
        var prefix = DecodeKey(body.Slice(10, prefixBytes));
        var pos = 10 + prefixBytes;
        var entries = new Entry[count];
        for (var i = 0; i < count; i++)
        {
            if (body.Length - pos < 6) throw new InvalidDataException("Truncated tree entry.");
            var suffixBytes = BinaryPrimitives.ReadUInt16LittleEndian(body[pos..]);
            var storedLength = BinaryPrimitives.ReadInt32LittleEndian(body[(pos + 2)..]);
            pos += 6;
            if (suffixBytes > body.Length - pos || suffixBytes + prefixBytes > _options.MaximumKeyBytes ||
                storedLength > _options.InlineBytes || storedLength > _options.MaximumRecordBytes ||
                storedLength < -_options.MaximumRecordBytes)
                throw new InvalidDataException("Invalid tree entry length.");
            var key = prefix + DecodeKey(body.Slice(pos, suffixBytes));
            if (string.IsNullOrWhiteSpace(key) || (i > 0 && string.CompareOrdinal(entries[i - 1].Key, key) >= 0))
                throw new InvalidDataException("Invalid or unordered tree key.");
            pos += suffixBytes;
            if (storedLength >= 0)
            {
                if (storedLength > body.Length - pos) throw new InvalidDataException("Truncated inline value.");
                entries[i] = new(key, bytes.AsMemory(pos, storedLength), 0, storedLength);
                pos += storedLength;
            }
            else
            {
                if (body.Length - pos < 8 || -storedLength <= _options.InlineBytes)
                    throw new InvalidDataException("Invalid overflow reference.");
                var spill = BinaryPrimitives.ReadInt64LittleEndian(body[pos..]);
                ValidateAddress(new(spill, NodeOverhead - storedLength), offset, _options.MaximumRecordBytes + NodeOverhead);
                entries[i] = new(key, default, spill, -storedLength);
                pos += 8;
            }
        }
        if (pos != body.Length) throw new InvalidDataException("Unexpected trailing tree leaf data.");
        return entries;
    }

    private static string DecodeKey(ReadOnlySpan<byte> bytes)
    {
        try { return Utf8.GetString(bytes); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("Invalid tree UTF-8.", error); }
    }

    private static void CheckOverflowHeader(Entry entry, ReadOnlySpan<byte> header)
    {
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != OverflowMagic ||
            BinaryPrimitives.ReadInt32LittleEndian(header[4..]) != entry.Length)
            throw new InvalidDataException("Overflow object does not match its reference.");
    }

    // Read the full header, body and checksum together when the complete node fits
    // the bounded window. Verify the exact frame before exposing any payload.
    private void ReadWholeOverflow(Entry entry, Span<byte> window, CancellationToken token)
    {
        var node = window[..(entry.Length + NodeOverhead)];
        _file.ReadExactly(node, entry.Overflow, token);
        CheckOverflowHeader(entry, node);
        VerifyChecksum(node);
        Interlocked.Increment(ref _overflowReads);
    }

    // Large values stream into the recovery scratch space or directly into
    // the caller's own array. No extra record-sized temporary buffer is needed.
    private bool ReadOverflowChunks(Entry entry, Span<byte> destination, CancellationToken token, byte[]? candidate = null)
    {
        var matches = candidate?.Length == entry.Length;
        Span<byte> header = stackalloc byte[8];
        _file.ReadExactly(header, entry.Overflow, token);
        CheckOverflowHeader(entry, header);
        var checksum = new Crc32();
        checksum.Append(header);
        for (var pos = 0; pos < entry.Length;)
        {
            var chunk = destination[..Math.Min(destination.Length, entry.Length - pos)];
            _file.ReadExactly(chunk, entry.Overflow + 8 + pos, token);
            checksum.Append(chunk);
            if (matches) matches = chunk.SequenceEqual(candidate.AsSpan(pos, chunk.Length));
            pos += chunk.Length;
        }
        _file.ReadExactly(header[..4], entry.Overflow + 8 + entry.Length, token);
        if (checksum.GetCurrentHashAsUInt32() != BinaryPrimitives.ReadUInt32LittleEndian(header))
            throw new InvalidDataException("Tree overflow checksum mismatch.");
        Interlocked.Increment(ref _overflowReads);
        return matches;
    }
}
