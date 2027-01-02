// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Memory;

public sealed class ResidentStoreFactory : IResidentStoreFactory, IIndexRepositoryFactory
{
    public static ResidentStoreFactory Instance { get; } = new();

    public IIndexRepository<TRow> CreateIndexRepository<TRow>() where TRow : notnull
        => new MemoryIndexRepository<TRow>();

    public IResidentStore<TRecord> Create<TRecord>() where TRecord : class, IResidentRecord
        => new ResidentStore<TRecord>(new MemoryIndexRepository<TRecord>());
}

// A snapshot contains references to immutable rows. No code in this layer materializes
// application objects, publishes events or calls into a backing repository.
internal sealed class ResidentStore<TRecord>(IResidentRecordRows<TRecord> rows) : IResidentStore<TRecord>
    where TRecord : class, IResidentRecord
{
    private readonly object _gate = new();
    private readonly Dictionary<string, KeyGroup> _groups = new(StringComparer.Ordinal);
    private long _bytes;

    // The common generated key maps to a single row. Allocate a set only when two
    // or more physical records actually share a logical key.
    private readonly record struct KeyGroup(string? Single, HashSet<string>? Many)
    {
        public int Count => Many?.Count ?? (Single is null ? 0 : 1);

        public KeyGroup Add(string key)
        {
            if (Many is not null)
            {
                Many.Add(key);
                return this;
            }
            return Single is null ? new(key, null) : new(null, new(StringComparer.Ordinal) { Single, key });
        }

        public KeyGroup Remove(string key)
        {
            if (Many is null) return default;
            Many.Remove(key);
            return Many.Count == 1 ? new(Many.First(), null) : this;
        }
    }

    public (int Count, long Bytes) State { get { lock (_gate) return (rows.Count, _bytes); } }

    public TRecord? Find(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        lock (_gate) return rows.TryGetValue(key, out var record) ? record : null;
    }

    public bool Exists(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        lock (_gate) return rows.ContainsKey(key) || _groups.ContainsKey(key);
    }

    public TRecord? SelectFirst(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        lock (_gate)
        {
            if (rows.TryGetValue(key, out var exact)) return exact;
            return _groups.TryGetValue(key, out var keys) ? rows[keys.Single ?? keys.Many!.First()] : null;
        }
    }

    public TRecord[] Select(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        lock (_gate)
        {
            if (rows.TryGetValue(key, out var exact)) return [exact];
            if (!_groups.TryGetValue(key, out var keys)) return [];
            return keys.Single is { } only ? [rows[only]] : keys.Many!.Select(k => rows[k]).ToArray();
        }
    }

    public TRecord[] Capture()
    {
        lock (_gate) return rows.CaptureValues();
    }

    public int GroupCount(string logicalKey)
    {
        lock (_gate) return _groups.TryGetValue(logicalKey, out var keys) ? keys.Count : 0;
    }

    public void Seed(TRecord record)
    {
        lock (_gate)
        {
            if (rows.ContainsKey(record.Key))
                throw new InvalidDataException("A resident snapshot cannot repeat a physical key.");
            Put(record);
        }
    }

    public void Apply<TChange>(ReadOnlySpan<TChange> changes) where TChange : IResidentChange<TRecord>
    {
        lock (_gate)
        {
            foreach (var change in changes)
            {
                if (change.Record is { } record)
                {
                    Put(record);
                    continue;
                }
                var row = rows[change.Key];
                rows.Remove(row.Key);
                _bytes -= row.ByteLength;
                if (row.Group == row.Key) continue;
                var keys = _groups[row.Group].Remove(row.Key);
                if (keys.Count == 0) _groups.Remove(row.Group);
                else _groups[row.Group] = keys;
            }
        }
    }

    private void Put(TRecord row)
    {
        if (rows.TryGetValue(row.Key, out var previous)) _bytes -= previous.ByteLength;
        else if (row.Group != row.Key)
        {
            _groups[row.Group] = _groups.GetValueOrDefault(row.Group).Add(row.Key);
        }
        rows.Upsert(row.Key, row);
        _bytes += row.ByteLength;
    }

    public void Clear()
    {
        lock (_gate) { rows.Clear(); _groups.Clear(); _bytes = 0; }
    }
}
