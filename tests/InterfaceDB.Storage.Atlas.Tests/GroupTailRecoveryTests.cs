// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.Atlas.Internal;

namespace InterfaceDB.Development.Tests.Storage.Atlas;

[TestClass]
public sealed class GroupTailRecoveryTests
{
    private const string Key = "prior";

    private static async Task<string> WritePriorAsync(string root, bool checkpoint = false)
    {
        await using (var store = await AtlasCoreStore.OpenAsync(root))
        {
            await store.SaveAsync(Key, new byte[] { 8, 0, 0 });
            if (checkpoint) await store.CheckpointAsync();
        }
        return Directory.EnumerateFiles(root, "segment-*.idbag", SearchOption.AllDirectories)
            .Single(path => new FileInfo(path).Length > AtlasGroupLogFormat.SegmentHeaderBytes);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(AtlasGroupLogFormat.FrameHeaderBytes - 1)]
    [DataRow(AtlasGroupLogFormat.FrameHeaderBytes)]
    [DataRow(AtlasGroupLogFormat.FrameHeaderBytes + 4)]
    [DataRow(-1)]
    public async Task ShortFinalWriteOnlyRemovesTheUnfinishedBytes(int length)
    {
        using var folder = new HybridPartitionTests.Temp();
        var path = await WritePriorAsync(folder.Path);
        var good = File.ReadAllBytes(path);
        using var next = AtlasGroupLogFormat.CreateFrame(AtlasGroupRecordKind.Put, 2, 1, Key, new byte[256]);
        using (var f = File.Open(path, FileMode.Append))
            f.Write(next.ReadOnlySpan[..(length < 0 ? next.Length - 1 : length)]);

        await using (var recovered = await AtlasCoreStore.OpenAsync(folder.Path))
            CollectionAssert.AreEqual(new byte[] { 8, 0, 0 }, await recovered.GetAsync(Key));
        CollectionAssert.AreEqual(good, File.ReadAllBytes(path));
        await using (var writer = await AtlasCoreStore.OpenAsync(folder.Path))
            await writer.SaveAsync(Key, new byte[] { 12 });
        await using var after = await AtlasCoreStore.OpenAsync(folder.Path);
        CollectionAssert.AreEqual(new byte[] { 12 }, await after.GetAsync(Key));
    }

    [TestMethod]
    [DataRow("header")]
    [DataRow("length")]
    [DataRow("payload")]
    [DataRow("footer")]
    [DataRow("checkpoint")]
    [DataRow("sequence")]
    [DataRow("interior")]
    public async Task DamageDoesNotTruncateTheGroupOrRestoreAStaleValue(string scenario)
    {
        using var folder = new HybridPartitionTests.Temp();
        var path = await WritePriorAsync(folder.Path, scenario == "checkpoint");
        var bytes = File.ReadAllBytes(path);
        const int start = AtlasGroupLogFormat.SegmentHeaderBytes;
        switch (scenario)
        {
            case "header": bytes[start] ^= 1; break;
            case "length": bytes[start + 8] ^= 0x20; break;
            case "payload":
            case "checkpoint": bytes[start + AtlasGroupLogFormat.FrameHeaderBytes + Key.Length] ^= 1; break;
            case "footer": bytes[^1] ^= 1; break;
            case "sequence":
                using (var frame = AtlasGroupLogFormat.CreateFrame(AtlasGroupRecordKind.Put, 5, 1, Key, [3]))
                    bytes = [.. bytes, .. frame.ReadOnlySpan];
                break;
            case "interior":
                // A short frame cannot justify cutting off a subsequent complete one.
                using (var shortFrame = AtlasGroupLogFormat.CreateFrame(AtlasGroupRecordKind.Put, 2, 1, Key, new byte[1024]))
                using (var later = AtlasGroupLogFormat.CreateFrame(AtlasGroupRecordKind.Put, 3, 1, Key, [4]))
                    bytes = [.. bytes, .. shortFrame.ReadOnlySpan[..AtlasGroupLogFormat.FrameHeaderBytes], .. later.ReadOnlySpan];
                break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        File.WriteAllBytes(path, bytes);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            {
                await using var reopened = await AtlasCoreStore.OpenAsync(folder.Path);
                _ = await reopened.GetAsync(Key); // A checkpoint may defer verification to the protected read.
            });
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        }
    }
}
