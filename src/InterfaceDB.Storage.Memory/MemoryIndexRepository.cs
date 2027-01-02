// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics.CodeAnalysis;

namespace InterfaceDB.Engine.Storage.Memory;

// Extra operations needed only by the ordinary record store.
internal interface IResidentRecordRows<TRow> : IIndexRepository<TRow> where TRow : notnull
{
    TRow this[string key] { get; }
    bool ContainsKey(string key);
    TRow[] CaptureValues();
}

// Both the ordinary Memory repository and secondary indexes use this physical-key table.
// Each owner supplies the synchronization for its complete mutation (including its groups
// or property postings). The table never acquires a second lock or duplicates its rows.
internal sealed class MemoryIndexRepository<TRow> : IResidentRecordRows<TRow> where TRow : notnull
{
    private readonly Dictionary<string, TRow> _rows = new(StringComparer.Ordinal);

    // Physical record reads by the resident store, including its grouped lookups.
    public TRow this[string key] => _rows[key];
    public bool ContainsKey(string key) => _rows.ContainsKey(key);
    public TRow[] CaptureValues() => _rows.Values.ToArray();

    public int Count => _rows.Count;
    public IEnumerable<string> Keys => _rows.Keys;
    public IEnumerable<KeyValuePair<string, TRow>> Rows => _rows;

    public bool TryGetValue(string physicalKey, [MaybeNullWhen(false)] out TRow row)
        => _rows.TryGetValue(physicalKey, out row);

    public void Upsert(string physicalKey, TRow row) => _rows[physicalKey] = row;
    public bool Remove(string physicalKey) => _rows.Remove(physicalKey);
    public void Clear() => _rows.Clear();

    public void CopyTo(Span<KeyValuePair<string, TRow>> destination)
    {
        if (destination.Length < _rows.Count) throw new ArgumentException("Insufficient space for index rows.", nameof(destination));
        int i = 0;
        foreach (var pair in _rows) destination[i++] = pair;
    }

    public void Dispose() => Clear();
}
