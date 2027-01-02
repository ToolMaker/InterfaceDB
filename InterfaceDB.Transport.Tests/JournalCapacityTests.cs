// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Transactions;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

[TestClass]
public sealed class JournalCapacityTests
{
    [TestMethod]
    [DataRow(800)]
    [DataRow(80_000)]
    public async Task PartitionLimitsOnlyRecountAfterAnUncertainCommit(int unrelated)
    {
        var journal = new CountingJournal(unrelated);
        await using var store = await JournaledEncodedEnvelopeStore<EncodedRecord, long>.OpenAsync(
            journal, "memory", false, maximumEnumerationKeys: 100_000, maximumPartitionKeys: 2);
        IEncodedEnvelopeStore alice = new ScopedEncodedStore(store, DataAccessScope.Partitioned("test", "alice"));
        IEncodedEnvelopeStore bob = new ScopedEncodedStore(store, DataAccessScope.Partitioned("test", "bob"));
        Assert.AreEqual(1, journal.Snapshots);
        await alice.PutAsync("a", [1]);
        await alice.PutAsync("a", [2]);
        await alice.PutAsync("b", [1]);
        await bob.PutAsync("a", [1]);
        await Assert.ThrowsExactlyAsync<EncodedStoreRequestRejectedException>(async () => await alice.PutAsync("c", [1]));
        await alice.DeleteAsync("b");
        await alice.DeleteAsync("absent");
        await alice.ApplyBatchAsync([new("a", null), new("c", [1])]);
        Assert.AreEqual(1, journal.Snapshots);

        journal.LoseAcknowledgement = true;
        await Assert.ThrowsExactlyAsync<IOException>(async () => await alice.PutAsync("d", [2]));
        await Assert.ThrowsExactlyAsync<EncodedStoreRequestRejectedException>(async () => await alice.PutAsync("e", [3]));
        await bob.PutAsync("e", [3]);
        Assert.AreEqual(2, journal.Snapshots);
    }

    private sealed class CountingJournal(int size) : IDurableWindowedJournal<EncodedRecord, long>,
        IStorageSessionFactory<bool, IDurableWindowedJournal<EncodedRecord, long>>
    {
        private readonly Dictionary<string, byte[]> _data = Enumerable.Range(0, size)
            .ToDictionary(n => "other-" + n, _ => Array.Empty<byte>(), StringComparer.Ordinal);
        public int Snapshots { get; private set; }
        public bool LoseAcknowledgement { get; set; }
        public int Count => _data.Count;
        public IReadOnlyList<string> GetKeysSnapshot() { Snapshots++; return _data.Keys.ToArray(); }
        public ValueTask<IDurableWindowedJournal<EncodedRecord, long>> OpenAsync(
            string directory, bool options, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IDurableWindowedJournal<EncodedRecord, long>>(this);
        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_data.GetValueOrDefault(key));
        public ValueTask<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_data.ContainsKey(key));
        public ValueTask<IAtomicRecordBatch> BeginBatchAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IAtomicRecordBatch>(new Batch(this));
        public ValueTask<long> CheckpointAsync(CancellationToken cancellationToken = default) => throw new AssertFailedException();
        public bool FitsReadWindow(ReadOnlySpan<string> keys, int byteBudget, CancellationToken token) => throw new AssertFailedException();
        public (string Key, byte[] Payload) Unpack(EncodedRecord item) => throw new AssertFailedException();
        public ValueTask<IReadOnlyList<EncodedRecord>> ReadManyAsync(
            IReadOnlyList<string> keys, CancellationToken cancellationToken = default) => throw new AssertFailedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class Batch(CountingJournal owner) : IAtomicRecordBatch
        {
            private readonly Dictionary<string, byte[]?> _changes = new(StringComparer.Ordinal);
            public ValueTask SaveAsync(string key, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
            {
                _changes[key] = payload.ToArray();
                return ValueTask.CompletedTask;
            }

            public ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
            {
                _changes[key] = null;
                return ValueTask.FromResult(owner._data.ContainsKey(key));
            }

            public ValueTask CommitAsync(CancellationToken cancellationToken = default)
            {
                foreach (var (key, value) in _changes)
                    if (value == null) owner._data.Remove(key);
                    else owner._data[key] = value;
                if (owner.LoseAcknowledgement)
                {
                    owner.LoseAcknowledgement = false;
                    throw new IOException("The write committed, but its acknowledgement was lost.");
                }
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
