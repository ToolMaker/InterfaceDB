// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files.Contracts;

namespace InterfaceDB.Engine.Storage.Records;

public readonly record struct CompactionResult(int Records, long OriginalBytes, long FinalBytes, bool Replaced);

/// <summary>Explicit exclusive maintenance on a closed experimental store directory.</summary>
public interface IOfflineCompactor<in TOptions>
{
    ValueTask<CompactionResult> CompactAsync(string directory, TOptions options, CancellationToken cancellationToken = default);
}

internal static class OfflineCompaction
{
    // Never reserialize a domain object or republish an application notification.
    // Repacking is deliberately offline so old snapshots cannot outlive the file.
    internal static async ValueTask<CompactionResult> RunAsync<TRecord>(string directory, string fileName,
        string lockName, int headerBytes, IDurableFileSystem files, ISegmentWindowReader reader,
        int maximumBatchRecords, int maximumBatchBytes, int maximumKeyBytes,
        Func<StoreFile, CancellationToken, IRecordSession<TRecord>> attach,
        Func<TRecord, (string Key, byte[] Bytes)> unpack, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var sourceFile = StoreFile.Open(directory, fileName, lockName, null, files, reader);
        await using var source = attach(sourceFile, token);
        var original = sourceFile.Length;
        var inventory = await source.GetKeyInventoryAsync(token).ConfigureAwait(false);
        var sorted = inventory.Keys.Order(StringComparer.Ordinal).ToArray();
        var window = Math.Min(Math.Min(1_024, maximumBatchRecords),
            (maximumBatchBytes - 4) / (8 + maximumKeyBytes + inventory.MaximumFrameBytes));
        if (window < 1) throw new InvalidDataException("The current limits cannot hold an existing record.");

        var path = sourceFile.PathName + ".pack-" + Guid.NewGuid().ToString("N");
        var owned = false;
        try
        {
            using (var candidate = sourceFile.CreateCandidate(path, headerBytes, token))
            {
                owned = true;
                await using var destination = attach(candidate, token);
                foreach (var keys in sorted.Chunk(window))
                {
                    var records = await source.ReadManyAsync(keys, token).ConfigureAwait(false);
                    if (records.Count != keys.Length) throw new InvalidDataException("Source inventory changed during compaction.");
                    await using var batch = await destination.BeginBatchAsync(token).ConfigureAwait(false);
                    foreach (var row in records)
                    {
                        var (key, bytes) = unpack(row);
                        await batch.SaveOwnedAsync(key, bytes, token).ConfigureAwait(false);
                    }
                    await batch.CommitAsync(token).ConfigureAwait(false);
                }
            }

            long packed;
            using (var verifyFile = sourceFile.OpenCandidate(path))
            {
                await using var verify = attach(verifyFile, token);
                packed = verifyFile.Length;
                if (await verify.CountAsync(token).ConfigureAwait(false) != sorted.Length)
                    throw new InvalidDataException("Compaction changed the number of records.");
                // Reuse each page across a window of keys. Keep at most 4 MiB
                // of logical payload per side, or one larger record. Physical
                // order can differ, so compare by exact key and reject duplicates.
                var compareWindow = Math.Min(window, Math.Max(1, (4 * 1024 * 1024) /
                    (8 + maximumKeyBytes + inventory.MaximumFrameBytes)));
                var expected = new Dictionary<string, byte[]?>(Math.Min(compareWindow, sorted.Length), StringComparer.Ordinal);
                foreach (var keys in sorted.Chunk(compareWindow))
                {
                    foreach (var key in keys) expected.Add(key, null);
                    var originalRows = await source.ReadManyAsync(keys, token).ConfigureAwait(false);
                    var packedRows = await verify.ReadManyAsync(keys, token).ConfigureAwait(false);
                    if (originalRows.Count != keys.Length || packedRows.Count != keys.Length)
                        throw new InvalidDataException("Missing records during compaction verification.");
                    foreach (var row in originalRows)
                    {
                        var (key, bytes) = unpack(row);
                        if (!expected.TryGetValue(key, out var found) || found is not null)
                            throw new InvalidDataException("Unexpected source key during compaction verification.");
                        expected[key] = bytes;
                    }
                    foreach (var row in packedRows)
                    {
                        token.ThrowIfCancellationRequested();
                        var (key, bytes) = unpack(row);
                        if (!expected.Remove(key, out var previous) || previous is null || !bytes.AsSpan().SequenceEqual(previous))
                            throw new InvalidDataException("Compaction verification failed.");
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            if (packed >= original) return new(sorted.Length, original, original, false);
            sourceFile.ReplaceWith(path);
            owned = false;
            return new(sorted.Length, original, packed, true);
        }
        finally
        {
            // There is never a wildcard cleanup or traversal. Interrupted staging
            // files have no authority and are ignored when opening a store.
            if (owned && File.Exists(path)) File.Delete(path);
        }
    }
}
