// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Development.Tests.Shared;
using InterfaceDB.Engine.Storage.Resident;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ControlledFlush = InterfaceDB.Development.Tests.Storage.Blocks.SharedFlushTests.ControlledFlush;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

public sealed partial class ResidentSessionTests
{
    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task InlineValuesAvoidDiskAndReferencesRetainTheRightPhysicalVersion(bool tree)
    {
        using var path = new ScratchDirectory();
        var probe = new WindowProbe();
        var options = new ResidentOptions { MaximumResidentBytes = 22, PayloadPolicy = new InlinePayloads(2) };
        var large = Enumerable.Repeat((byte)7, 20_000).ToArray();
        await using (var store = await Open(tree, path.Path, options, reader: probe))
        {
            await store.SaveOwnedAsync("a", [1, 2]);
            using var early = store.OpenReadSnapshot();
            await store.SaveOwnedAsync("b", large);
            Assert.AreEqual(20L, store.Statistics.EncodedBytes);
            Assert.AreEqual(1, store.Statistics.ReferencedRecords);
            var calls = probe.Calls;
            CollectionAssert.AreEqual(new byte[] { 1, 2 }, await store.GetAsync("a"));
            Assert.AreEqual(calls, probe.Calls);
            CollectionAssert.AreEqual(large, await store.GetAsync("b"));
            Assert.IsGreaterThan(calls, probe.Calls);
            using var before = store.OpenReadSnapshot();
            Assert.IsTrue(before.FitsReadWindow(["b", "a"], 20_020, default));
            Assert.IsFalse(before.FitsReadWindow(["b", "a"], 20_019, default));
            Assert.IsFalse(before.FitsReadWindow(["b", "b"], 40_017, default));
            await using (var edit = await store.BeginBatchAsync())
            {
                await edit.SaveOwnedAsync("a", Enumerable.Repeat((byte)6, 70_000).ToArray());
                await edit.SaveOwnedAsync("b", [4]);
                await edit.CommitAsync();
            }
            using var swapped = store.OpenReadSnapshot();
            Assert.AreEqual(19L, store.Statistics.EncodedBytes);
            Assert.IsTrue(await store.DeleteAsync("b"));
            Assert.IsTrue(await store.DeleteAsync("a"));
            await store.SaveOwnedAsync("b", [5]);
            Assert.IsNull(await early.GetAsync("b"));
            CollectionAssert.AreEqual(new byte[] { 1, 2 }, await early.GetAsync("a"));
            var oldRows = await before.ReadManyAsync(["b", "a", "b", "absent"]);
            Assert.HasCount(2, oldRows);
            CollectionAssert.AreEqual(large, oldRows.Single(x => x.Key == "b").Payload);
            CollectionAssert.AreEqual(new byte[] { 1, 2 }, oldRows.Single(x => x.Key == "a").Payload);
            oldRows[0].Payload[0] = 99;
            CollectionAssert.AreEqual(large, await before.GetAsync("b"));
            Assert.HasCount(70_000, (await swapped.GetAsync("a"))!);
            CollectionAssert.AreEqual(new byte[] { 4 }, await swapped.GetAsync("b"));
            Assert.IsNull(await store.GetAsync("a"));
            CollectionAssert.AreEqual(new byte[] { 5 }, await store.GetAsync("b"));
            await store.SaveOwnedAsync("a", new byte[32_768]);
        }

        await Assert.ThrowsAsync<ResidentAdmissionException>(async () =>
        {
            await using var tooSmall = await Open(tree, path.Path, options with { PayloadPolicy = null });
        });
        await using var reopened = await Open(tree, path.Path, options);
        Assert.AreEqual(19L, reopened.Statistics.EncodedBytes);
        Assert.AreEqual(1, reopened.Statistics.ReferencedRecords);
        Assert.HasCount(32_768, (await reopened.GetAsync("a"))!);
        CollectionAssert.AreEqual(new byte[] { 5 }, await reopened.GetAsync("b"));
        var inventory = await reopened.GetKeyInventoryAsync();
        Assert.AreEqual(32_768, inventory.MaximumFrameBytes);
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task InlineLongRecordViewDoesNotWaitForPausedReplacement(bool tree)
    {
        using var path = new ScratchDirectory();
        using var files = new ControlledFlush();
        await using var store = await Open(tree, path.Path, new() { PayloadPolicy = new InlinePayloads(1) }, files);
        await store.SaveOwnedAsync("value", new byte[130_000]);
        files.Arm();
        var write = Task.Run(async () => await store.SaveOwnedAsync("value", [42]));
        await files.InFlight.Task.WaitAsync(Deadline);
        try
        {
            using var view = store.OpenReadSnapshot();
            Assert.HasCount(130_000, (await view.GetAsync("value").AsTask().WaitAsync(Deadline))!);
            Assert.IsFalse(write.IsCompleted);
            files.Release.Set();
            await write.WaitAsync(Deadline);
            Assert.AreEqual(0, store.Statistics.ReferencedRecords);
            Assert.HasCount(130_000, (await view.GetAsync("value"))!);
            CollectionAssert.AreEqual(new byte[] { 42 }, await store.GetAsync("value"));
        }
        finally { files.Release.Set(); }
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task InlineReferencesScanThroughProtectedReaderEvenWhenAllRowsAreOnDisk(bool tree)
    {
        using var path = new ScratchDirectory();
        await RecordSessionContract.VerifyAsync<ResidentRecord>(
            async () => await Open(tree, path.Path, new() { PayloadPolicy = new InlinePayloads(0) }),
            r => r.Key, r => r.Payload);
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task RecoverySkipsTheSecondOverflowReadButStillRejectsDamagedBytes(bool tree)
    {
        using var path = new ScratchDirectory();
        var placement = new ResidentOptions { PayloadPolicy = new InlinePayloads(64) };
        var bytes = new byte[200_000];
        new Random(331).NextBytes(bytes);
        await using (var writer = await Open(tree, path.Path))
            await writer.SaveOwnedAsync("large", (byte[])bytes.Clone());

        var full = new WindowProbe();
        await using (var loaded = await Open(tree, path.Path, reader: full))
        {
            var count = full.Calls;
            CollectionAssert.AreEqual(bytes, await loaded.GetAsync("large"));
            Assert.AreEqual(count, full.Calls);
        }

        var partial = new WindowProbe();
        await using (var indexed = await Open(tree, path.Path, placement, reader: partial))
        {
            Assert.IsLessThan(full.Calls, partial.Calls);
            Assert.AreEqual(1, indexed.Statistics.ReferencedRecords);
            var count = partial.Calls;
            Assert.AreEqual(200_000, (await indexed.GetKeyInventoryAsync()).MaximumFrameBytes);
            Assert.AreEqual(count, partial.Calls);
            CollectionAssert.AreEqual(bytes, await indexed.GetAsync("large"));
            Assert.IsGreaterThan(count, partial.Calls);
        }

        var file = Path.Combine(path.Path, tree ? "records.idbtree" : "records.idbblocks");
        var image = await File.ReadAllBytesAsync(file);
        var position = image.AsSpan().IndexOf(bytes.AsSpan(0, 64));
        Assert.IsGreaterThan(0, position);
        image[position] ^= 0x55;
        await File.WriteAllBytesAsync(file, image);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await using var failed = await Open(tree, path.Path, placement);
        });
        CollectionAssert.AreEqual(image, await File.ReadAllBytesAsync(file));
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task FailedPhysicalReadStopsAllViewsUntilReopen(bool tree)
    {
        using var path = new ScratchDirectory();
        var placement = new ResidentOptions { PayloadPolicy = new InlinePayloads(64) };
        var probe = new WindowProbe();
        await using (var session = await Open(tree, path.Path, placement, reader: probe))
        {
            await session.SaveOwnedAsync("small", [4]);
            using var before = session.OpenReadSnapshot();
            await session.SaveOwnedAsync("large", new byte[128_000]);
            probe.ShortRead = true;
            await Assert.ThrowsAsync<InvalidDataException>(() => session.GetAsync("large").AsTask());
            await Assert.ThrowsAsync<IOException>(() => before.GetAsync("small").AsTask());
            await Assert.ThrowsAsync<IOException>(() => session.ContainsKeyAsync("small").AsTask());
            await Assert.ThrowsAsync<IOException>(() => session.SaveOwnedAsync("other", [1]).AsTask());
        }
        await using var reopened = await Open(tree, path.Path, placement);
        Assert.HasCount(128_000, (await reopened.GetAsync("large"))!);
        Assert.AreEqual(2, await reopened.CountAsync());
    }
}
