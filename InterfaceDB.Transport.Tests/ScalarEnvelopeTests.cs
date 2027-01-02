// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using InterfaceDB.Serialization.Protobuf;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    [TestMethod]
    public void ScalarEnvelope_CapturePreservesMessagePackAndUsesBoundOrder()
    {
        var serializer = PlainPeople();
        var factory = (IScalarEnvelopeWriterFactory<IRemotePerson>)serializer;
        var writer = factory.BindScalarWriter(["Score", "Name"]);
        Assert.IsNotNull(writer);
        Assert.IsNull(factory.BindScalarWriter(["NotOnContract"]));
        foreach (var score in new[] { int.MinValue, -33, -1, 0, 127, 128, 255, 256, int.MaxValue })
        foreach (string? name in new[] { null, "", "東京", new string('x', 512) })
        {
            var input = new DecodedEnvelope<IRemotePerson>
            {
                EnvelopeCacheKey = "id", VersionTag = "1", RevisionTimestampUtcMicroseconds = 42,
                ObjectInstance = new RemotePerson { Score = score, Name = name! }, ExtensionMetadata = [1, 2]
            };
            var normal = serializer.Serialize(input);
            Assert.IsTrue(writer.TrySerialize(input, out var captured, out var fields));
            CollectionAssert.AreEqual(normal, captured);
            CollectionAssert.AreEqual(new object?[] { score, name }, fields);
        }
    }

    private static BinaryObjectSerializer<IRemotePerson> PlainPeople() =>
        new(runtimeTypeAllowlist: new(typeof(RemotePerson)));

    [TestMethod]
    public void ScalarEnvelope_ValidatesEveryMemberBeforeReturningAnyMetadata()
    {
        var serializer = PlainPeople();
        IScalarEnvelopeReaderFactory<IRemotePerson> factory = serializer;
        var metadata = factory.BindScalarReader([])!;
        var projected = factory.BindScalarReader(["Score", "Name"])!;
        Assert.IsNotNull(metadata);
        Assert.IsNotNull(projected);
        Assert.IsNull(factory.BindScalarReader(["Score", "Score"]));
        Assert.IsNull(factory.BindScalarReader(["Envelope"]));
        Assert.IsNull(factory.BindScalarReader(["Name.Length"]));
        var item = new RemotePerson { Score = int.MinValue, Name = "Zażółć 世界" };
        var row = new DecodedEnvelope<IRemotePerson>
        {
            EnvelopeCacheKey = "a-☃", VersionTag = "1", RevisionTimestampUtcMicroseconds = 22, ObjectInstance = item
        };
        var payload = serializer.Serialize(row);
        Assert.IsTrue(metadata.TryRead(payload, "a-☃", "1", out long stamp, out var none));
        Assert.AreEqual(22, stamp);
        Assert.IsEmpty(none);
        Assert.IsTrue(projected.TryRead(payload, "a-☃", "1", out stamp, out var fields));
        CollectionAssert.AreEqual(new object?[] { int.MinValue, item.Name }, fields);
        Assert.IsFalse(metadata.TryRead(payload, "other", "1", out _, out _));
        Assert.IsFalse(metadata.TryRead(payload, "a-☃", "old", out _, out _));
        for (var n = 0; n < payload.Length; n++)
            Assert.IsFalse(metadata.TryRead(payload.AsMemory(0, n), "a-☃", "1", out _, out _), $"Truncation at {n}");
        Assert.IsFalse(metadata.TryRead(payload.Append((byte)1).ToArray(), "a-☃", "1", out _, out _));
        payload[^5] = 0xc1;
        Assert.IsFalse(metadata.TryRead(payload, "a-☃", "1", out _, out _));
        item.Name = null!;
        Assert.IsTrue(projected.TryRead(serializer.Serialize(row), "a-☃", "1", out _, out fields));
        Assert.IsNull(fields[1]);
        row.ExtensionMetadata = [1, 2];
        Assert.IsFalse(projected.TryRead(serializer.Serialize(row), "a-☃", "1", out _, out _));
    }

    [TestMethod]
    public void ScalarEnvelope_ProtobufBindsByTagAndFallsBackForMissingFields()
    {
        var schema = new ProtobufSchema<IRemotePerson>().Map<RemotePerson>("person", (12, "Name"), (4, "Score"));
        Assert.IsNull(((IScalarEnvelopeReaderFactory<IRemotePerson>)schema.Build()).BindScalarReader([]));
        var serializer = schema.Build(supportsRetainedIndexValues: true);
        var factory = (IScalarEnvelopeReaderFactory<IRemotePerson>)serializer;
        var projected = factory.BindScalarReader(["Name", "Score"])!;
        Assert.IsNotNull(projected);
        var item = new RemotePerson { Score = -31, Name = "São Paulo" };
        var envelope = new DecodedEnvelope<IRemotePerson>
        {
            EnvelopeCacheKey = "key", VersionTag = "1", RevisionTimestampUtcMicroseconds = 123, ObjectInstance = item
        };
        var data = serializer.Serialize(envelope);
        Assert.IsTrue(projected.TryRead(data, "key", "1", out var stamp, out var values));
        Assert.AreEqual(123L, stamp);
        CollectionAssert.AreEqual(new object?[] { item.Name, item.Score }, values);
        Assert.IsFalse(projected.TryRead(data, "other", "1", out _, out _));
        Assert.IsFalse(projected.TryRead(data, "key", "other", out _, out _));
        // A prefix ending at a Protobuf field boundary can itself be a valid
        // message. Require exact agreement with the authoritative decoder.
        for (var n = 0; n < data.Length; n++)
        {
            if (!projected.TryRead(data.AsMemory(0, n), "key", "1", out var readStamp, out var readFields)) continue;
            var full = serializer.Deserialize(data[..n]);
            Assert.AreEqual(full.RevisionTimestampUtcMicroseconds, readStamp);
            CollectionAssert.AreEqual(new object?[] { full.ObjectInstance!.Name, full.ObjectInstance.Score }, readFields);
        }
        item.Name = null!;
        var missing = serializer.Serialize(envelope);
        Assert.IsFalse(projected.TryRead(missing, "key", "1", out _, out _));
        Assert.AreEqual("", serializer.Deserialize(missing).ObjectInstance!.Name);
    }

    private sealed class Counts(IRevisionObjectSerializer<IRemotePerson> inner) :
        IRevisionObjectSerializer<IRemotePerson>, IStableIndexValueDecoder, IParallelEnvelopeDecoder,
        IScalarEnvelopeReaderFactory<IRemotePerson>
    {
        public bool SupportsRetainedIndexValues => true;
        public bool SupportsParallelReads => true;
        internal int Full, Metadata, Index, Writes;
        public byte[] Serialize(IObjectEnvelope<IRemotePerson> row)
        {
            Interlocked.Increment(ref Writes);
            return inner.Serialize(row);
        }
        public IObjectEnvelope<IRemotePerson> Deserialize(byte[] data)
        {
            Interlocked.Increment(ref Full);
            return inner.Deserialize(data);
        }
        public long ReadRevision(ReadOnlyMemory<byte> data) => inner.ReadRevision(data);
        public ValueTask<long> ReadRevisionAsync(Stream stream, CancellationToken token = default) => inner.ReadRevisionAsync(stream, token);
        public IScalarEnvelopeReader BindScalarReader(IReadOnlyList<string> properties) =>
            new Counter(this, ((IScalarEnvelopeReaderFactory<IRemotePerson>)inner).BindScalarReader(properties)!);

        private sealed class Counter(Counts counts, IScalarEnvelopeReader reader) : IScalarEnvelopeReader
        {
            public bool TryRead(ReadOnlyMemory<byte> data, string key, string version, out long stamp, out object?[] fields)
            {
                if (!reader.TryRead(data, key, version, out stamp, out fields)) return false;
                if (fields.Length == 0) Interlocked.Increment(ref counts.Metadata);
                else Interlocked.Increment(ref counts.Index);
                return true;
            }
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ScalarEnvelope_KeyedRefreshAndSearchCanAvoidUnusedEntityCopies(bool enabled)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var server = new Counts(PlainPeople());
        var client = new Counts(PlainPeople());
        var registration = new TcpStoreRegistration("people", TcpRepositoryTests.Manifest(), fixture.Data) { MaximumConcurrentUpdates = 4 }
            .WithServerSearch(new TcpRepositoryTests.PersonConfig(), server, new TcpSearchOptions
            {
                UseScalarEnvelopeReads = enabled, MaximumBuildConcurrency = 2, RetainUnchangedIndexEntries = true
            });
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, fixture.Data) with { Stores = [registration] });
        var connection = fixture.Client(host, "admin") with { UseConnectionLogin = true, UseInlineReads = true };
        var options = new TcpRepositoryOptions<IRemotePerson>
        {
            Connection = connection, Contract = new TcpRepositoryTests.PersonConfig(), RuntimeTypes = new(typeof(RemotePerson)),
            UseScalarEnvelopeReads = enabled, Serializer = client, UseConcurrentUpdates = true,
            BatchMutationReads = true, UseBatchCommitCursors = true, UseBatchWritePipeline = true
        };
        await using var writer = new TcpRepository<IRemotePerson>(options);
        await using var reader = OpenUpdating(connection);
        await writer.InitializeAsync(token);
        const int size = 48;
        var saved = await writer.SaveManyAsync(Enumerable.Range(1, size)
            .Select(i => new RemotePerson { Name = $"p{i}", Score = i }), token);
        Assert.AreEqual(size, client.Writes);
        Assert.AreEqual(enabled ? size : 0, client.Metadata);
        Assert.AreEqual(enabled ? 0 : size, client.Full);
        var other = await reader.SearchFirstAsync(x => x.Score == 2, token);
        Assert.AreEqual("p2", other!.Name);
        Assert.AreEqual(enabled ? size : 0, server.Index);
        Assert.AreEqual(enabled ? 0 : size, server.Full);
        other.Score = 100;
        await reader.SaveAsync(other, token);
        saved[1].Score = 101;
        await Assert.ThrowsAsync<WriteConflictException<IRemotePerson>>(() => writer.SaveAsync(saved[1], token).AsTask());
        Assert.IsNull(await writer.SearchFirstAsync(x => x.Score == 2, token));
        var fresh = await writer.SearchFirstAsync(x => x.Score == 100, token);
        Assert.AreEqual("p2", fresh!.Name);
        Assert.IsGreaterThan(0, client.Full);
        fresh.Name = null!;
        await writer.SaveAsync(fresh, token);
        Assert.AreEqual(100, (await reader.SearchFirstAsync(x => x.Name == null, token))!.Score);
        Assert.IsTrue(await writer.DeleteAsync(fresh, token));
        Assert.IsNull(await reader.SearchFirstAsync(x => x.Score == 100, token));
        await using var localSearch = new TcpRepository<IRemotePerson>(options with
            { UseServerSearch = false, UseChangeTrackingForSearches = true });
        Assert.AreEqual("p5", (await localSearch.SearchFirstAsync(x => x.Score == 5, token))!.Name);
    }
}
