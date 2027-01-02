// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;

namespace InterfaceDB.Networking.Tcp.Accounts;

/// <summary>
/// Fixed depth directory for at most 100,000 accounts. Each encrypted parent
/// selects one version of each child. Updating an account touches two directory
/// pages and the root, regardless of the number of unrelated accounts.
/// </summary>
internal sealed class AccountDirectory
{
    internal const int MaximumAccounts = 100_000;
    internal const int Width = 64;
    internal const int Depth = 3;
    private const int LinkBytes = 17;
    private static ReadOnlySpan<byte> Marker => "IDBA2"u8;
    private const int Header = 9;
    private readonly List<Link>[] _levels = [[], [], []];

    internal readonly record struct Link(Guid Version, bool Alternate)
    {
        internal string Key(int level, int position) =>
            // The v1 root already required 15 bytes. All 100,000 slots,
            // directory levels and both banks fit that same key budget.
            FormattableString.Invariant($"idb-a2-{level}-{position:D5}{(Alternate ? 1 : 0)}");
    }

    internal int Count => _levels[0].Count;
    internal static bool IsDirectory(ReadOnlySpan<byte> plain) => plain.StartsWith(Marker);
    internal int Size(int level) => _levels[level].Count;
    internal Link At(int level, int index) => _levels[level][index];

    // Atomic stores replace in place. A store with only durable puts alternates
    // between two slots, preserving all children selected by the previous root.
    internal Link Advance(int level, int index, bool atomic)
    {
        var entries = _levels[level];
        // An in-place preparation keeps the published bank. This lets a
        // fallback select the other bank before any I/O if a frame is too large.
        var alternate = index < entries.Count && (atomic ? entries[index].Alternate : !entries[index].Alternate);
        var value = new Link(Guid.NewGuid(), alternate);
        if (index == entries.Count) entries.Add(value);
        else entries[index] = value;
        return value;
    }

    internal byte[] Encode(int level, int page)
    {
        bool root = level == Depth;
        int start = page * Width;
        var children = _levels[level - 1];
        int count = Math.Min(Width, children.Count - start);
        int offset = root ? Header : 0;
        var data = new byte[offset + count * LinkBytes];
        if (root)
        {
            Marker.CopyTo(data);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(Marker.Length), Count);
        }
        for (int i = 0; i < count; i++, offset += LinkBytes)
        {
            var entry = children[start + i];
            entry.Version.TryWriteBytes(data.AsSpan(offset, 16));
            data[offset + 16] = entry.Alternate ? (byte)1 : (byte)0;
        }
        return data;
    }

    // Children are appended in physical position order during a single O(A)
    // open. Reject a missing link or a different number of children before use.
    internal int Decode(int level, int page, ReadOnlySpan<byte> data, int accounts)
    {
        if (level == Depth)
        {
            if (data.Length < Header || !IsDirectory(data)) throw Damaged();
            accounts = BinaryPrimitives.ReadInt32LittleEndian(data[Marker.Length..]);
            if (accounts is < 1 or > MaximumAccounts) throw Damaged();
            data = data[Header..];
        }
        int entries = accounts;
        for (int i = 1; i < level; i++) entries = (entries + Width - 1) / Width;
        var children = _levels[level - 1];
        int count = Math.Min(Width, entries - page * Width);
        if (children.Count != page * Width || count <= 0 || data.Length != count * LinkBytes)
            throw Damaged();
        for (int i = 0; i < count; i++, data = data[LinkBytes..])
        {
            var version = new Guid(data[..16]);
            if (version == Guid.Empty || data[16] > 1) throw Damaged();
            children.Add(new(version, data[16] != 0));
        }
        return accounts;
    }

    private static InvalidDataException Damaged() => new("Invalid encrypted account directory.");
}
