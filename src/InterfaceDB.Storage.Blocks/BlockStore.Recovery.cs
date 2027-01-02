// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using static InterfaceDB.Engine.Storage.Records.Mutation;
using static InterfaceDB.Engine.Storage.Records.StoreFile;

namespace InterfaceDB.Engine.Storage.Titan;

public sealed partial class BlockStore
{
    private void Recover(CancellationToken token)
    {
        var header = new byte[FileHeaderBytes];
        _file.ReadExactly(header, 0, token);
        _file.DecodeLayout(header);
        VerifyChecksum(header);
        int version = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
        if (!header.AsSpan(0, 8).SequenceEqual("IDBBLK01"u8)
            || version is not (1 or AlignedVersion)
            || BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12)) != _options.BlockSize)
            throw new InvalidDataException("Unsupported block format or configured block size does not match this store.");
        _end = version == AlignedVersion ? _file.CheckAlignedHeader(token) : FileHeaderBytes;
        var fileLength = _file.Length;
        var page = new byte[_options.BlockSize];
        byte[] scratch = [];
        while (_end < fileLength)
        {
            token.ThrowIfCancellationRequested();
            if (fileLength - _end < page.Length) break;
            _file.ReadExactly(page, _end, token);
            if (_file.IsFree(page[0])) break;
            _recoveryPages++;
            var next = checked(_sequence + 1);
            ValidatePage(page, next, 0);
            var pages = BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan(16));
            var bodyLength = BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan(24));
            var groupBytes = checked((long)pages * page.Length);
            if (fileLength - _end < groupBytes) break;
            if (scratch.Length < bodyLength) scratch = new byte[bodyLength];
            var body = scratch.AsSpan(0, bodyLength);
            for (var i = 0; i < pages; i++)
            {
                if (i != 0)
                {
                    _file.ReadExactly(page, _end + (long)i * page.Length, token);
                    _recoveryPages++;
                    ValidatePage(page, next, i);
                    if (BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan(16)) != pages
                        || BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan(24)) != bodyLength)
                        throw new InvalidDataException("Block group pages disagree.");
                }
                var used = Math.Min(PageCapacity, body.Length - i * PageCapacity);
                page.AsSpan(PageHeaderBytes, used).CopyTo(body[(i * PageCapacity)..]);
            }
            Replay(body, next);
            _sequence = next;
            _end += groupBytes;
        }
        if (_end != fileLength)
        {
            // Only a structurally incomplete final group is recoverable. Complete bad
            // checksums and malformed records fail closed instead of silently losing data.
            _tailRemoved = _file.FinishTail(_end, fileLength, token);
        }
    }

    private void Replay(ReadOnlySpan<byte> body, long sequence)
    {
        var count = BinaryPrimitives.ReadInt32LittleEndian(body);
        if (count < 1 || count > _options.MaximumBatchRecords)
            throw new InvalidDataException("Block mutation count exceeds the configured limit.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var position = 4;
        for (var i = 0; i < count; i++)
        {
            if (body.Length - position < 8) throw new InvalidDataException("Truncated record header.");
            var keyLength = BinaryPrimitives.ReadInt32LittleEndian(body[position..]);
            var length = BinaryPrimitives.ReadInt32LittleEndian(body[(position + 4)..]);
            position += 8;
            if (keyLength < 1 || keyLength > _options.MaximumKeyBytes || length < -1
                || length > _options.MaximumRecordBytes || (long)keyLength + Math.Max(0, length) > body.Length - position)
                throw new InvalidDataException("Invalid stored record length.");
            string key;
            try { key = Utf8.GetString(body.Slice(position, keyLength)); }
            catch (System.Text.DecoderFallbackException error) { throw new InvalidDataException("Invalid stored UTF-8 key.", error); }
            if (string.IsNullOrWhiteSpace(key) || !keys.Add(key)) throw new InvalidDataException("Invalid or repeated record key.");
            position += keyLength;
            if (length == -1) _index.Remove(key);
            else
            {
                _index[key] = new(_end, sequence, position, length);
                position += length;
            }
        }
        if (position != body.Length || _index.Count > _options.MaximumRecords)
            throw new InvalidDataException("Unexpected group data or record limit exceeded.");
    }
}
