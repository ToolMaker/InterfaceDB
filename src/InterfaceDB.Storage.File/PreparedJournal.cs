// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Files.Segments;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.Files;

// Internal creation policy for format qualification. No shipping provider
// implements it. An unqualified public capability claim cannot opt a store in.
internal interface IJournalPreparation
{
    int NewJournalExtentBytes(StorageLog log);
}

// A prepared journal still uses its engine's native frames and absolute offsets.
// Only the versioned file header and the exact suffix after the last complete
// frame change. No machine, drive or flush method is persisted in the format.
internal sealed class PreparedJournal
{
    private const int Format = 0x49520000;
    private const int Page = 4096;
    private const int Chunk = 64 * 1024;
    private readonly ulong _identity;
    private readonly int _extentBytes;
    private long _reservedThrough;

    private PreparedJournal(ulong identity, int bytes) => (_identity, _extentBytes) = (identity, bytes);

    internal static PreparedJournal? ForNew(IDurableFileSystem files, StorageLog log)
    {
        if (files is not IJournalPreparation policy) return null;
        int extent = policy.NewJournalExtentBytes(log);
        if (extent == 0) return null;
        if (extent is < Chunk or > 16 * 1024 * 1024 || !BitOperations.IsPow2(extent))
            throw new ArgumentOutOfRangeException(nameof(extent));
        return new(BinaryPrimitives.ReadUInt64LittleEndian(Guid.NewGuid().ToByteArray()), extent);
    }

    // Called after the engine seals its 64 byte header. Each participating
    // format reserves [48,60). Keep its own checksum intact for validation.
    internal byte[] Stamp(byte[] header)
    {
        if (header.Length != 64 || header.AsSpan(48, 12).ContainsAnyExcept((byte)0))
            throw new InvalidDataException("The journal header has no reserved version space.");
        int native = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
        if (native is < 1 or > 255) throw new InvalidDataException("Unsupported journal version.");
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8),
            Format | (BitOperations.Log2((uint)_extentBytes) << 8) | native);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(48), _identity);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(56), HeaderChecksum(header));
        _reservedThrough = 0;
        return header;
    }

    private static uint HeaderChecksum(ReadOnlySpan<byte> header) =>
        Crc32C.Complete(Crc32C.Append(Crc32C.Append(Crc32C.InitialState, header[..56]), header[60..]));

    // Restore the native header in the reader's scratch buffer. Its original
    // signature, layout, sequence and checksum checks still have to succeed.
    internal static PreparedJournal? Decode(Span<byte> header)
    {
        int version = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        if ((version & 0xffff0000) != Format) return null;
        int exponent = (version >> 8) & 255;
        if (header.Length != 64 || exponent is < 16 or > 24 ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[56..]) != HeaderChecksum(header))
            throw new InvalidDataException("Invalid prepared journal header.");
        var layout = new PreparedJournal(BinaryPrimitives.ReadUInt64LittleEndian(header[48..]), 1 << exponent);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], version & 255);
        header[48..60].Clear();
        return layout;
    }

    // Each native frame starts with an ASCII magic. All bytes in a free page
    // have their high bit set, so variable-length records need no padding or
    // extra writes. Check this only at a validated frame boundary.
    internal static bool IsFreePrefix(byte first) => first >= 0x80;

    // Compare the entire suffix, including a partly overwritten page. The
    // final full page checks its position even if the first is short.
    internal void ValidateTail(SafeFileHandle file, long start, long length, CancellationToken token = default)
    {
        if (length - start < Page || length % Page != 0)
            throw new InvalidDataException("Incomplete prepared journal tail.");
        byte[] buffer = ArrayPool<byte>.Shared.Rent(2 * Chunk);
        try
        {
            while (start < length)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(Chunk, length - start);
                var expected = buffer.AsSpan(0, count);
                var actual = buffer.AsSpan(Chunk, count);
                Mark(expected, start);
                int read = 0;
                while (read < count)
                {
                    int n = RandomAccess.Read(file, actual[read..], start + read);
                    if (n == 0) throw new InvalidDataException("Truncated prepared journal tail.");
                    read += n;
                }
                if (!expected.SequenceEqual(actual)) throw new InvalidDataException("Damaged prepared journal tail.");
                start += count;
            }
            // Recovery can observe a process which stopped between writing the
            // last marker and synchronizing the reservation. Reconfirm the
            // region once through the writable handle before its first use.
            _reservedThrough = 0;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    // Called under the native append gate before submitting any member of a
    // commit group. Grow in bounded chunks and fully synchronize the extension.
    // Ordinary commits still use the engine's full file barrier.
    internal void EnsureSpace(SafeFileHandle file, IDurableFileSystem files, long offset, long bytes)
    {
        long end = checked(offset + bytes);
        long needed = checked(end + Page);
        if (needed <= _reservedThrough) return;
        long original = RandomAccess.GetLength(file);
        if (original < offset) throw new InvalidDataException("Journal shortened before append.");
        if (bytes >= _extentBytes && end >= original)
        {
            // Oversized writes can consume the entire suffix and grow the
            // file directly. They already require a full file synchronization.
            _reservedThrough = 0;
            return;
        }
        long target = Math.Max(original, checked(needed + _extentBytes - 1) & -(long)_extentBytes);
        var buffer = ArrayPool<byte>.Shared.Rent(Chunk);
        try
        {
            for (long cursor = original; cursor < target;)
            {
                // Completed chunks always end on a page boundary, including
                // the first growth after a packed backup or an oversized write.
                var block = buffer.AsSpan(0, (int)Math.Min(Chunk - cursor % Page, target - cursor));
                Mark(block, cursor);
                RandomAccess.Write(file, block, cursor);
                cursor += block.Length;
            }
            files.FlushFile(file);
            _reservedThrough = target;
        }
        catch (Exception failure)
        {
            // Only bytes beyond the original physical EOF were touched.
            _reservedThrough = 0;
            try
            {
                RandomAccess.SetLength(file, original);
                files.FlushFile(file);
            }
            catch (Exception cleanup)
            {
                throw new IOException("Region preparation and repair failed. Reopen and verify the store.",
                    new AggregateException(failure, cleanup));
            }
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    // A reproducible full-page seal. Rebuilding any subrange yields identical
    // bytes regardless of the buffer size, processor endianness or mount.
    private void Mark(Span<byte> target, long offset)
    {
        target.Fill(0xfe);
        Span<byte> tag = stackalloc byte[24];
        "IDBF"u8.CopyTo(tag);
        BinaryPrimitives.WriteUInt64LittleEndian(tag[4..], _identity);
        for (long page = offset & -Page; page < offset + target.Length; page += Page)
        {
            BinaryPrimitives.WriteInt64LittleEndian(tag[12..], page);
            BinaryPrimitives.WriteUInt32LittleEndian(tag[20..], Crc32C.Compute(tag[..20]));
            int index = (int)(page - offset);
            for (int i = 0; i < tag.Length; i++)
            {
                if ((uint)index < (uint)target.Length) target[index] = (byte)(0x80 | (tag[i] >> 4));
                index++;
                if ((uint)index < (uint)target.Length) target[index] = (byte)(0x80 | (tag[i] & 15));
                index++;
            }
        }
    }
}
