// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Transactions;
using InterfaceDB.Networking.Tcp;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

[TestClass]
public sealed class JournalReadWindowTests
{
    private static readonly string[] Keys = Enumerable.Range(0, 24).Select(i => $"key-{i:D2}").ToArray();

    private sealed class Factory(IDurableWindowedJournal<EncodedRecord, long> session)
        : IStorageSessionFactory<bool, IDurableWindowedJournal<EncodedRecord, long>>
    {
        public ValueTask<IDurableWindowedJournal<EncodedRecord, long>> OpenAsync(
            string directory, bool options, CancellationToken cancellationToken = default) => ValueTask.FromResult(session);
    }

    // Deliberately knows only the original physical-order journal contract.
    private class PhysicalJournal : IDurableWindowedJournal<EncodedRecord, long>
    {
        public int BatchCalls { get; private set; }
        public int Count => Keys.Length;
        public IReadOnlyList<string> GetKeysSnapshot() => Keys;
        public bool FitsReadWindow(ReadOnlySpan<string> keys, int byteBudget, CancellationToken token) => true;
        public (string Key, byte[] Payload) Unpack(EncodedRecord item) => (item.Key, item.Payload);

        public ValueTask<IReadOnlyList<EncodedRecord>> ReadManyAsync(
            IReadOnlyList<string> keys, CancellationToken cancellationToken = default)
        {
            BatchCalls++;
            return ValueTask.FromResult<IReadOnlyList<EncodedRecord>>(keys.Reverse()
                .Where(k => Keys.Contains(k)).Select(Row).ToArray());
        }

        protected static EncodedRecord Row(string key) => new(key, Encoding.UTF8.GetBytes(key));
        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default) =>
            throw new AssertFailedException("Unexpected point fallback.");
        public ValueTask<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public ValueTask<IAtomicRecordBatch> BeginBatchAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public ValueTask<long> CheckpointAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class OrderedJournal(string response) : PhysicalJournal, IOrderedJournalWindow<EncodedRecord>
    {
        public int OrderedCalls { get; private set; }
        public ValueTask<IReadOnlyList<EncodedRecord>?> TryReadCompleteWindowAsync(
            ReadOnlyMemory<string> keys, int byteBudget, CancellationToken cancellationToken)
        {
            OrderedCalls++;
            var result = keys.ToArray().Select(Row).ToArray();
            switch (response)
            {
                case "decline": return ValueTask.FromResult<IReadOnlyList<EncodedRecord>?>(null);
                case "missing": result = result[..^1]; break;
                case "order": Array.Reverse(result); break;
                case "item": result[^1] = null!; break;
                case "null": result[^1] = new(result[^1].Key, null!); break;
                case "io": throw new IOException("Read failed.");
                default: throw new AssertFailedException();
            }
            return ValueTask.FromResult<IReadOnlyList<EncodedRecord>?>(result);
        }
    }

    private static ValueTask<JournaledEncodedEnvelopeStore<EncodedRecord, long>> Open(PhysicalJournal provider)
        => JournaledEncodedEnvelopeStore<EncodedRecord, long>.OpenAsync(new Factory(provider), "memory", false);

    [TestMethod, DoNotParallelize]
    public async Task JournalGateStillReportsCoordinatedReadsWithoutAPinnedView()
    {
        await using var store = await Open(new PhysicalJournal());
        Assert.IsNull(store.TryOpenCommittedRead());
        using var trace = new NativeAccountTransportTests.PhaseListener();
        await store.EnumerateAsync(16);
        var gate = trace.Events.Single(e => e.EventName == "JournalGate");
        Assert.HasCount(1, gate.Payload!);
        Assert.IsTrue(gate.Payload![0] is long and >= 0);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LegacyAndDecliningProvidersStillReorderAndOmitMisses(bool decline)
    {
        PhysicalJournal provider = decline ? new OrderedJournal("decline") : new PhysicalJournal();
        await using var store = await Open(provider);
        var response = await store.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany, Keys = [.. Keys, "absent"] });
        CollectionAssert.AreEqual(Keys, response.Records!.Select(item => item.Key).ToArray());
        var page = await store.EnumerateAsync(16, Keys[4]);
        CollectionAssert.AreEqual(Keys.Skip(5).Take(16).ToArray(), page.Records!.Select(item => item.Key).ToArray());
        Assert.AreEqual(Keys[20], page.NextAfterKey);
        Assert.AreEqual(2, provider.BatchCalls);
        if (provider is OrderedJournal ordered) Assert.AreEqual(2, ordered.OrderedCalls);
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("order")]
    [DataRow("item")]
    [DataRow("null")]
    [DataRow("io")]
    public async Task MalformedWindowsAndStorageErrorsNeverFallBack(string response)
    {
        var provider = new OrderedJournal(response);
        await using var store = await Open(provider);
        var request = new EncodedStoreRequest { Command = EncodedStoreCommand.GetMany, Keys = Keys };
        if (response == "io")
            await Assert.ThrowsExactlyAsync<IOException>(() => store.ExecuteAsync(request).AsTask());
        else
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.ExecuteAsync(request).AsTask());
        if (response == "io")
            await Assert.ThrowsExactlyAsync<IOException>(() => store.EnumerateAsync(16, Keys[0]).AsTask());
        else
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.EnumerateAsync(16, Keys[0]).AsTask());
        Assert.AreEqual(2, provider.OrderedCalls);
        Assert.AreEqual(0, provider.BatchCalls);
    }
}
