// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.InteropServices;
using InterfaceDB.Engine.Storage.Records;

namespace InterfaceDB.Engine.Storage.Titan;

public sealed partial class BlockStore : IJournalSnapshotSource<BlockRecord>
{
    // All directory operations use _sync. A view costs one reference until a
    // record it can see is replaced. Unchanged keys use the live directory.
    private Generation? _currentGeneration;
    private readonly HashSet<Generation> _olderGenerations = [];

    private sealed class Generation(long sequence)
    {
        internal long Sequence => sequence;
        internal int Readers;
        internal Dictionary<string, Location>? Replaced;
    }

    IJournalReadSnapshot<BlockRecord> IJournalSnapshotSource<BlockRecord>.OpenReadSnapshot()
    {
        lock (_sync)
        {
            ThrowIfUnavailable();
            var generation = _currentGeneration ??= new(_sequence);
            generation.Readers++;
            return new ReadSnapshot(this, generation);
        }
    }

    // Called under _sync after the durable barrier. Until then, every new
    // snapshot joins the same generation without probing a second directory.
    private void RetireGeneration()
    {
        if (_currentGeneration is { Readers: > 0 } occupied) _olderGenerations.Add(occupied);
        _currentGeneration = null;
    }

    private void PublishLocation(string key, Location? next)
    {
        if (next is { } location)
        {
            // The reference stays inside this critical section. RememberPrevious
            // only touches earlier readers' dictionaries, never the live index.
            ref var head = ref CollectionsMarshal.GetValueRefOrAddDefault(_index, key, out var exists);
            if (exists) RememberPrevious(key, head);
            head = location;
        }
        else if (_index.Remove(key, out var old)) RememberPrevious(key, old);
    }

    private void RememberPrevious(string key, Location old)
    {
        if (_olderGenerations.Count == 0) return;
        foreach (var generation in _olderGenerations)
            if (old.Sequence <= generation.Sequence)
                (generation.Replaced ??= new(StringComparer.Ordinal)).Add(key, old);
    }

    // Every new location carries the sequence of its durable group. A later
    // insert cannot appear in an earlier generation, even after delete/reuse.
    private bool Locate(string key, ReadSnapshot? snapshot, out Location location)
    {
        if (snapshot is null) return _index.TryGetValue(key, out location);
        var generation = snapshot.Current;
        if (_index.TryGetValue(key, out location) && location.Sequence <= generation.Sequence) return true;
        return generation.Replaced is { } replaced && replaced.TryGetValue(key, out location);
    }

    private sealed class ReadSnapshot(BlockStore store, Generation generation) :
        IJournalReadSnapshot<BlockRecord>, IOrderedJournalWindow<BlockRecord>, IResidentJournalReader
    {
        private Generation? _generation = generation;
        internal Generation Current => _generation ?? throw new ObjectDisposedException(nameof(ReadSnapshot));

        public void ThrowIfUnavailable()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _generation) is null, this);
            store.ThrowIfUnavailable();
        }

        public IReadOnlyList<string> GetKeysSnapshot()
        {
            lock (store._sync)
            {
                store.ThrowIfUnavailable();
                var view = Current;
                if (view.Sequence == store._sequence) return store._index.Keys.ToArray();
                var keys = new List<string>();
                foreach (var (key, location) in store._index)
                    if (location.Sequence <= view.Sequence) keys.Add(key);
                if (view.Replaced is { } changed) keys.AddRange(changed.Keys);
                return keys;
            }
        }

        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default)
            => store.GetAsync(key, this, cancellationToken);

        public ValueTask<byte[]?> ReadVerifiedAsync(string key, byte[] candidate, CancellationToken token)
            => store.GetAsync(key, this, token, candidate);

        public int MaximumResidentBytes => store.MaximumResidentBytes;

        public ValueTask<(byte[]? Bytes, object? Proof)> ReadResidentAsync(
            string key, byte[] candidate, object? proof, CancellationToken token)
            => store.ReadResidentAsync(key, candidate, proof, this, token);

        public ValueTask<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken = default)
            => store.ContainsKeyAsync(key, this, cancellationToken);

        public ValueTask<IReadOnlyList<BlockRecord>> ReadManyAsync(
            IReadOnlyList<string> keys, CancellationToken cancellationToken = default)
            => store.ReadManyAsync(keys, this, cancellationToken);

        public bool FitsReadWindow(ReadOnlySpan<string> keys, int byteBudget, CancellationToken token)
            => store.FitsReadWindow(keys, byteBudget, this, token);

        public ValueTask<IReadOnlyList<BlockRecord>?> TryReadCompleteWindowAsync(
            ReadOnlyMemory<string> keys, int byteBudget, CancellationToken cancellationToken)
            => store.ReadCompleteWindowAsync(keys, byteBudget, this, cancellationToken);

        public void Dispose()
        {
            lock (store._sync)
            {
                if (_generation is not { } view) return;
                Volatile.Write(ref _generation, null);
                if (--view.Readers == 0 && view != store._currentGeneration)
                    store._olderGenerations.Remove(view);
            }
        }
    }
}
