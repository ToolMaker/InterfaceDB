// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Development.Experiments.BlockStorage.Comparison;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using InterfaceDB.Serialization.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

public sealed partial class BlockRepositoryTests
{
    [MessagePack.MessagePackObject(true)]
    public sealed class StringMapItem : IComparisonItem
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public int Score { get; set; }
        public byte[] Data { get; set; } = [];
        [MessagePack.IgnoreMember]
        public IObjectEnvelope<IComparisonItem>? Envelope { get; private set; }
    }

    public sealed class RuntimeIndexItem : IComparisonItem
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        [SearchIndex(SearchIndexMode.Exact)] public int Score { get; set; }
        public byte[] Data { get; set; } = [];
        [System.Runtime.Serialization.IgnoreDataMember]
        public IObjectEnvelope<IComparisonItem>? Envelope { get; private set; }
    }

    private sealed class RecordingIndexReader(bool protobuf) :
        IRevisionObjectSerializer<IComparisonItem>, IParallelEnvelopeDecoder,
        IScalarEnvelopeReaderFactory<IComparisonItem>, IScalarEnvelopeIndexReader, IDeferredEnvelopeRevision
    {
        private readonly IRevisionObjectSerializer<IComparisonItem> _serializer = protobuf
            ? new ProtobufSchema<IComparisonItem>().Map<ComparisonItem>("item-v1",
                (1, nameof(ComparisonItem.Id)), (2, nameof(ComparisonItem.Name)),
                (3, nameof(ComparisonItem.Score)), (4, nameof(ComparisonItem.Data)))
                .Build(supportsRetainedIndexValues: true)
            : new BinaryObjectSerializer<IComparisonItem>(runtimeTypeAllowlist: new(typeof(ComparisonItem), typeof(StringMapItem), typeof(RuntimeIndexItem)));
        private IScalarEnvelopeIndexReader? _reader;
        internal int Attempts, Projected, Decoded;
        internal bool InvalidRow;
        public bool SupportsParallelReads => true;
        public IScalarEnvelopeReader? BindScalarReader(IReadOnlyList<string> properties)
        {
            _reader = ((IScalarEnvelopeReaderFactory<IComparisonItem>)_serializer)
                .BindScalarReader(properties) as IScalarEnvelopeIndexReader;
            return _reader is null ? null : this;
        }
        public bool TryReadIndex(ReadOnlyMemory<byte> payload, string expectedKey, string expectedVersion,
            out ScalarEnvelopeIndexRow row)
        {
            Interlocked.Increment(ref Attempts);
            if (!_reader!.TryReadIndex(payload, expectedKey, expectedVersion, out row)) return false;
            Interlocked.Increment(ref Projected);
            if (InvalidRow) row = row with { Values = [] };
            return true;
        }
        public bool TryRead(ReadOnlyMemory<byte> payload, string expectedKey, string expectedVersion,
            out long revision, out object?[] values) =>
            _reader!.TryRead(payload, expectedKey, expectedVersion, out revision, out values);

        public bool CanDeferRevision(Type implementation) => ((IDeferredEnvelopeRevision)_serializer).CanDeferRevision(implementation);
        public byte[] WriteRevision(byte[] buffer, long expected, long next) =>
            ((IDeferredEnvelopeRevision)_serializer).WriteRevision(buffer, expected, next);
        public byte[] Serialize(IObjectEnvelope<IComparisonItem> envelope) => _serializer.Serialize(envelope);
        public IObjectEnvelope<IComparisonItem> Deserialize(byte[] data)
        {
            Interlocked.Increment(ref Decoded);
            return _serializer.Deserialize(data);
        }
        public long ReadRevision(ReadOnlyMemory<byte> data) => _serializer.ReadRevision(data);
        public ValueTask<long> ReadRevisionAsync(Stream source, CancellationToken token = default)
            => _serializer.ReadRevisionAsync(source, token);
    }

    private static ServiceProvider OpenIndexStore(string root, string store, RecordingIndexReader? codec,
        StorageObjectCacheMode mode = StorageObjectCacheMode.MetadataOnly, bool enabled = true)
    {
        var policy = Policy(mode) with
        {
            UseScalarEnvelopeReads = enabled, RaiseNotifications = false, RepositoryNotifications = null
        };
        var config = new ComparisonConfig(root, ContractRepositoryType.None, policy);
        var services = new ServiceCollection();
        if (codec is not null)
            services.AddKeyedSingleton<IObjectSerializer<IComparisonItem>>(config.EnvelopeDICacheKey, codec);
        var identity = new ComparisonIdentity();
        switch (store)
        {
            case "SegmentCore": services.AddSegmentCoreRepository(config, new(), policy, identity); break;
            case "Atlas": services.AddAtlasCoreRepository(config, new(), policy, identity); break;
            case "Titan": services.AddTitanRepository(config, new(), policy, identity); break;
            case "Orion": services.AddOrderedTreeRepository(config, new(), policy, identity); break;
            default: throw new ArgumentOutOfRangeException(nameof(store));
        }
        return services.BuildServiceProvider(true);
    }

    [TestMethod]
    [DataRow("Titan")]
    [DataRow("SegmentCore")]
    [DataRow("Atlas")]
    [DataRow("Orion")]
    public async Task ScalarInitialization_StandardMessagePackRegistrationHonorsOptIn(string store)
    {
        using var root = new ScratchDirectory();
        await using (var writer = OpenIndexStore(root.Path, store, null, enabled: false))
        {
            var source = (IEnvelopeRepositoryInitializationStream<IComparisonItem>)
                writer.GetRequiredService<IEnvelopeRepository<IComparisonItem>>();
            Assert.IsNull(source.TryInitializeIndex(default));
            var db = writer.GetRequiredService<IRepository<IComparisonItem>>();
            await db.InitializeAsync();
            await db.SaveAsync(ComparisonItem.Create(84));
        }

        await using var reader = OpenIndexStore(root.Path, store, null);
        var initializer = (IEnvelopeRepositoryInitializationStream<IComparisonItem>)
            reader.GetRequiredService<IEnvelopeRepository<IComparisonItem>>();
        var index = initializer.TryInitializeIndex(default);
        Assert.IsNotNull(index);
        int count = 0;
        await foreach (var row in index)
        {
            Assert.IsNull(row.Instance);
            Assert.AreEqual(typeof(ComparisonItem), row.Implementation);
            Assert.IsNotNull(row.Values);
            CollectionAssert.Contains(row.Values, 84);
            count++;
        }
        Assert.AreEqual(1, count);
        var repo = reader.GetRequiredService<IRepository<IComparisonItem>>();
        Assert.AreEqual(ComparisonItem.Create(84).Id, (await repo.SearchFirstAsync(x => x.Score == 84))!.Id);
    }

    [TestMethod]
    [DataRow("Titan", false)]
    [DataRow("SegmentCore", false)]
    [DataRow("Atlas", false)]
    [DataRow("Orion", false)]
    [DataRow("Titan", true)]
    [DataRow("SegmentCore", true)]
    [DataRow("Atlas", true)]
    [DataRow("Orion", true)]
    public async Task ScalarInitialization_ReopensMetadataAndDecodesOnlyExceptionalRows(string store, bool protobuf)
    {
        using var root = new ScratchDirectory();
        const int count = 37;
        long firstRevision;
        await using (var provider = OpenIndexStore(root.Path, store, new(protobuf), enabled: false))
        {
            var db = provider.GetRequiredService<IRepository<IComparisonItem>>();
            await db.InitializeAsync();
            var items = await db.SaveManyAsync(Enumerable.Range(1, count).Select(ComparisonItem.Create));
            firstRevision = items[0].Envelope!.RevisionTimestampUtcMicroseconds;
            items[^1].Envelope!.ExtensionMetadata = [5];
            await db.SaveAsync(items[^1]);
        }

        var codec = new RecordingIndexReader(protobuf);
        await using (var provider = OpenIndexStore(root.Path, store, codec))
        {
            var db = provider.GetRequiredService<IRepository<IComparisonItem>>();
            await db.InitializeAsync();
            Assert.AreEqual(count, codec.Attempts);
            Assert.AreEqual(count - 1, codec.Projected);
            Assert.AreEqual(1, codec.Decoded);
            var first = await db.SearchFirstAsync(x => x.Score == 1);
            Assert.IsNotNull(first);
            Assert.AreEqual(2, codec.Decoded);
            Assert.AreEqual(firstRevision, first.Envelope!.RevisionTimestampUtcMicroseconds);
            CollectionAssert.AreEqual(ComparisonItem.Create(1).Data, first.Data);
            var same = await db.SaveAsync(first);
            Assert.IsTrue(EnvelopeWriteOutcome.IsNoChange(same.Envelope));
            var stale = await db.SearchFirstAsync(x => x.Score == 1);
            same.Score = 133;
            var changed = await db.SaveAsync(same);
            Assert.IsGreaterThan(firstRevision, changed.Envelope!.RevisionTimestampUtcMicroseconds);
            Assert.IsNull(await db.SearchFirstAsync(x => x.Score == 1));
            Assert.AreEqual(first.Id, (await db.SearchFirstAsync(x => x.Score == 133))!.Id);
            stale!.Score = 133;
            await Assert.ThrowsAsync<WriteConflictException<IComparisonItem>>(() => db.SaveAsync(stale).AsTask());
            var special = await db.SearchFirstAsync(x => x.Score == count);
            CollectionAssert.AreEqual(new byte[] { 5 }, special!.Envelope!.ExtensionMetadata);
        }
        await using var check = OpenIndexStore(root.Path, store, new(protobuf), enabled: false);
        var reopened = check.GetRequiredService<IRepository<IComparisonItem>>();
        Assert.IsNotNull(await reopened.SearchFirstAsync(x => x.Score == 133));
        Assert.IsNull(await reopened.SearchFirstAsync(x => x.Score == 1));
    }

    [TestMethod]
    [DataRow(StorageObjectCacheMode.StrongObject, true)]
    [DataRow(StorageObjectCacheMode.WeakObject, true)]
    [DataRow(StorageObjectCacheMode.MetadataOnly, false)]
    public async Task ScalarInitialization_RespectsCacheAndOptIn(StorageObjectCacheMode mode, bool enabled)
    {
        using var root = new ScratchDirectory();
        await using (var store = OpenIndexStore(root.Path, "Titan", new(false)))
            await store.GetRequiredService<IRepository<IComparisonItem>>().SaveAsync(ComparisonItem.Create(13));
        var codec = new RecordingIndexReader(false);
        await using var check = OpenIndexStore(root.Path, "Titan", codec, mode, enabled);
        var db = check.GetRequiredService<IRepository<IComparisonItem>>();
        await db.InitializeAsync();
        Assert.AreEqual(0, codec.Attempts);
        Assert.IsGreaterThan(0, codec.Decoded);
        Assert.AreEqual(13, (await db.SearchFirstAsync(x => x.Score == 13))!.Score);
    }

    [TestMethod]
    public async Task ScalarInitialization_MixedLayoutsRespectImplementationIndexesAndCacheOverrides()
    {
        using var root = new ScratchDirectory();
        await using (var store = OpenIndexStore(root.Path, "Titan", new(false)))
        {
            var db = store.GetRequiredService<IRepository<IComparisonItem>>();
            await db.InitializeAsync();
            var row = await db.SaveAsync(ComparisonItem.Create(7));
            row.Envelope!.CacheObjectInstance = true;
            await db.SaveAsync(row);
            await db.SaveAsync(new StringMapItem { Id = "named", Name = "物", Score = 8, Data = [5, 4] });
            await db.SaveAsync(new RuntimeIndexItem { Id = "custom", Name = "B", Score = 9 });
        }
        var codec = new RecordingIndexReader(false);
        await using var check = OpenIndexStore(root.Path, "Titan", codec);
        var repo = check.GetRequiredService<IRepository<IComparisonItem>>();
        await repo.InitializeAsync();
        Assert.AreEqual(3, codec.Projected);
        Assert.IsGreaterThanOrEqualTo(2, codec.Decoded);
        Assert.IsTrue((await repo.SearchFirstAsync(x => x.Score == 7))!.Envelope!.CacheObjectInstance);
        Assert.IsInstanceOfType<StringMapItem>(await repo.SearchFirstAsync(x => x.Name == "物"));
        Assert.IsInstanceOfType<RuntimeIndexItem>(await repo.SearchFirstAsync(x => x.Score == 9));
    }

    [TestMethod]
    public async Task ScalarInitialization_RejectsIncompleteProjections()
    {
        using var root = new ScratchDirectory();
        await using (var store = OpenIndexStore(root.Path, "Titan", new(false)))
            await store.GetRequiredService<IRepository<IComparisonItem>>().SaveAsync(ComparisonItem.Create(13));
        var codec = new RecordingIndexReader(false) { InvalidRow = true };
        await using (var check = OpenIndexStore(root.Path, "Titan", codec))
        {
            var db = check.GetRequiredService<IRepository<IComparisonItem>>();
            await Assert.ThrowsAsync<InvalidDataException>(async () => await db.InitializeAsync());
            await Assert.ThrowsAsync<InvalidDataException>(async () => await db.SearchFirstAsync(x => x.Score == 13));
        }
        await using var reopened = OpenIndexStore(root.Path, "Titan", new(false));
        Assert.IsNotNull(await reopened.GetRequiredService<IRepository<IComparisonItem>>().SearchFirstAsync(x => x.Score == 13));
    }
}
