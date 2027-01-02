// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;
using InterfaceDB.Engine.Storage.SegmentCore.Sessions;

namespace InterfaceDB.Networking.Tcp.Search;

/// <summary>
/// A dedicated local SegmentCore log for derived search indexes. One writer, bounded
/// live keys, no record serializer, application notifications or secondary indexes.
/// Keep it separate from the authoritative database. Dispose after all borrowing hosts.
/// </summary>
public sealed class SegmentCoreSearchIndexStore : ITcpSearchIndexStore, IAsyncDisposable
{
    private const string Prefix = "idb-index-v1-";
    private const int SegmentBytes = 64 * 1024 * 1024;
    private static readonly SegmentCoreCompactionOptions Compaction = new()
    {
        Mode = SegmentCoreCompactionMode.IndependentOutput
    };
    private readonly ISegmentCoreSession _session;
    private readonly long _maintenanceIntervalBytes;
    private readonly int _maximumPartitions;
    private readonly Queue<string> _slots;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private long _sinceMaintenance;

    private SegmentCoreSearchIndexStore(ISegmentCoreSession session, int maximumPartitions,
        IReadOnlyList<string> keys, long maintenanceIntervalBytes)
    {
        _session = session;
        _maximumPartitions = maximumPartitions;
        _slots = new(keys);
        _maintenanceIntervalBytes = maintenanceIntervalBytes;
        // A series of short-lived hosts must not postpone reclamation indefinitely.
        // Check metadata on the first write after reopening, never on a read-only startup.
        _sinceMaintenance = keys.Count == 0 ? 0 : maintenanceIntervalBytes;
    }

    /// <summary>Opens the dedicated idb-search-checkpoints-v1 directory below the given local cache root.
    /// The capacity is shared by all aliases using this instance. The maintenance interval
    /// controls when the background writer checks for obsolete segments (default 64 MiB).</summary>
    public static ValueTask<SegmentCoreSearchIndexStore> OpenAsync(string directory,
        int maximumPartitions = 32, long maintenanceIntervalBytes = SegmentBytes, CancellationToken cancellationToken = default) =>
        OpenAsync(directory, maximumPartitions, maintenanceIntervalBytes, SegmentCoreSessionFactory.Instance, cancellationToken);

    internal static async ValueTask<SegmentCoreSearchIndexStore> OpenAsync(string directory, int maximumPartitions,
        long maintenanceIntervalBytes, IStorageSessionFactory<SegmentCoreOptions, ISegmentCoreSession> factory, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (maximumPartitions is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(maximumPartitions));
        if (maintenanceIntervalBytes is < 1024 * 1024 or > 1024L * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(maintenanceIntervalBytes));
        var root = Path.Combine(Path.GetFullPath(directory), "idb-search-checkpoints-v1");
        var session = await factory.OpenAsync(root, new()
        {
            // Online compaction requires the mutation WAL and two recoverable checkpoints.
            TransactionProtocol = SegmentCoreTransactionProtocol.MutationWriteAheadLog,
            CheckpointGenerationsToKeep = 2,
            LogOptions = new()
            {
                StripeCount = 1,
                MaxSegmentBytes = SegmentBytes,
                DurabilityStrategy = ObjectLogDurabilityStrategy.ExplicitFlush
            }
        }, token).ConfigureAwait(false);
        try
        {
            var keys = await session.GetKeysSnapshotAsync(token).ConfigureAwait(false);
            if (keys.Any(key => !key.StartsWith(Prefix, StringComparison.Ordinal) || !IsFingerprint(key.AsSpan(Prefix.Length))))
                throw new InvalidDataException("The directory is not a dedicated InterfaceDB search index store.");
            if (keys.Count > maximumPartitions)
                throw new InvalidOperationException("The existing index store exceeds the configured partition limit. Use another cache root or increase the limit.");
            return new(session, maximumPartitions, keys, maintenanceIntervalBytes);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static bool IsFingerprint(ReadOnlySpan<char> value) =>
        value.Length == 64 && value.IndexOfAnyExcept("0123456789ABCDEF") < 0;

    private static string PhysicalKey(string key) => IsFingerprint(key) ? Prefix + key
        : throw new ArgumentException("Expected an opaque index fingerprint.", nameof(key));

    public ValueTask<byte[]?> ReadAsync(string key, CancellationToken cancellationToken) =>
        _session.GetAsync(PhysicalKey(key), cancellationToken);

    public async ValueTask WriteAsync(string key, byte[] encryptedCheckpoint, CancellationToken cancellationToken)
    {
        var physical = PhysicalKey(key);
        ArgumentNullException.ThrowIfNull(encryptedCheckpoint);
        if (encryptedCheckpoint.Length is 0 or >= SegmentBytes) throw new ArgumentOutOfRangeException(nameof(encryptedCheckpoint));
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var exists = await _session.ContainsKeyAsync(physical, cancellationToken).ConfigureAwait(false);
            if (!exists && _slots.Count == _maximumPartitions)
            {
                await using var batch = await _session.BeginBatchAsync(cancellationToken).ConfigureAwait(false);
                await batch.DeleteAsync(_slots.Peek(), cancellationToken).ConfigureAwait(false);
                await batch.SaveOwnedAsync(physical, encryptedCheckpoint, cancellationToken).ConfigureAwait(false);
                await batch.CommitAsync(cancellationToken).ConfigureAwait(false);
                _slots.Dequeue();
            }
            else
            {
                await _session.SaveOwnedAsync(physical, encryptedCheckpoint, cancellationToken).ConfigureAwait(false);
            }
            if (!exists) _slots.Enqueue(physical);
            _sinceMaintenance += encryptedCheckpoint.Length;
            if (_sinceMaintenance >= _maintenanceIntervalBytes)
            {
                _sinceMaintenance = 0;
                var estimate = await _session.GetCompactionEstimateAsync(Compaction, cancellationToken).ConfigureAwait(false);
                if (estimate.HasWorkingSpace && estimate.ReclaimableBytes >= Compaction.Selection.MinimumReclaimableBytes)
                    await _session.CompactAsync(Compaction, cancellationToken).ConfigureAwait(false);
                else if (estimate.HasWorkingSpace)
                    await _session.CheckpointAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally { _writer.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        try { await _session.DisposeAsync().ConfigureAwait(false); }
        finally { _writer.Dispose(); }
    }
}
