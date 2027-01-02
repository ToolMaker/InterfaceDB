// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using System.IO.Hashing;
using InterfaceDB.Development.Tests.Shared;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Files.Segments;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Records;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

[TestClass]
public sealed class OrderedTreeStoreTests
{
    [TestMethod]
    public async Task StorageSession_CompareVerifiedPayloadWithoutChangingEitherBuffer()
    {
        using var root = new ScratchDirectory();
        await using var session = await new OrderedTreeStoreFactory().OpenAsync(root.Path, new() { LeafBytes = 4096, CacheBytes = 0 });
        await RecordSessionContract.VerifyComparisonAsync(session);
    }

    [TestMethod]
    [DataRow(4_096)]
    [DataRow(8_192)]
    [DataRow(16_384)]
    public async Task CommonRecordSessionContract(int leafBytes)
    {
        using var root = new ScratchDirectory();
        var factory = new OrderedTreeStoreFactory();
        await RecordSessionContract.VerifyAsync<OrderedTreeRecord>(async () => await factory.OpenAsync(root.Path,
            new() { LeafBytes = leafBytes }), item => item.Key, item => item.Payload);
    }

    [TestMethod]
    public async Task PrefixCompressionKeepsUnicodeAndOrdinalIdentityAcrossReopen()
    {
        using var root = new ScratchDirectory();
        var keys = new[] { "注文-6", "order-6", "order-5", "🙂", "🙃", "𐀀", "\uE000", "aa", "a",
            "prefix/🙂/a", "prefix/🙂/b", "prefix/🙂", "prefix/🙃", "a\0b", "a\0c",
            "é", "e\u0301", new string('z', 4_096) };
        var factory = new OrderedTreeStoreFactory();
        var options = new OrderedTreeStoreOptions { LeafBytes = 4_096, CacheBytes = 0 };
        await using (var store = await factory.OpenAsync(root.Path, options))
        {
            await using var batch = await store.BeginBatchAsync();
            for (var i = 0; i < keys.Length; i++) await batch.SaveOwnedAsync(keys[i], [(byte)i]);
            await batch.CommitAsync();
            await store.SaveOwnedAsync("empty", []);
            await Assert.ThrowsAsync<StorageAdmissionException>(() => store.SaveOwnedAsync(new string('z', 4097), [1]).AsTask());
        }
        await using var reopened = await factory.OpenAsync(root.Path, options);
        for (var i = 0; i < keys.Length; i++) Assert.AreEqual((byte)i, (await reopened.GetAsync(keys[i]))![0]);
        Assert.AreEqual(0, (await reopened.GetAsync("empty"))!.Length);
        var all = await Read(reopened.StreamAllAsync());
        CollectionAssert.AreEqual(keys.Append("empty").Order(StringComparer.Ordinal).ToArray(), all.Select(r => r.Key).ToArray());
        var selected = await reopened.ReadManyAsync(["order-6", "missing", "order-6", "order-5"]);
        CollectionAssert.AreEqual(new[] { "order-5", "order-6" }, selected.Select(r => r.Key).ToArray());
        Assert.AreEqual(0, reopened.Statistics.CacheChargeBytes);
    }

    [TestMethod]
    public async Task SharedPrefixEndsBeforeSurrogatePairAndEncodingActuallySavesSpace()
    {
        using var root = new ScratchDirectory();
        var prefix = new string('a', 64);
        var keys = Enumerable.Range(0, 50).Select(i => prefix + char.ConvertFromUtf32(0x1F600 + i)).ToArray();
        var factory = new OrderedTreeStoreFactory();
        await using (var store = await factory.OpenAsync(root.Path, new()))
        {
            await using var batch = await store.BeginBatchAsync();
            foreach (var key in keys) await batch.SaveOwnedAsync(key, []);
            await batch.CommitAsync();
            Assert.IsTrue(store.Statistics.FileBytes < 1_024, "The repeated 64-byte prefix must only be written once.");
        }
        await using var reopened = await factory.OpenAsync(root.Path, new());
        CollectionAssert.AreEqual(keys, (await reopened.GetKeysSnapshotAsync()).ToArray());
    }

    [TestMethod]
    public async Task TreePrunesNarrowRangesAndCollapsesAfterMassDeletion()
    {
        using var root = new ScratchDirectory();
        var options = new OrderedTreeStoreOptions { LeafBytes = 4_096, CacheBytes = 0, ScanBatchRecords = 7 };
        var factory = new OrderedTreeStoreFactory();
        await using (var store = await factory.OpenAsync(root.Path, options))
        {
            await using var batch = await store.BeginBatchAsync();
            for (var i = 1_999; i >= 0; i--) await batch.SaveOwnedAsync(Key(i), Value(i, 240));
            await batch.CommitAsync();
            Assert.IsTrue(store.Statistics.Height >= 3);
            var before = store.Statistics;
            var rows = await Read(store.StreamRangeAsync(Key(1_013), Key(1_019)));
            CollectionAssert.AreEqual(Enumerable.Range(1_013, 6).Select(Key).ToArray(), rows.Select(r => r.Key).ToArray());
            Assert.IsTrue(store.Statistics.LeafReads - before.LeafReads <= 2);
            Assert.AreEqual(0, (await Read(store.StreamRangeAsync("z", "a"))).Count);
            Assert.AreEqual(0, (await Read(store.StreamRangeAsync("a", "a"))).Count);
            Assert.AreEqual(1, (await Read(store.StreamRangeAsync(null, Key(1)))).Count);
            Assert.AreEqual(1, (await Read(store.StreamRangeAsync(Key(1_999), null))).Count);
        }
        await using (var reopened = await factory.OpenAsync(root.Path, options))
        {
            Assert.IsTrue(reopened.Statistics.Height >= 3);
            await using var batch = await reopened.BeginBatchAsync();
            for (var i = 0; i < 2_000; i++) if (i != 1_024) Assert.IsTrue(await batch.DeleteAsync(Key(i)));
            await batch.CommitAsync();
            Assert.AreEqual(1, reopened.Statistics.Height);
            Assert.AreEqual(1, await reopened.CountAsync());
            CollectionAssert.AreEqual(Value(1_024, 240), await reopened.GetAsync(Key(1_024)));
        }
        await using (var last = await factory.OpenAsync(root.Path, options))
        {
            Assert.IsTrue(await last.DeleteAsync(Key(1_024)));
            Assert.IsFalse(await last.DeleteAsync(Key(1_024)));
            Assert.AreEqual(0, last.Statistics.Height);
        }
        await using var empty = await factory.OpenAsync(root.Path, options);
        Assert.AreEqual(0, await empty.CountAsync());
        await empty.SaveOwnedAsync(Key(0), [42]);
    }

    [TestMethod]
    public async Task ScanHoldsOldRootDuringReplaceDeleteAndInsertWithoutPinningGate()
    {
        using var root = new ScratchDirectory();
        var options = new OrderedTreeStoreOptions { LeafBytes = 4_096, CacheBytes = 4_096, ScanBatchRecords = 1 };
        await using var store = await new OrderedTreeStoreFactory().OpenAsync(root.Path, options);
        await using (var batch = await store.BeginBatchAsync())
        {
            for (var i = 0; i < 80; i++) await batch.SaveOwnedAsync(Key(i), Value(i, i == 79 ? 7_000 : 512));
            await batch.CommitAsync();
        }
        var seen = 0;
        await foreach (var row in store.StreamAllAsync())
        {
            if (seen == 0)
            {
                await store.SaveOwnedAsync(Key(79), [9]);
                Assert.IsTrue(await store.DeleteAsync(Key(78)));
                await store.SaveOwnedAsync(Key(80), [10]);
            }
            Assert.AreEqual(Key(seen), row.Key);
            CollectionAssert.AreEqual(Value(seen, seen == 79 ? 7_000 : 512), row.Payload);
            seen++;
        }
        Assert.AreEqual(80, seen);
        Assert.IsNull(await store.GetAsync(Key(78)));
        CollectionAssert.AreEqual(new byte[] { 9 }, await store.GetAsync(Key(79)));
        Assert.IsTrue(store.Statistics.CacheChargeBytes <= options.CacheBytes);
    }

    [TestMethod]
    [DataRow(2_048, 1)]
    [DataRow(2_049, 2)]
    [DataRow(16_384, 2)]
    [DataRow(16_385, 4)]
    [DataRow(65_524, 4)]
    [DataRow(65_525, 4)]
    public async Task OverflowReadBoundariesPreserveBytesAndOwnedBuffers(int length, int calls)
    {
        using var root = new ScratchDirectory();
        var reader = new OverflowProbe();
        var factory = new OrderedTreeStoreFactory(reader: reader);
        var options = new OrderedTreeStoreOptions { CacheBytes = 0 };
        var expected = Value(505, length);
        await using (var original = await factory.OpenAsync(root.Path, options))
            await original.SaveOwnedAsync("x", expected.ToArray());
        await using var store = await factory.OpenAsync(root.Path, options);
        reader.Calls = 0;
        var result = await store.GetAsync("x");
        Assert.AreEqual(calls, reader.Calls);
        Assert.IsNotNull(result);
        CollectionAssert.AreEqual(expected, result);
        result[0] ^= 0xff;
        reader.Limit = 101; // Force short reads across both the body and trailer.
        CollectionAssert.AreEqual(expected, await store.GetAsync("x"));
    }

    [TestMethod]
    [DataRow(2_049)]
    [DataRow(16_384)]
    [DataRow(16_385)]
    public async Task CorruptOverflowIsNotPublishedToCallerAndLatchesFailure(int length)
    {
        using var root = new ScratchDirectory();
        var reader = new OverflowProbe();
        var factory = new OrderedTreeStoreFactory(reader: reader);
        await using var store = await factory.OpenAsync(root.Path, new());
        await store.SaveOwnedAsync("x", Value(404, length));
        Assert.IsTrue(await store.ContainsKeyAsync("x")); // Cache the leaf, not its overflow.
        reader.Calls = 0;
        reader.DamagePayload = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => store.GetAsync("x").AsTask());
        await Assert.ThrowsAsync<IOException>(() => store.GetAsync("x").AsTask());
    }

    private sealed class OverflowProbe : ISegmentWindowReader
    {
        public int Calls { get; set; }
        public int Limit { get; set; } = int.MaxValue;
        public bool DamagePayload { get; set; }
        public int Read(SafeFileHandle handle, Span<byte> destination, long offset, CancellationToken token)
        {
            Calls++;
            var length = SegmentWindowReader.Instance.Read(handle,
                destination[..Math.Min(Limit, destination.Length)], offset, token);
            if (DamagePayload && length > 16) destination[16] ^= 1;
            return length;
        }
        public ValueTask<int> ReadAsync(SafeFileHandle handle, Memory<byte> destination, long offset, CancellationToken token)
            => ValueTask.FromResult(Read(handle, destination.Span, offset, token));
    }

    [TestMethod]
    public async Task UpdatingSmallSiblingDoesNotRewriteOrEagerlyReadOverflowValues()
    {
        using var root = new ScratchDirectory();
        await using var store = await new OrderedTreeStoreFactory().OpenAsync(root.Path, new());
        var payload = Value(70, 128_000);
        await store.SaveOwnedAsync("big", payload);
        var before = store.Statistics;
        await store.SaveOwnedAsync("small", [2]);
        Assert.IsTrue(store.Statistics.FileBytes - before.FileBytes < 1_024);
        Assert.IsTrue(await store.ContainsKeyAsync("big"));
        CollectionAssert.AreEqual(new byte[] { 2 }, await store.GetAsync("small"));
        Assert.AreEqual(before.OverflowReads, store.Statistics.OverflowReads);
        var bytes = await store.GetAsync("big");
        bytes![0] ^= 32;
        CollectionAssert.AreEqual(payload, await store.GetAsync("big"));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(8_192)]
    [DataRow(1_048_576)]
    public async Task ShuffledTransactionsMatchOrdinalReferenceAfterEveryReopen(int budget)
    {
        using var root = new ScratchDirectory();
        var options = new OrderedTreeStoreOptions { LeafBytes = 4_096, CacheBytes = budget };
        var expected = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var random = new Random(3267);
        for (var reopen = 0; reopen < 5; reopen++)
        {
            await using var store = await new OrderedTreeStoreFactory().OpenAsync(root.Path, options);
            await Verify(store, expected);
            for (var transaction = 0; transaction < 10; transaction++)
            {
                await using var batch = await store.BeginBatchAsync();
                for (var i = 0; i < 60; i++)
                {
                    var key = Key(random.Next(800));
                    if (random.Next(4) == 0)
                    {
                        Assert.AreEqual(expected.Remove(key), await batch.DeleteAsync(key));
                        continue;
                    }
                    var bytes = Value(random.Next(), random.Next(1_500));
                    expected[key] = bytes;
                    await batch.SaveAsync(key, bytes);
                }
                await batch.CommitAsync();
                Assert.AreEqual(expected.Count, await store.CountAsync());
                Assert.IsTrue(store.Statistics.CacheChargeBytes <= budget);
            }
            await Verify(store, expected);
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(312)]
    [DataRow(8_192)]
    public async Task IncompleteFinalFrameIsTruncatedAndPriorTreeRemainsWritable(int trim)
    {
        using var root = new ScratchDirectory();
        var factory = new OrderedTreeStoreFactory();
        long prior;
        await using (var store = await factory.OpenAsync(root.Path, new()))
        {
            await store.SaveOwnedAsync("prior", [1]);
            prior = store.Statistics.FileBytes;
            await using var batch = await store.BeginBatchAsync();
            await batch.DeleteAsync("prior");
            await batch.SaveOwnedAsync("new", new byte[20_000]);
            await batch.CommitAsync();
        }
        var path = Path.Combine(root.Path, "records.idbtree");
        using (var file = File.OpenWrite(path)) file.SetLength(file.Length - trim);
        await using var recovered = await factory.OpenAsync(root.Path, new());
        Assert.AreEqual(prior, recovered.Statistics.FileBytes);
        Assert.IsTrue(recovered.Statistics.TailBytesRemoved > 0);
        Assert.AreEqual(1, await recovered.CountAsync());
        CollectionAssert.AreEqual(new byte[] { 1 }, await recovered.GetAsync("prior"));
        Assert.IsNull(await recovered.GetAsync("new"));
        await recovered.SaveOwnedAsync("after", [7]);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(74)]
    [DataRow(90)]
    [DataRow(-1)]
    public async Task CompleteCorruptionIsNeverTruncatedOrRolledBack(int index)
    {
        using var root = new ScratchDirectory();
        var factory = new OrderedTreeStoreFactory();
        await using (var store = await factory.OpenAsync(root.Path, new()))
        {
            await store.SaveOwnedAsync("initial", [1]);
            await store.SaveOwnedAsync("new", [3]);
        }
        var path = Path.Combine(root.Path, "records.idbtree");
        var bytes = File.ReadAllBytes(path);
        bytes[index < 0 ? bytes.Length + index : index] ^= 1;
        File.WriteAllBytes(path, bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => factory.OpenAsync(root.Path, new()).AsTask());
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
    }

    [TestMethod]
    public async Task StructurallyInvalidRootIsRejectedEvenWithValidChecksums()
    {
        using var root = new ScratchDirectory();
        var factory = new OrderedTreeStoreFactory();
        await using (var store = await factory.OpenAsync(root.Path, new())) await store.SaveOwnedAsync("a", [1]);
        var path = Path.Combine(root.Path, "records.idbtree");
        var bytes = File.ReadAllBytes(path);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(bytes.Length - 16), 17);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(bytes.Length - 4), Crc32.HashToUInt32(bytes.AsSpan(64, bytes.Length - 68)));
        File.WriteAllBytes(path, bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => factory.OpenAsync(root.Path, new()).AsTask());
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
    }

    [TestMethod]
    public async Task PhysicalAdmissionLimitFailsBeforeSubmissionAndDoesNotFaultStore()
    {
        using var root = new ScratchDirectory();
        var options = new OrderedTreeStoreOptions
        {
            MaximumRecordBytes = 4_000, MaximumKeyBytes = 64, MaximumBatchBytes = 4_096, MaximumCommitBytes = 4_096
        };
        await using var store = await new OrderedTreeStoreFactory().OpenAsync(root.Path, options);
        await store.SaveOwnedAsync("old", new byte[256]);
        var prior = store.Statistics.FileBytes;
        await Assert.ThrowsAsync<StorageAdmissionException>(() => store.SaveOwnedAsync("new", new byte[4_000]).AsTask());
        Assert.AreEqual(prior, store.Statistics.FileBytes);
        Assert.AreEqual(1, await store.CountAsync());
        Assert.IsNull(await store.GetAsync("new"));
        await store.SaveOwnedAsync("other", [1]);
    }

    [TestMethod]
    public async Task ExclusiveOwnershipAndLeafSizePersistAcrossOpen()
    {
        using var root = new ScratchDirectory();
        var factory = new OrderedTreeStoreFactory();
        await using (var first = await factory.OpenAsync(root.Path, new()))
            await Assert.ThrowsAsync<IOException>(() => factory.OpenAsync(root.Path, new()).AsTask());
        await Assert.ThrowsAsync<InvalidDataException>(() => factory.OpenAsync(root.Path, new() { LeafBytes = 4_096 }).AsTask());
        await using var valid = await factory.OpenAsync(root.Path, new());
    }

    private static async Task Verify(IOrderedTreeStore store, SortedDictionary<string, byte[]> expected)
    {
        var actual = await Read(store.StreamAllAsync());
        CollectionAssert.AreEqual(expected.Keys.ToArray(), actual.Select(r => r.Key).ToArray());
        foreach (var row in actual) CollectionAssert.AreEqual(expected[row.Key], row.Payload);
        var range = await Read(store.StreamRangeAsync(Key(133), Key(299)));
        CollectionAssert.AreEqual(expected.Keys.Where(k => string.CompareOrdinal(k, Key(133)) >= 0 &&
            string.CompareOrdinal(k, Key(299)) < 0).ToArray(), range.Select(r => r.Key).ToArray());
        foreach (var row in range) CollectionAssert.AreEqual(expected[row.Key], row.Payload);
    }

    private static string Key(int i) => $"family/🟢/thread/{i:D6}";
    private static byte[] Value(int seed, int length)
    {
        var value = new byte[length];
        new Random(seed).NextBytes(value);
        return value;
    }
    private static async Task<List<OrderedTreeRecord>> Read(IAsyncEnumerable<OrderedTreeRecord> source)
    {
        var result = new List<OrderedTreeRecord>();
        await foreach (var row in source) result.Add(row);
        return result;
    }
}
