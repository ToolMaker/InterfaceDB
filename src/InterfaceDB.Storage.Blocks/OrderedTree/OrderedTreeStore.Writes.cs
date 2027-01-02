// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using InterfaceDB.Engine.Storage.Records;
using static InterfaceDB.Engine.Storage.Records.Mutation;
using static InterfaceDB.Engine.Storage.Records.StoreFile;

namespace InterfaceDB.Engine.Storage.Orion;

internal sealed partial class OrderedTreeStore
{
    // Changes and children are both in ordinal order. Rewrite each touched leaf
    // once even when an explicit batch contains hundreds of keys in that leaf.
    private List<Node> Rewrite(Node? node, ReadOnlySpan<Mutation> changes, Frame frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (node?.Children is not { } children)
            return MergeLeaf(node, changes, frame, token);

        var output = new List<Node>(children.Length);
        for (var i = 0; i < children.Length; i++)
        {
            var child = children[i];
            var take = 0;
            if (i == children.Length - 1) take = changes.Length;
            else while (take < changes.Length && string.CompareOrdinal(changes[take].Key, child.High) <= 0) take++;
            if (take == 0) output.Add(child);
            else
            {
                output.AddRange(Rewrite(child, changes[..take], frame, token));
                changes = changes[take..];
            }
        }
        return PackBranches(output, frame);
    }

    private static int ExpandedBytes(Entry entry)
        => 6 + Utf8.GetByteCount(entry.Key) + (entry.Overflow == 0 ? entry.Length : 8);

    private List<Node> MergeLeaf(Node? node, ReadOnlySpan<Mutation> changes, Frame frame, CancellationToken token)
    {
        var current = node is null ? [] : LoadLeaf(node, token);
        var append = node is null || string.CompareOrdinal(changes[0].Key, node.High) > 0;
        var merged = new List<Entry>(current.Length + changes.Length);
        var expanded = 0;
        var old = 0;
        var change = 0;
        while (old < current.Length || change < changes.Length)
        {
            token.ThrowIfCancellationRequested();
            Entry entry;
            if (change == changes.Length || old < current.Length &&
                string.CompareOrdinal(current[old].Key, changes[change].Key) < 0)
                entry = current[old++];
            else
            {
                var edit = changes[change++];
                if (old < current.Length && current[old].Key == edit.Key) old++;
                if (edit.Payload is not { } value) continue;
                entry = value.Length <= _options.InlineBytes
                    ? new(edit.Key, value, 0, value.Length)
                    : new(edit.Key, default, frame.AppendOverflow(value), value.Length);
            }
            merged.Add(entry);
            expanded = checked(expanded + ExpandedBytes(entry));
        }

        var output = new List<Node>();
        var entries = CollectionsMarshal.AsSpan(merged);
        const int overhead = NodeOverhead + 2;
        var capacity = _options.LeafBytes - overhead;
        while (!entries.IsEmpty)
        {
            // A split in the middle of the key space needs room on both sides.
            // Greedy packing there creates a trail of nearly empty right leaves.
            // Sequential appends instead fill their left leaves completely.
            var target = capacity;
            if (!append && expanded > capacity)
            {
                var parts = (expanded + capacity - 1) / capacity;
                target = (expanded + parts - 1) / parts;
            }
            var take = 0;
            var used = 0;
            while (take < entries.Length)
            {
                var next = used + ExpandedBytes(entries[take]);
                if (take > 0 && (next > capacity || (used >= target && expanded > capacity))) break;
                used = next;
                take++;
            }
            // Reuse a full rightmost leaf if the next key cannot fit at all.
            if (append && node is not null && output.Count == 0 && take == current.Length)
                output.Add(node);
            else
                output.Add(frame.AppendLeaf(entries[..take], used + overhead));
            expanded -= used;
            entries = entries[take..];
        }
        return output;
    }

    private static List<Node> PackBranches(List<Node> children, Frame frame)
    {
        // Distribute splits over siblings. Empty subtrees disappear. A one-child
        // interior node preserves equal depth until a later root collapse.
        var count = (children.Count + Fanout - 1) / Fanout;
        var result = new List<Node>(count);
        var start = 0;
        for (var i = 0; i < count; i++)
        {
            var end = (int)((long)(i + 1) * children.Count / count);
            var nodes = CollectionsMarshal.AsSpan(children).Slice(start, end - start).ToArray();
            var address = frame.AppendBranch(nodes);
            result.Add(Branch(address, nodes));
            start = end;
        }
        return result;
    }

    private static Node Branch(Address address, Node[] nodes)
    {
        var height = nodes[0].Height + 1;
        if (height > MaxDepth) throw new InvalidDataException("Excessive ordered tree height.");
        var records = 0;
        var maximum = 0;
        foreach (var node in nodes)
        {
            if (node.Height != height - 1) throw new InvalidDataException("Unbalanced ordered tree.");
            records = checked(records + node.Count);
            maximum = Math.Max(maximum, node.Maximum);
        }
        return new(address, nodes[^1].High, records, maximum, height, nodes);
    }

    // All offsets are absolute. Older leaves and overflow objects remain valid
    // for readers holding previous roots. No in-place patch ever touches disk.
    private sealed class Frame(long origin, int limit, int initial) : IDisposable
    {
        private readonly MemoryStream _buffer = new(initial);
        private int _used = Header;

        private Span<byte> Reserve(int length)
        {
            if (length > limit - _used)
                throw new StorageAdmissionException("Copy-on-write commit exceeds MaximumCommitBytes.");
            var start = _used;
            _used += length;
            _buffer.SetLength(_used);
            return _buffer.GetBuffer().AsSpan(start, length);
        }

        private Span<byte> BeginNode(int length, uint kind, int count, out Address address)
        {
            address = new(checked(origin + _used), length);
            var bytes = Reserve(length);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, kind);
            BinaryPrimitives.WriteInt32LittleEndian(bytes[4..], count);
            return bytes;
        }

        internal long AppendOverflow(byte[] value)
        {
            var bytes = BeginNode(NodeOverhead + value.Length, OverflowMagic, value.Length, out var address);
            value.AsSpan().CopyTo(bytes[8..]);
            Seal(bytes);
            return address.Offset;
        }

        internal Address AppendBranch(Node[] children)
        {
            var bytes = BeginNode(NodeOverhead + 12 * children.Length, BranchMagic, children.Length, out var address);
            for (var i = 0; i < children.Length; i++)
            {
                var child = children[i].Address;
                BinaryPrimitives.WriteInt64LittleEndian(bytes[(8 + i * 12)..], child.Offset);
                BinaryPrimitives.WriteInt32LittleEndian(bytes[(16 + i * 12)..], child.Bytes);
            }
            Seal(bytes);
            return address;
        }

        internal Node AppendLeaf(ReadOnlySpan<Entry> records, int unpackedBytes)
        {
            // A prefix shared by the first and last ordinal keys is common to
            // the whole leaf. Never split a UTF-16 surrogate pair at its boundary.
            var first = records[0].Key.AsSpan();
            var prefix = records.Length == 1 ? 0 : first.CommonPrefixLength(records[^1].Key.AsSpan());
            if (prefix > 0 && char.IsHighSurrogate(first[prefix - 1])) prefix--;
            var shared = Utf8.GetByteCount(first[..prefix]);
            var bytes = BeginNode(unpackedBytes - (records.Length - 1) * shared, LeafMagic, records.Length, out var address);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes[8..], checked((ushort)shared));
            var pos = 10 + Utf8.GetBytes(first[..prefix], bytes[10..]);
            var maximum = 0;
            foreach (var record in records)
            {
                var suffix = Utf8.GetBytes(record.Key.AsSpan(prefix), bytes[(pos + 6)..]);
                BinaryPrimitives.WriteUInt16LittleEndian(bytes[pos..], checked((ushort)suffix));
                BinaryPrimitives.WriteInt32LittleEndian(bytes[(pos + 2)..], record.Overflow == 0 ? record.Length : -record.Length);
                pos += 6 + suffix;
                if (record.Overflow == 0)
                {
                    record.Value.Span.CopyTo(bytes[pos..]);
                    pos += record.Length;
                }
                else
                {
                    BinaryPrimitives.WriteInt64LittleEndian(bytes[pos..], record.Overflow);
                    pos += 8;
                }
                maximum = Math.Max(maximum, record.Length);
            }
            if (pos != bytes.Length - 4) throw new InvalidDataException("Tree leaf encoded to an unexpected length.");
            Seal(bytes);
            return new(address, records[^1].Key, records.Length, maximum, 1, null);
        }

        internal ReadOnlySpan<byte> Complete(long sequence, Node? root)
        {
            var end = Reserve(Trailer);
            var bytes = _buffer.GetBuffer().AsSpan(0, _used);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, FrameMagic);
            BinaryPrimitives.WriteInt32LittleEndian(bytes[4..], _used);
            BinaryPrimitives.WriteInt64LittleEndian(bytes[8..], sequence);
            Seal(bytes[..Header]);
            BinaryPrimitives.WriteUInt32LittleEndian(end, CommitMagic);
            BinaryPrimitives.WriteInt64LittleEndian(end[4..], root?.Address.Offset ?? 0);
            BinaryPrimitives.WriteInt32LittleEndian(end[12..], root?.Address.Bytes ?? 0);
            BinaryPrimitives.WriteInt32LittleEndian(end[16..], root?.Count ?? 0);
            BinaryPrimitives.WriteInt64LittleEndian(end[20..], sequence);
            Seal(bytes);
            return bytes;
        }

        public void Dispose() => _buffer.Dispose();
    }
}
