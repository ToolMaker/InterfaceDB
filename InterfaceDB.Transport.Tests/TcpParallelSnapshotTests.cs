// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.Protobuf;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private sealed class ReadStrategyProbe : IReadExecutionPolicy
    {
        public int Calls;
        public int Largest;
        public int SelectDegree(in ReadWorkload workload)
        {
            Interlocked.Increment(ref Calls);
            Interlocked.Exchange(ref Largest, Math.Max(Largest, workload.MaximumDegree));
            return 1;
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task SnapshotDecoding_ClientAndIndexUseIndependentBoundedStrategies(int serverLimit)
    {
        var serverPlan = new ReadStrategyProbe();
        var clientPlan = new ReadStrategyProbe();
        var limits = new TransportLimits { MaximumPageItems = 256 };
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root, limits);
        var contract = new PersonConfig
        {
            StoragePolicy = StoragePolicy.Default with
                { ReadExecutionPolicy = serverPlan, MaxReadConcurrency = serverLimit }
        };
        var registration = new TcpStoreRegistration("people", Manifest(), storage)
            .WithServerSearch(contract, new CheckedDecoder(true), new() { MaximumBuildConcurrency = 4 });
        await using var host = await TcpStoreHost.StartAsync(HostOptions(storage) with
            { Limits = limits, Stores = [registration] });
        var options = Options(host, Token("alice"));
        await using var client = new TcpRepository<IRemotePerson>(options with
        {
            Connection = options.Connection with { Limits = limits },
            UseParallelSnapshotDecoding = true, UseSnapshotReadAhead = true,
            StoragePolicy = options.StoragePolicy with { ReadExecutionPolicy = clientPlan, MaxReadConcurrency = 2 }
        });
        foreach (var part in Enumerable.Range(0, 500).Chunk(48))
            await client.SaveManyAsync(part.Select(i => new RemotePerson { Name = "row" + i, Score = i }));
        var rows = await client.SearchManyAsync(x => x.Score >= 0).ToListAsync();
        CollectionAssert.AreEquivalent(Enumerable.Range(0, 500).ToArray(), rows.Select(x => x.Score).ToArray());
        Assert.AreEqual(Environment.ProcessorCount > 1, clientPlan.Calls > 0);
        Assert.AreEqual(Environment.ProcessorCount > 1 && serverLimit > 1, serverPlan.Calls > 0);
        Assert.IsTrue(clientPlan.Largest <= 2 && serverPlan.Largest <= serverLimit);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task SnapshotDecoding_ValidatesOrderedDetachedResultsAndRunsThePredicateOncePerRow(bool protobuf, bool ahead)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var format = protobuf ? ProtobufObjectSerializer<IRemotePerson>.EnvelopeFormat : Manifest().EnvelopeFormat;
        var manifest = Manifest() with { EnvelopeFormat = format };
        await using var host = await TcpStoreHost.StartAsync(HostOptions(storage) with
        {
            Stores = [new("people", manifest, storage)]
        });
        var normal = protobuf ? WithSerializer(host, CreateProtobufSerializer(), manifest) : Options(host, Token("parent-a"));
        await using var writer = new TcpRepository<IRemotePerson>(normal);
        foreach (var batch in Enumerable.Range(0, 621).Chunk(48))
            await writer.SaveManyAsync(batch.Select(i => new RemotePerson { Name = "row" + i, Score = i }));
        var expected = await writer.QueryManyAsync(_ => true).ToListAsync();
        await using var reader = new TcpRepository<IRemotePerson>(normal with
        {
            UseParallelSnapshotDecoding = true, UseSnapshotReadAhead = ahead, StoragePolicy = normal.StoragePolicy with { MaxReadConcurrency = 2 }
        });
        var count = 0;
        var rows = await reader.QueryManyAsync(static _ => true).Where(_ => { count++; return true; }).ToListAsync();
        Assert.AreEqual(621, count);
        CollectionAssert.AreEqual(expected.Select(x => x.Name).ToArray(), rows.Select(x => x.Name).ToArray());
        CollectionAssert.AreEqual(expected.Select(x => x.Envelope!.RevisionTimestampUtcMicroseconds).ToArray(),
            rows.Select(x => x.Envelope!.RevisionTimestampUtcMicroseconds).ToArray());
        Assert.IsTrue(rows.All(x => x.Envelope?.ObjectInstance == x));
        rows[0].Name = "unsaved";
        Assert.AreEqual(expected[0].Name, (await reader.QueryFirstAsync(_ => true))!.Name);
        var delta = await reader.ReadDeltaAsync(null, []);
        CollectionAssert.AreEqual(expected.Select(x => x.Score).ToArray(), delta.Records.Select(x => x.Score).ToArray());
    }

    private sealed class CheckedDecoder(bool independent) : IRevisionObjectSerializer<IRemotePerson>, IParallelEnvelopeDecoder, IStableIndexValueDecoder
    {
        private readonly MarkerSerializer _inner = new(false);
        public bool SupportsParallelReads => independent;
        public bool SupportsRetainedIndexValues => true;
        public string? FirstBad, SecondBad;
        public Action? AfterDecode;
        public int Reads => _inner.Reads;
        private int _inside;
        public byte[] Serialize(IObjectEnvelope<IRemotePerson> envelope) => _inner.Serialize(envelope);
        public long ReadRevision(ReadOnlyMemory<byte> payload) => _inner.ReadRevision(payload);
        public ValueTask<long> ReadRevisionAsync(Stream source, CancellationToken token = default) => _inner.ReadRevisionAsync(source, token);
        public IObjectEnvelope<IRemotePerson> Deserialize(byte[] data)
        {
            var active = Interlocked.Increment(ref _inside);
            try
            {
                if (!independent && active > 1) throw new InvalidOperationException("Concurrent read of a sequential serializer.");
                var row = _inner.Deserialize(data);
                AfterDecode?.Invoke();
                if (row.EnvelopeCacheKey == FirstBad || row.EnvelopeCacheKey == SecondBad)
                    throw new InvalidDataException(row.EnvelopeCacheKey);
                return row;
            }
            finally { Interlocked.Decrement(ref _inside); }
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [DataRow(false, true)]
    public async Task SnapshotDecoding_ErrorOrCancellationPublishesNothingAndTheNextReadIsFresh(bool independent, bool ahead)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await Host(storage);
        await using var writer = Client(host, "parent-a");
        foreach (var part in Enumerable.Range(0, 250).Chunk(50))
            await writer.SaveManyAsync(part.Select(i => new RemotePerson { Name = "row" + i, Score = i }));
        var original = await writer.QueryManyAsync(_ => true).ToListAsync();
        var decoder = new CheckedDecoder(independent)
        {
            FirstBad = original[54].Envelope!.EnvelopeCacheKey, SecondBad = original[185].Envelope!.EnvelopeCacheKey
        };
        await using var reader = new TcpRepository<IRemotePerson>(WithSerializer(host, decoder, Manifest()) with
        {
            UseParallelSnapshotDecoding = true, UseSnapshotReadAhead = ahead
        });
        int calls = 0;
        bool Match(IRemotePerson _) { calls++; return true; }
        var failure = await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await reader.QueryManyAsync(static _ => true).FirstOrDefaultAsync(Match));
        Assert.AreEqual(decoder.FirstBad, failure.Message);
        Assert.AreEqual(0, calls);
        decoder.FirstBad = decoder.SecondBad = null;
        using var cancelled = new CancellationTokenSource();
        decoder.AfterDecode = () => cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await reader.QueryManyAsync(static _ => true, cancelled.Token).FirstOrDefaultAsync(Match, cancelled.Token));
        Assert.AreEqual(0, calls);
        decoder.AfterDecode = null;
        var before = decoder.Reads;
        Assert.AreEqual(250, (await reader.QueryManyAsync(static _ => true).Where(Match).ToListAsync()).Count);
        Assert.AreEqual(250, decoder.Reads - before);
        Assert.AreEqual(250, calls);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ServerSearch_BoundedBuildPreservesScopeAndRejectsPartialIndexes(bool independent)
    {
        var limits = new TransportLimits { MaximumPageItems = 256 };
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root, limits);
        var decoder = new CheckedDecoder(independent);
        var configured = HostOptions(storage) with
        {
            Limits = limits,
            Stores = [new TcpStoreRegistration("people", Manifest(), storage)
                .WithServerSearch(new PersonConfig(), decoder, new() { MaximumBuildConcurrency = 4 })]
        };
        await using var host = await TcpStoreHost.StartAsync(configured);
        var options = Options(host, Token("alice"));
        options = options with
        {
            Connection = options.Connection with { Limits = configured.Limits },
            UseParallelSnapshotDecoding = true, UseSnapshotReadAhead = true,
            StoragePolicy = options.StoragePolicy with { MaxReadConcurrency = 2 }
        };
        await using var client = new TcpRepository<IRemotePerson>(options);
        foreach (var part in Enumerable.Range(0, 503).Chunk(48))
            await client.SaveManyAsync(part.Select(i => new RemotePerson { Name = "row" + i, Score = i }));
        var rows = await client.QueryManyAsync(_ => true).ToListAsync();
        decoder.FirstBad = rows[^3].Envelope!.EnvelopeCacheKey;
        await Assert.ThrowsAsync<IOException>(async () => await client.SearchManyAsync(r => r.Score >= 99).ToListAsync());
        var prior = decoder.Reads;
        decoder.FirstBad = null;
        var matches = await client.SearchManyAsync(r => r.Score >= 99).ToListAsync();
        CollectionAssert.AreEquivalent(Enumerable.Range(99, 404).ToArray(), matches.Select(r => r.Score).ToArray());
        Assert.AreEqual(503, decoder.Reads - prior, "A failed index must rebuild from scratch.");
        var reads = decoder.Reads;
        Assert.AreEqual(404, (await client.SearchManyAsync(r => r.Score >= 99).ToListAsync()).Count);
        Assert.AreEqual(reads, decoder.Reads);
        await using var sequential = new TcpRepository<IRemotePerson>(options with { UseSnapshotReadAhead = false });
        var reference = await sequential.SearchManyAsync(r => r.Score >= 99).ToListAsync();
        CollectionAssert.AreEqual(reference.Select(r => r.Name).ToArray(), matches.Select(r => r.Name).ToArray());
        Assert.AreEqual(reference[0].Name, (await client.SearchFirstAsync(r => r.Score >= 99))!.Name);
        await using var bob = Client(host, "bob");
        Assert.IsNull(await bob.SearchFirstAsync(r => r.Score >= 99));
    }

    [TestMethod]
    [DataRow(191)]
    [DataRow(192)]
    [DataRow(256)]
    public async Task ServerSearch_OnePagePreservesOrderIsolationAndAtomicMaterialization(int count)
    {
        var limits = new TransportLimits { MaximumPageItems = 256, MaximumBatchItems = 256 };
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root, limits);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(storage) with
        {
            Limits = limits, Stores = [SearchRegistration(storage)]
        });
        var options = Options(host, Token("parent-a"));
        options = options with { Connection = options.Connection with { Limits = limits } };
        await using var reference = new TcpRepository<IRemotePerson>(options);
        foreach (var part in Enumerable.Range(0, count).Chunk(64))
            await reference.SaveManyAsync(part.Select(i => new RemotePerson { Name = "r" + i, Score = i % 13 }));
        var expected = await reference.SearchManyAsync(x => x.Score >= 0).ToListAsync();
        Assert.HasCount(count, expected);

        var decoder = new CheckedDecoder(true);
        await using var client = new TcpRepository<IRemotePerson>(options with
        {
            Serializer = decoder, UseParallelSnapshotDecoding = true, UseSnapshotReadAhead = true,
            StoragePolicy = options.StoragePolicy with { MaxReadConcurrency = 4 }
        });
        var items = await client.SearchManyAsync(x => x.Score >= 0).ToListAsync();
        Assert.AreEqual(count, decoder.Reads);
        CollectionAssert.AreEqual(expected.Select(x => x.Name).ToArray(), items.Select(x => x.Name).ToArray());
        CollectionAssert.AreEqual(expected.Select(x => x.Envelope!.RevisionTimestampUtcMicroseconds).ToArray(),
            items.Select(x => x.Envelope!.RevisionTimestampUtcMicroseconds).ToArray());
        items[0].Name = "unsaved";
        var exposed = 0;
        decoder.FirstBad = expected[^1].Envelope!.EnvelopeCacheKey;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
        {
            await foreach (var item in client.SearchManyAsync(x => x.Score >= 0)) exposed++;
        });
        Assert.AreEqual(0, exposed);
        decoder.FirstBad = null;
        using var cancellation = new CancellationTokenSource();
        decoder.AfterDecode = cancellation.Cancel;
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await foreach (var item in client.SearchManyAsync(x => x.Score >= 0, cancellation.Token)) exposed++;
        });
        Assert.AreEqual(0, exposed);
        decoder.AfterDecode = null;
        var again = await client.SearchManyAsync(x => x.Score >= 0).ToListAsync();
        Assert.AreEqual(expected[0].Name, again[0].Name);
        Assert.AreNotSame(items[0], again[0]);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(9)]
    public async Task ServerSearch_InvalidBuildConcurrencyIsRejected(int workers)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () =>
        {
            await using var host = await TcpStoreHost.StartAsync(HostOptions(storage) with
            {
                Stores = [SearchRegistration(storage, new() { MaximumBuildConcurrency = workers })]
            });
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SnapshotDecoding_LargeServerSearchRechecksTheCompleteFilterAndAllBounds(bool ahead)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(storage) with { Stores = [SearchRegistration(storage)] });
        await using var writer = Client(host, "alice");
        foreach (var part in Enumerable.Range(0, 250).Chunk(50))
            await writer.SaveManyAsync(part.Select(i => new RemotePerson { Name = "row" + i, Score = i }));
        var options = Options(host, Token("alice")) with { UseParallelSnapshotDecoding = true, UseSnapshotReadAhead = ahead };
        await using var reader = new TcpRepository<IRemotePerson>(options);
        var matches = await reader.SearchManyAsync(x => x.Score >= 10 && x.Score < 239).ToListAsync();
        CollectionAssert.AreEquivalent(Enumerable.Range(10, 229).ToArray(), matches.Select(x => x.Score).ToArray());
        await using var limited = new TcpRepository<IRemotePerson>(options with { MaximumSnapshotRecords = 200 });
        var called = false;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await limited.QueryManyAsync(static _ => true).FirstOrDefaultAsync(_ => called = true));
        Assert.IsFalse(called, "A limit failure on the final page must not expose any earlier row.");
        await using var bob = new TcpRepository<IRemotePerson>(Options(host, Token("bob")) with { UseParallelSnapshotDecoding = true });
        Assert.IsNull(await bob.SearchFirstAsync(x => x.Score >= 10));
    }
}
