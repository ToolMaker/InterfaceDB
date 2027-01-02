// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;
using InterfaceDB.Engine.Storage.Titan;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

/// <summary>A zero suffix is valid application data. A complete damaged frame must
/// never become a successful empty reopen just because its last bytes are zero.</summary>
[TestClass]
public sealed class AcknowledgedTailTests
{
    private const string Key = "k0";

    [TestMethod]
    [DataRow(407)]
    [DataRow(1280)]
    public async Task Titan_ZeroTailIsNotAnUncommittedWrite(int length)
    {
        using var root = new ScratchDirectory();
        var factory = new BlockStoreFactory();
        var options = new BlockStoreOptions { BlockSize = 4096 };
        await VerifyPages<BlockRecord>(async () => await factory.OpenAsync(root.Path, options),
            Path.Combine(root.Path, "records.idbblocks"), length);
    }

    [TestMethod]
    [DataRow(407)]
    [DataRow(1280)]
    public async Task OrderedTree_ZeroTailIsNotAnUncommittedWrite(int length)
    {
        using var root = new ScratchDirectory();
        var factory = new OrderedTreeStoreFactory();
        await VerifyPages<OrderedTreeRecord>(async () => await factory.OpenAsync(root.Path, new() { LeafBytes = 4096 }),
            Path.Combine(root.Path, "records.idbtree"), length);
    }

    private static async Task VerifyPages<T>(Func<ValueTask<IRecordSession<T>>> open, string path, int length)
    {
        var value = Value(length);
        await using (var writer = await open()) await writer.SaveOwnedAsync(Key, value.ToArray());
        await using (var reader = await open()) CollectionAssert.AreEqual(value, await reader.GetAsync(Key));
        // With a two-byte key and a 407-byte Titan value the last used byte
        // is at offset 512. Only that one byte in the next sector is occupied.
        var bytes = File.ReadAllBytes(path);
        bytes[64 + 80] ^= 1;
        File.WriteAllBytes(path, bytes);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            {
                await using var unexpected = await open();
            });
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        }
    }

    [TestMethod]
    [DataRow(407)]
    [DataRow(1280)]
    public async Task SegmentCore_ZeroTailIsNotAnUncommittedWrite(int length)
    {
        using var root = new ScratchDirectory();
        var value = Value(length);
        await using (var writer = await SegmentCoreStore.OpenAsync(root.Path)) await writer.SaveAsync(Key, value);
        await using (var reader = await SegmentCoreStore.OpenAsync(root.Path))
            CollectionAssert.AreEqual(value, await reader.GetAsync(Key));
        await VerifySegment<ObjectLogCorruptionException>(root.Path, "*.idbseg", value, async () =>
        {
            await using var damaged = await SegmentCoreStore.OpenAsync(root.Path);
            _ = await damaged.GetAsync(Key);
        });
    }

    [TestMethod]
    [DataRow(407)]
    [DataRow(1280)]
    public async Task Atlas_ZeroTailIsNotAnUncommittedWrite(int length)
    {
        using var root = new ScratchDirectory();
        var value = Value(length);
        await using (var writer = await AtlasCoreStore.OpenAsync(root.Path)) await writer.SaveAsync(Key, value);
        await using (var reader = await AtlasCoreStore.OpenAsync(root.Path))
            CollectionAssert.AreEqual(value, await reader.GetAsync(Key));
        await VerifySegment<InvalidDataException>(root.Path, "*.idbag", value, async () =>
        {
            await using var damaged = await AtlasCoreStore.OpenAsync(root.Path);
            _ = await damaged.GetAsync(Key);
        });
    }

    private static async Task VerifySegment<TError>(string root, string pattern, byte[] payload, Func<Task> read)
        where TError : Exception
    {
        var path = Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories)
            .Single(file => File.ReadAllBytes(file).AsSpan().IndexOf(payload) >= 0);
        var bytes = File.ReadAllBytes(path);
        bytes[bytes.AsSpan().IndexOf(payload) + 80] ^= 1;
        File.WriteAllBytes(path, bytes);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await Assert.ThrowsExactlyAsync<TError>(read);
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        }
    }

    private static byte[] Value(int length)
    {
        var payload = new byte[length];
        if (length == 407) payload.AsSpan(..^1).Fill(0x51);
        return payload;
    }
}
