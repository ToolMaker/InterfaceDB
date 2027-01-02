// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Segments;
using InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.SegmentCore;

internal sealed record TransactionWalMutation(
    SegmentCorePendingMutation Mutation,
    StripedObjectLogRecordAddress PreparedAddress);

internal sealed record TransactionWalCommit(
    long TransactionId,
    long CommitSequence,
    IReadOnlyList<TransactionWalMutation> Mutations);

internal sealed class TransactionWalSnapshot
{
    private readonly IReadOnlyDictionary<long, TransactionWalCommit> _commits;

    public TransactionWalSnapshot(long baseTransactionId, IReadOnlyList<TransactionWalCommit> commits)
    {
        BaseTransactionId = baseTransactionId;
        // ReleaseRecoveryPayloads clears the input. Take one owned snapshot
        // and build the index and high-water mark in that same pass.
        var ordered = new TransactionWalCommit[commits.Count];
        var lookup = new Dictionary<long, TransactionWalCommit>(ordered.Length);
        var highest = baseTransactionId;
        var sorted = true;
        for (int i = 0; i < ordered.Length; i++)
        {
            var commit = ordered[i] = commits[i];
            lookup.Add(commit.TransactionId, commit);
            highest = Math.Max(highest, commit.TransactionId);
            if (i > 0 && commit.CommitSequence < ordered[i - 1].CommitSequence)
                sorted = false;
        }
        // The journal is normally in commit order. Keep the stable ordering
        // used by recovery for imported snapshots that are out of sequence.
        Commits = sorted ? ordered : ordered.OrderBy(static c => c.CommitSequence).ToArray();
        _commits = lookup;
        HighestTransactionId = highest;
    }

    public long BaseTransactionId { get; }

    public IReadOnlyList<TransactionWalCommit> Commits { get; }

    public long HighestTransactionId { get; }

    public bool IsCommitted(long transactionId) => _commits.ContainsKey(transactionId);

    public bool TryGetCommit(long transactionId, out TransactionWalCommit commit) =>
        _commits.TryGetValue(transactionId, out commit!);

    public IEnumerable<TransactionWalCommit> After(long transactionWatermark) =>
        Commits.Where(commit => commit.TransactionId > transactionWatermark);
}

internal sealed class TransactionWriteAheadLog : IAsyncDisposable
{
    internal const int FileHeaderSize = 64;
    private const int FileHeaderBytes = FileHeaderSize;
    private const int HeaderBytes = 64;
    private const int MutationHeaderBytes = 56;
    private const int FooterBytes = 24;
    private const int Alignment = 8;
    private const int FormatVersion = 1;
    private const int FileFormatVersion = 1;
    internal const int MaximumMutations = 10_000_000;
    private const uint FooterMagic = 0x57425449;
    private const uint CommitMarker = 0xC07A17ED;
    private const string DirectoryName = "transactions";
    private const string FileName = "mutation-wal.idbwal";
    private const int RecoveryBoundaryBytes = 144;
    private const int RecoveryBoundaryFormatVersion = 1;
    private const int PrefixHashBufferBytes = 1024 * 1024;
    private static ReadOnlySpan<byte> Magic => "IDBTWA01"u8;
    private static ReadOnlySpan<byte> FileMagic => "IDBTWLF1"u8;
    private static ReadOnlySpan<byte> RecoveryBoundaryMagic => "IDBWBD01"u8;

    private readonly IDurableFileSystem _durableFileSystem;
    private readonly bool _writeThrough;
    private readonly string _path;
    private SafeFileHandle _handle;
    private readonly JournalCommitOutput _output = new();

    internal bool ConfigureOutput(StorageWriteOptions writes) =>
        _output.Open(_durableFileSystem, _path, _handle, writes, _writeThrough);

    internal async ValueTask FlushCommitsAsync(CancellationToken token)
    {
        await _appendGate.WaitAsync(token).ConfigureAwait(false);
        try { _output.Flush(_handle); }
        finally { _appendGate.Release(); }
    }
    private readonly SemaphoreSlim _appendGate = new(1, 1);
    private readonly Channel<PendingWalCommit> _commitQueue;
    private readonly Task _commitWorker;
    private readonly TimeSpan _groupCommitDelay;
    private readonly int _maximumGroupCommitRecords;
    private readonly int _maximumGroupCommitBytes;
    private readonly List<TransactionWalCommit> _recoveryCommits;
    private readonly HashSet<long> _committedTransactionIds;
    private readonly List<WalRecordLocation> _recordLocations;
    private long _nextOffset;
    private PreparedJournal? Layout { get; init; }
    private long _generation;
    private long _baseTransactionId;
    private long _baseCommitSequence;
    private long _recoveryBaseTransactionId;
    private long _recoveryBoundaryOffset;
    private long _recoveryPriorTransactionId;
    private long _recoveryPriorCommitSequence;
    private long _recoveryPriorRecordOffset;
    private int _recoveryPriorRecordLength;
    private long _highestTransactionId;
    private long _highestDurableTransactionId;
    private long _highestCommitSequence;
    private int _faulted;
    private int _disposed;

    private TransactionWriteAheadLog(
        IDurableFileSystem durableFileSystem,
        bool writeThrough,
        string path,
        SafeFileHandle handle,
        List<TransactionWalCommit> commits,
        List<WalRecordLocation> recordLocations,
        long nextOffset,
        long generation,
        long baseTransactionId,
        long baseCommitSequence,
        long recoveryBaseTransactionId,
        long highestObservedCommitSequence,
        long recoveryBoundaryOffset,
        long recoveryPriorTransactionId,
        long recoveryPriorCommitSequence,
        long recoveryPriorRecordOffset,
        int recoveryPriorRecordLength,
        TimeSpan groupCommitDelay,
        int maximumGroupCommitRecords,
        int maximumGroupCommitBytes)
    {
        _durableFileSystem = durableFileSystem;
        _writeThrough = writeThrough;
        _path = path;
        _handle = handle;
        _recoveryCommits = commits;
        _committedTransactionIds = commits.Select(static commit => commit.TransactionId).ToHashSet();
        _recordLocations = recordLocations;
        _nextOffset = nextOffset;
        _generation = generation;
        _baseTransactionId = baseTransactionId;
        _baseCommitSequence = baseCommitSequence;
        _recoveryBaseTransactionId = recoveryBaseTransactionId;
        _recoveryBoundaryOffset = recoveryBoundaryOffset;
        _recoveryPriorTransactionId = recoveryPriorTransactionId;
        _recoveryPriorCommitSequence = recoveryPriorCommitSequence;
        _recoveryPriorRecordOffset = recoveryPriorRecordOffset;
        _recoveryPriorRecordLength = recoveryPriorRecordLength;
        _groupCommitDelay = groupCommitDelay;
        _maximumGroupCommitRecords = maximumGroupCommitRecords;
        _maximumGroupCommitBytes = maximumGroupCommitBytes;
        _commitQueue = Channel.CreateUnbounded<PendingWalCommit>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        _highestTransactionId = commits
            .Select(static commit => commit.TransactionId)
            .Append(recoveryBaseTransactionId)
            .Max();
        _highestDurableTransactionId = _highestTransactionId;
        _highestCommitSequence = commits
            .Select(static commit => commit.CommitSequence)
            .Append(highestObservedCommitSequence)
            .Max();
        _commitWorker = RunCommitWorkerAsync();
    }

    public long HighestDurableCommittedTransactionId => Volatile.Read(ref _highestDurableTransactionId);

    internal long RecoveryPrefixBytesSkipped => Math.Max(
        0,
        Volatile.Read(ref _recoveryBoundaryOffset) - FileHeaderBytes);

    public static ValueTask<TransactionWriteAheadLog> OpenExistingAsync(
        string rootDirectory,
        ObjectLogDurabilityStrategy durabilityStrategy,
        TimeSpan groupCommitDelay,
        int maximumGroupCommitRecords,
        int maximumGroupCommitBytes,
        IDurableFileSystem durableFileSystem,
        long checkpointGeneration = 0,
        long checkpointTransactionWatermark = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentNullException.ThrowIfNull(durableFileSystem);
        cancellationToken.ThrowIfCancellationRequested();
        if (groupCommitDelay < TimeSpan.Zero || groupCommitDelay > TimeSpan.FromMilliseconds(100))
        {
            throw new ArgumentOutOfRangeException(nameof(groupCommitDelay));
        }

        if (maximumGroupCommitRecords is < 1 or > 16_384)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumGroupCommitRecords));
        }

        if (maximumGroupCommitBytes is < 4 * 1024 or > ObjectLogFormat.MaximumFrameBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumGroupCommitBytes));
        }
        if (checkpointGeneration < 0 || checkpointTransactionWatermark < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(checkpointGeneration));
        }

        var path = Path.Combine(Path.GetFullPath(rootDirectory), DirectoryName, FileName);
        var recovery = Recover(
            path,
            durableFileSystem,
            checkpointGeneration,
            checkpointTransactionWatermark);
        var writeThrough = durabilityStrategy == ObjectLogDurabilityStrategy.WriteThrough;
        var handle = OpenWalHandle(path, writeThrough);
        return ValueTask.FromResult(new TransactionWriteAheadLog(
            durableFileSystem,
            writeThrough,
            path,
            handle,
            recovery.Commits,
            recovery.RecordLocations,
            recovery.ValidLength,
            recovery.Generation,
            recovery.BaseTransactionId,
            recovery.BaseCommitSequence,
            recovery.RecoveryBaseTransactionId,
            recovery.HighestObservedCommitSequence,
            recovery.RecoveryBoundaryOffset,
            recovery.RecoveryPriorTransactionId,
            recovery.RecoveryPriorCommitSequence,
            recovery.RecoveryPriorRecordOffset,
            recovery.RecoveryPriorRecordLength,
            groupCommitDelay,
            maximumGroupCommitRecords,
            maximumGroupCommitBytes) { Layout = recovery.Layout });
    }

    public TransactionWalSnapshot CreateRecoverySnapshot() => new(
        Volatile.Read(ref _recoveryBaseTransactionId),
        _recoveryCommits);

    public void ReleaseRecoveryPayloads() => _recoveryCommits.Clear();

    public long ReserveTransactionId()
    {
        ThrowIfUnavailable();
        return Interlocked.Increment(ref _highestTransactionId);
    }

    public void AdvanceTransactionIdPast(long observedTransactionId)
    {
        var current = Volatile.Read(ref _highestTransactionId);
        while (observedTransactionId > current)
        {
            var prior = Interlocked.CompareExchange(
                ref _highestTransactionId,
                observedTransactionId,
                current);
            if (prior == current)
            {
                return;
            }

            current = prior;
        }
    }

    public ValueTask AppendCommitAsync(
        long transactionId,
        IReadOnlyList<SegmentCorePendingMutation> mutations,
        IReadOnlyList<StripedObjectLogRecordAddress> preparedAddresses,
        CancellationToken cancellationToken = default)
    {
        if (transactionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionId));
        }

        ArgumentNullException.ThrowIfNull(mutations);
        ArgumentNullException.ThrowIfNull(preparedAddresses);
        if (mutations.Count is <= 0 or > MaximumMutations)
        {
            throw new ArgumentOutOfRangeException(nameof(mutations));
        }

        if (preparedAddresses.Count != mutations.Count)
        {
            throw new ArgumentException(
                "The prepared-address count must match the mutation count.",
                nameof(preparedAddresses));
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask(EnqueueCommit(transactionId, mutations, preparedAddresses));
    }

    internal Task EnqueueCommit(
        long transactionId,
        IReadOnlyList<SegmentCorePendingMutation> mutations,
        IReadOnlyList<StripedObjectLogRecordAddress> preparedAddresses)
    {
        ThrowIfUnavailable();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingWalCommit(
            transactionId,
            mutations,
            preparedAddresses,
            completion);
        if (!_commitQueue.Writer.TryWrite(pending))
        {
            return Task.FromException(
                new InvalidOperationException("The mutation WAL commit queue is no longer accepting work."));
        }

        return completion.Task;
    }

    private async Task RunCommitWorkerAsync()
    {
        var batch = new List<PendingWalCommit>(_maximumGroupCommitRecords);
        try
        {
            while (await _commitQueue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                batch.Clear();
                if (!_commitQueue.Reader.TryRead(out var first))
                {
                    continue;
                }

                batch.Add(first);
                if (_groupCommitDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_groupCommitDelay).ConfigureAwait(false);
                }
                else
                {
                    await Task.Yield();
                }

                while (batch.Count < _maximumGroupCommitRecords
                       && _commitQueue.Reader.TryRead(out var pending))
                {
                    batch.Add(pending);
                }

                await PersistCommitBatchAsync(batch).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            Volatile.Write(ref _faulted, 1);
            foreach (var pending in batch)
            {
                pending.Completion.TrySetException(exception);
            }

            while (_commitQueue.Reader.TryRead(out var pending))
            {
                pending.Completion.TrySetException(exception);
            }

            _commitQueue.Writer.TryComplete(exception);
        }
    }

    private async ValueTask PersistCommitBatchAsync(IReadOnlyList<PendingWalCommit> batch)
    {
        await _appendGate.WaitAsync().ConfigureAwait(false);
        var payloadLengths = new int[batch.Count];
        var locations = new WalRecordLocation[batch.Count];
        try
        {
            ThrowIfUnavailable();
            var sequence = _highestCommitSequence;
            var offset = _nextOffset;
            for (var index = 0; index < batch.Count; index++)
            {
                var pending = batch[index];
                if (_committedTransactionIds.Contains(pending.TransactionId))
                {
                    throw new InvalidOperationException(
                        $"Transaction {pending.TransactionId:N0} is already committed.");
                }

                sequence = checked(sequence + 1);
                var recordLength = GetRecordLength(
                    pending.Mutations,
                    pending.PreparedAddresses,
                    out payloadLengths[index]);
                locations[index] = new WalRecordLocation(
                    pending.TransactionId,
                    sequence,
                    offset,
                    recordLength);
                offset = checked(offset + recordLength);
            }

            Layout?.EnsureSpace(_handle, _durableFileSystem, _nextOffset, offset - _nextOffset);
            for (var first = 0; first < batch.Count;)
            {
                var end = first + 1;
                var length = locations[first].RecordLength;
                while (end < batch.Count && (long)length + locations[end].RecordLength <= _maximumGroupCommitBytes)
                {
                    length += locations[end++].RecordLength;
                }

                var buffer = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    var destination = buffer.AsMemory(0, length);
                    var cursor = 0;
                    for (var index = first; index < end; index++)
                    {
                        var pending = batch[index];
                        var location = locations[index];
                        WriteRecord(destination.Span.Slice(cursor, location.RecordLength),
                            payloadLengths[index], pending.TransactionId, location.CommitSequence,
                            pending.Mutations, pending.PreparedAddresses);
                        cursor += location.RecordLength;
                    }

                    var started = StoragePhaseTrace.Start();
                    await _output.WriteAsync(
                        _handle,
                        destination,
                        locations[first].Offset,
                        CancellationToken.None).ConfigureAwait(false);
                    StoragePhaseTrace.Written(StorageLog.SegmentMutationWal, length, started, _writeThrough);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: false);
                }

                first = end;
            }

            _output.Complete(_handle, _durableFileSystem, StorageLog.SegmentMutationWal, Layout is null && _writeThrough);

            for (var index = 0; index < batch.Count; index++)
            {
                var pending = batch[index];
                var location = locations[index];
                _committedTransactionIds.Add(pending.TransactionId);
                _recordLocations.Add(location);
                Volatile.Write(ref _highestDurableTransactionId, pending.TransactionId);
                pending.Completion.TrySetResult();
            }

            _highestCommitSequence = locations[^1].CommitSequence;
            _nextOffset = offset;
        }
        catch (Exception exception)
        {
            Volatile.Write(ref _faulted, 1);
            foreach (var pending in batch)
            {
                pending.Completion.TrySetException(exception);
            }

            throw;
        }
        finally
        {
            _appendGate.Release();
        }
    }

    public async ValueTask PublishRecoveryBoundaryAsync(
        long checkpointGeneration,
        long transactionWatermark,
        int generationsToKeep,
        CancellationToken cancellationToken = default)
    {
        if (checkpointGeneration <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(checkpointGeneration));
        }

        if (transactionWatermark < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionWatermark));
        }

        if (generationsToKeep is < 1 or > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(generationsToKeep));
        }

        await _appendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var finalPath = RecoveryBoundaryPath(_path, checkpointGeneration);
        var temporaryPath = $"{finalPath}.creating-{Guid.NewGuid():N}";
        try
        {
            ThrowIfUnavailable();
            if (transactionWatermark < _recoveryBaseTransactionId
                || transactionWatermark > _highestDurableTransactionId)
            {
                throw new InvalidOperationException(
                    $"Checkpoint watermark {transactionWatermark:N0} is outside the WAL recovery range "
                    + $"{_recoveryBaseTransactionId:N0}..{_highestDurableTransactionId:N0}.");
            }

            var boundaryOffset = _recoveryBoundaryOffset;
            var priorTransactionId = _recoveryPriorTransactionId;
            var priorCommitSequence = _recoveryPriorCommitSequence;
            var priorRecordOffset = _recoveryPriorRecordOffset;
            var priorRecordLength = _recoveryPriorRecordLength;
            var observedTail = false;
            foreach (var location in _recordLocations)
            {
                if (location.TransactionId <= transactionWatermark)
                {
                    if (observedTail)
                    {
                        throw new ObjectLogCorruptionException(
                            "Mutation WAL transaction IDs are not ordered around the checkpoint watermark.");
                    }

                    boundaryOffset = checked(location.Offset + location.RecordLength);
                    priorTransactionId = location.TransactionId;
                    priorCommitSequence = location.CommitSequence;
                    priorRecordOffset = location.Offset;
                    priorRecordLength = location.RecordLength;
                }
                else
                {
                    observedTail = true;
                }
            }

            if (boundaryOffset < FileHeaderBytes || boundaryOffset > _nextOffset)
            {
                throw new ObjectLogCorruptionException("Mutation WAL recovery boundary is outside the durable file.");
            }

            var bytes = new byte[RecoveryBoundaryBytes];
            RecoveryBoundaryMagic.CopyTo(bytes);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), RecoveryBoundaryFormatVersion);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), RecoveryBoundaryBytes);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), checkpointGeneration);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24), transactionWatermark);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(32), _generation);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(40), _baseTransactionId);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(48), _baseCommitSequence);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(56), boundaryOffset);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(64), priorTransactionId);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(72), priorCommitSequence);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(80), priorRecordOffset);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(88), priorRecordLength);
            ComputePrefixHash(_handle, boundaryOffset).CopyTo(bytes.AsSpan(96));
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(128), DateTimeOffset.UtcNow.UtcTicks);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(140), Crc32C.Compute(bytes.AsSpan(0, 140)));

            // The seek boundary is a validated derived accelerator, not recovery
            // authority. It deliberately avoids a second durable metadata barrier:
            // a missing/torn sidecar after power loss is rejected and recovery scans
            // the complete WAL instead.
            await using (var boundaryStream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.Read,
                             bufferSize: 4096,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await boundaryStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await boundaryStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporaryPath, finalPath, overwrite: true);

        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Optional accelerator publication must not fault a store whose
            // checkpoint and WAL are already durable. Reopen safely scans from the
            // WAL header when no validated sidecar is available.
        }
        finally
        {
            TryDelete(temporaryPath);
            _appendGate.Release();
        }

        PruneRecoveryBoundaries(_path, generationsToKeep);
    }

    public async ValueTask RecycleAsync(
        long transactionWatermark,
        long minimumReclaimBytes,
        long maximumBytesBeforeForcedRecycle,
        CancellationToken cancellationToken = default)
    {
        if (transactionWatermark < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionWatermark));
        }


        if (minimumReclaimBytes < 0
            || maximumBytesBeforeForcedRecycle < FileHeaderBytes
            || maximumBytesBeforeForcedRecycle < minimumReclaimBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumReclaimBytes));
        }

        await _appendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var temporaryPath = $"{_path}.recycling-{Guid.NewGuid():N}";
        try
        {
            ThrowIfUnavailable();
            if (transactionWatermark <= _baseTransactionId)
            {
                return;
            }

            if (transactionWatermark < _recoveryBaseTransactionId)
            {
                // The current process intentionally did not decode the checkpoint-covered WAL prefix.
                // Retain it until a newer recovery root advances past the persisted boundary.
                return;
            }

            if (transactionWatermark > _highestDurableTransactionId)
            {
                throw new InvalidOperationException(
                    $"Cannot recycle the mutation WAL through transaction {transactionWatermark:N0}; "
                    + $"its highest durable transaction is {_highestDurableTransactionId:N0}.");
            }

            // Locations are appended/recovered in commit order. Inspect the boundary before
            // allocating replacement metadata; most checkpoints do not cross the recycle threshold.
            var retainedStart = 0;
            while (retainedStart < _recordLocations.Count
                   && _recordLocations[retainedStart].TransactionId <= transactionWatermark)
            {
                retainedStart++;
            }

            var retainedCount = _recordLocations.Count - retainedStart;
            var retainedOffset = retainedCount == 0 ? _nextOffset : _recordLocations[retainedStart].Offset;
            var reclaimableBytes = retainedCount == 0
                ? _nextOffset - FileHeaderBytes
                : retainedOffset - FileHeaderBytes;
            if (reclaimableBytes < minimumReclaimBytes
                && _nextOffset < maximumBytesBeforeForcedRecycle)
            {
                return;
            }

            var baseCommitSequence = retainedCount == 0
                ? _highestCommitSequence
                : checked(_recordLocations[retainedStart].CommitSequence - 1);
            var expectedOffset = retainedOffset;
            for (var index = 0; index < retainedCount; index++)
            {
                var location = _recordLocations[retainedStart + index];
                if (location.TransactionId <= transactionWatermark
                    || location.CommitSequence != checked(baseCommitSequence + index + 1)
                    || location.Offset != expectedOffset)
                {
                    throw new ObjectLogCorruptionException(
                        "The mutation WAL cannot recycle a non-contiguous committed suffix.");
                }

                expectedOffset = checked(expectedOffset + location.RecordLength);
            }

            if (expectedOffset != _nextOffset)
            {
                throw new ObjectLogCorruptionException("The mutation WAL retained suffix has an invalid length.");
            }

            var generation = checked(_generation + 1);
            var newLocations = new List<WalRecordLocation>(retainedCount);
            using (var replacement = File.OpenHandle(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.ReadWrite,
                       FileShare.Read,
                       FileOptions.WriteThrough | FileOptions.RandomAccess))
            {
                RandomAccess.Write(
                    replacement,
                    CreateFileHeader(generation, transactionWatermark, baseCommitSequence, Layout),
                    0);
                if (retainedCount > 0)
                {
                    var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
                    try
                    {
                        var sourceOffset = retainedOffset;
                        var destinationOffset = (long)FileHeaderBytes;
                        while (sourceOffset < _nextOffset)
                        {
                            var count = (int)Math.Min(buffer.Length, _nextOffset - sourceOffset);
                            var chunk = buffer.AsSpan(0, count);
                            ReadExactly(_handle, chunk, sourceOffset, _path);
                            RandomAccess.Write(replacement, chunk, destinationOffset);
                            sourceOffset += count;
                            destinationOffset += count;
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer, clearArray: false);
                    }
                }

                for (var index = retainedStart; index < _recordLocations.Count; index++)
                {
                    var location = _recordLocations[index];
                    newLocations.Add(location with { Offset = FileHeaderBytes + location.Offset - retainedOffset });
                }

                _durableFileSystem.FlushFile(replacement);
            }

            try
            {
                var previousHandle = _handle;
                _output.Close(previousHandle);
                _durableFileSystem.ReplaceFile(temporaryPath, _path);
                var replacementHandle = OpenWalHandle(_path, _writeThrough);
                _handle = replacementHandle;
                _output.Reopen(_handle);
            }
            catch
            {
                try
                {
                    _handle = OpenWalHandle(_path, _writeThrough);
                }
                catch
                {
                    // The store is faulted below; recovery will reopen the durable path.
                }

                Volatile.Write(ref _faulted, 1);
                throw;
            }

            _generation = generation;
            _baseTransactionId = transactionWatermark;
            _baseCommitSequence = baseCommitSequence;
            _recoveryBaseTransactionId = transactionWatermark;
            _recoveryBoundaryOffset = FileHeaderBytes;
            _recoveryPriorTransactionId = transactionWatermark;
            _recoveryPriorCommitSequence = baseCommitSequence;
            _recoveryPriorRecordOffset = 0;
            _recoveryPriorRecordLength = 0;
            _nextOffset = FileHeaderBytes + _nextOffset - retainedOffset;
            _recordLocations.Clear();
            _recordLocations.AddRange(newLocations);
            _committedTransactionIds.RemoveWhere(transactionId => transactionId <= transactionWatermark);
            _recoveryCommits.RemoveAll(commit => commit.TransactionId <= transactionWatermark);
        }
        catch
        {
            Volatile.Write(ref _faulted, 1);
            throw;
        }
        finally
        {
            TryDelete(temporaryPath);
            _appendGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _commitQueue.Writer.TryComplete();
        await _commitWorker.ConfigureAwait(false);
        await _appendGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _output.Close(_handle);
        }
        finally
        {
            _appendGate.Release();
            _appendGate.Dispose();
        }
    }

    internal async ValueTask WriteCheckpointBaseAsync(
        SafeFileHandle handle,
        long transactionWatermark,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handle);
        await _appendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable();
            if (transactionWatermark < _recoveryBaseTransactionId
                || transactionWatermark > _highestDurableTransactionId)
            {
                throw new InvalidOperationException(
                    $"Cannot create a checkpoint-based WAL at transaction {transactionWatermark:N0}.");
            }

            var baseCommitSequence = _recoveryPriorCommitSequence;
            var observedTail = false;
            foreach (var location in _recordLocations)
            {
                if (location.TransactionId <= transactionWatermark)
                {
                    if (observedTail)
                    {
                        throw new ObjectLogCorruptionException(
                            "Mutation WAL transaction IDs are not ordered around the backup watermark.");
                    }

                    baseCommitSequence = location.CommitSequence;
                }
                else
                {
                    observedTail = true;
                }
            }

            RandomAccess.Write(
                handle,
                CreateFileHeader(
                    generation: 1,
                    baseTransactionId: transactionWatermark,
                    baseCommitSequence, Layout),
                0);
            _durableFileSystem.FlushFile(handle);
        }
        finally
        {
            _appendGate.Release();
        }
    }

    private sealed record PendingWalCommit(
        long TransactionId,
        IReadOnlyList<SegmentCorePendingMutation> Mutations,
        IReadOnlyList<StripedObjectLogRecordAddress> PreparedAddresses,
        TaskCompletionSource Completion);

    private static int GetRecordLength(
        IReadOnlyList<SegmentCorePendingMutation> mutations,
        IReadOnlyList<StripedObjectLogRecordAddress> preparedAddresses,
        out int payloadBytes)
    {
        payloadBytes = 0;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < mutations.Count; index++)
        {
            var mutation = mutations[index];
            var preparedAddress = preparedAddresses[index];
            ArgumentException.ThrowIfNullOrWhiteSpace(mutation.Key);
            if (mutation.Kind is not (ObjectLogRecordKind.Put or ObjectLogRecordKind.Delete)
                || (mutation.Kind == ObjectLogRecordKind.Delete && mutation.Payload.Length != 0)
                || preparedAddress.Stripe < 0
                || preparedAddress.Address.SegmentId <= 0
                || preparedAddress.Address.Offset < 0
                || preparedAddress.Address.FrameLength <= 0
                || preparedAddress.Address.Lsn <= 0
                || !keys.Add(mutation.Key))
            {
                throw new ArgumentException("The WAL mutation set is invalid or contains duplicate keys.", nameof(mutations));
            }

            var keyLength = Encoding.UTF8.GetByteCount(mutation.Key);
            payloadBytes = checked(payloadBytes + MutationHeaderBytes + keyLength + mutation.Payload.Length);
        }

        var minimumLength = checked(HeaderBytes + payloadBytes + FooterBytes);
        var recordLength = Align(minimumLength);
        if (recordLength > ObjectLogFormat.MaximumFrameBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(mutations),
                $"Transaction WAL record length {recordLength:N0} exceeds {ObjectLogFormat.MaximumFrameBytes:N0} bytes.");
        }

        return recordLength;
    }

    private static void WriteRecord(
        Span<byte> record,
        int payloadBytes,
        long transactionId,
        long sequence,
        IReadOnlyList<SegmentCorePendingMutation> mutations,
        IReadOnlyList<StripedObjectLogRecordAddress> preparedAddresses)
    {
        record.Clear();
        var recordLength = record.Length;
        var payload = record.Slice(HeaderBytes, payloadBytes);
        var cursor = 0;
        for (var index = 0; index < mutations.Count; index++)
        {
            var mutation = mutations[index];
            var preparedAddress = preparedAddresses[index];
            var keyLength = Encoding.UTF8.GetByteCount(mutation.Key);
            var header = payload.Slice(cursor, MutationHeaderBytes);
            header[0] = (byte)mutation.Kind;
            BinaryPrimitives.WriteInt32LittleEndian(header[4..], preparedAddress.Stripe);
            BinaryPrimitives.WriteInt32LittleEndian(header[8..], keyLength);
            BinaryPrimitives.WriteInt32LittleEndian(header[12..], mutation.Payload.Length);
            BinaryPrimitives.WriteInt64LittleEndian(header[24..], preparedAddress.Address.SegmentId);
            BinaryPrimitives.WriteInt64LittleEndian(header[32..], preparedAddress.Address.Offset);
            BinaryPrimitives.WriteInt32LittleEndian(header[40..], preparedAddress.Address.FrameLength);
            BinaryPrimitives.WriteInt64LittleEndian(header[48..], preparedAddress.Address.Lsn);
            cursor += MutationHeaderBytes;
            var dataStart = cursor;
            _ = Encoding.UTF8.GetBytes(mutation.Key, payload.Slice(cursor, keyLength));
            cursor += keyLength;
            mutation.Payload.CopyTo(payload[cursor..]);
            cursor += mutation.Payload.Length;
            BinaryPrimitives.WriteUInt32LittleEndian(header[16..], Crc32C.Compute(payload[dataStart..cursor]));
        }

        var payloadChecksum = Crc32C.Compute(payload);
        Magic.CopyTo(record);
        BinaryPrimitives.WriteInt32LittleEndian(record[8..], FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(record[12..], HeaderBytes);
        BinaryPrimitives.WriteInt32LittleEndian(record[16..], recordLength);
        BinaryPrimitives.WriteInt32LittleEndian(record[20..], mutations.Count);
        BinaryPrimitives.WriteInt64LittleEndian(record[24..], transactionId);
        BinaryPrimitives.WriteInt64LittleEndian(record[32..], sequence);
        BinaryPrimitives.WriteInt32LittleEndian(record[40..], payloadBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(record[48..], payloadChecksum);
        BinaryPrimitives.WriteInt64LittleEndian(record[56..], DateTimeOffset.UtcNow.UtcTicks);
        BinaryPrimitives.WriteUInt32LittleEndian(record[52..], ComputeHeaderChecksum(record[..HeaderBytes]));

        var footer = record[(recordLength - FooterBytes)..];
        BinaryPrimitives.WriteUInt32LittleEndian(footer, FooterMagic);
        BinaryPrimitives.WriteInt32LittleEndian(footer[4..], recordLength);
        BinaryPrimitives.WriteInt64LittleEndian(footer[8..], transactionId);
        BinaryPrimitives.WriteUInt32LittleEndian(footer[16..], payloadChecksum);
        BinaryPrimitives.WriteUInt32LittleEndian(footer[20..], CommitMarker);
    }

    private static WalRecovery Recover(
        string path,
        IDurableFileSystem durableFileSystem,
        long checkpointGeneration,
        long checkpointTransactionWatermark)
    {
        var commits = new List<TransactionWalCommit>();
        var committedTransactionIds = new HashSet<long>();
        var recordLocations = new List<WalRecordLocation>();
        using var handle = File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.Read,
            FileOptions.RandomAccess);
        var physicalLength = RandomAccess.GetLength(handle);
        // Never classify a short file header as an incomplete final transaction.
        RequireCompleteHeader(path, physicalLength);
        var offset = 0L;
        var generation = 0L;
        var baseTransactionId = 0L;
        var baseCommitSequence = 0L;
        Span<byte> prefix = stackalloc byte[8];
        ReadExactly(handle, prefix, 0, path);
        PreparedJournal? layout = null;
        if (prefix.SequenceEqual(FileMagic))
        {
            Span<byte> fileHeader = stackalloc byte[FileHeaderBytes];
            ReadExactly(handle, fileHeader, 0, path);
            layout = PreparedJournal.Decode(fileHeader);
            ParseFileHeader(fileHeader, path, out generation, out baseTransactionId, out baseCommitSequence);
            offset = FileHeaderBytes;
        }
        else if (!prefix.SequenceEqual(Magic))
        {
            throw new ObjectLogCorruptionException(
                $"Transaction WAL '{path}' has an unknown file signature.");
        }

        var recoveryBaseTransactionId = baseTransactionId;
        var recoveryBoundaryOffset = (long)FileHeaderBytes;
        var recoveryPriorTransactionId = baseTransactionId;
        var recoveryPriorCommitSequence = baseCommitSequence;
        var recoveryPriorRecordOffset = 0L;
        var recoveryPriorRecordLength = 0;
        var expectedSequence = checked(baseCommitSequence + 1);
        WalRecoveryBoundary? boundary = null;
        var usedBoundary = checkpointGeneration > 0
            && checkpointTransactionWatermark >= baseTransactionId
            && TryLoadRecoveryBoundary(
                path,
                handle,
                physicalLength,
                checkpointGeneration,
                checkpointTransactionWatermark,
                generation,
                baseTransactionId,
                baseCommitSequence,
                out boundary);
        if (usedBoundary)
        {
            offset = boundary!.Offset;
            expectedSequence = boundary.NextCommitSequence;
            recoveryBaseTransactionId = checkpointTransactionWatermark;
            recoveryBoundaryOffset = boundary.Offset;
            recoveryPriorTransactionId = boundary.PriorTransactionId;
            recoveryPriorCommitSequence = boundary.PriorCommitSequence;
            recoveryPriorRecordOffset = boundary.PriorRecordOffset;
            recoveryPriorRecordLength = boundary.PriorRecordLength;
        }

        var incompleteTail = false;
        Span<byte> header = stackalloc byte[HeaderBytes];
        while (physicalLength - offset >= HeaderBytes)
        {
            ReadExactly(handle, header, offset, path);
            if (layout is not null && PreparedJournal.IsFreePrefix(header[0]))
            {
                layout.ValidateTail(handle, offset, physicalLength);
                physicalLength = offset;
                break;
            }
            if (!TryParseHeader(header, out var parsed))
            {
                throw new ObjectLogCorruptionException(
                    $"Transaction WAL '{path}' has an invalid header at offset {offset:N0}.");
            }

            if (physicalLength - offset < parsed.RecordLength)
            {
                incompleteTail = true;
                break;
            }

            var record = new byte[parsed.RecordLength];
            ReadExactly(handle, record, offset, path);
            var footer = record.AsSpan(parsed.RecordLength - FooterBytes);
            if (BinaryPrimitives.ReadUInt32LittleEndian(footer[20..]) != CommitMarker)
            {
                incompleteTail = true;
                break;
            }

            if (parsed.CommitSequence != expectedSequence
                || parsed.TransactionId <= recoveryBaseTransactionId
                || BinaryPrimitives.ReadUInt32LittleEndian(footer) != FooterMagic
                || BinaryPrimitives.ReadInt32LittleEndian(footer[4..]) != parsed.RecordLength
                || BinaryPrimitives.ReadInt64LittleEndian(footer[8..]) != parsed.TransactionId
                || BinaryPrimitives.ReadUInt32LittleEndian(footer[16..]) != parsed.PayloadChecksum)
            {
                throw new ObjectLogCorruptionException(
                    $"Transaction WAL '{path}' has an invalid committed record at offset {offset:N0}.");
            }

            var payload = record.AsSpan(HeaderBytes, parsed.PayloadLength);
            if (Crc32C.Compute(payload) != parsed.PayloadChecksum)
            {
                throw new ObjectLogCorruptionException(
                    $"Transaction WAL '{path}' has a corrupt committed payload at offset {offset:N0}.");
            }

            var mutations = ParseMutations(payload, parsed.MutationCount, path, offset);
            if (!committedTransactionIds.Add(parsed.TransactionId))
            {
                throw new ObjectLogCorruptionException(
                    $"Transaction WAL '{path}' repeats transaction {parsed.TransactionId:N0}.");
            }

            commits.Add(new TransactionWalCommit(
                parsed.TransactionId,
                parsed.CommitSequence,
                mutations));
            recordLocations.Add(new WalRecordLocation(
                parsed.TransactionId,
                parsed.CommitSequence,
                offset,
                parsed.RecordLength));
            expectedSequence++;
            offset += parsed.RecordLength;
        }

        if (physicalLength - offset is > 0 and < HeaderBytes)
        {
            incompleteTail = true;
        }

        if (incompleteTail && usedBoundary)
        {
            // A persisted boundary may skip only checkpoint-covered records. Tail repair is deliberately
            // delegated to a complete scan so a stale accelerator can never authorize truncation.
            handle.Dispose();
            return Recover(path, durableFileSystem, checkpointGeneration: 0, checkpointTransactionWatermark: 0);
        }

        if (offset != physicalLength)
        {
            if (layout is not null) throw new ObjectLogCorruptionException("Incomplete prepared transaction WAL.");
            RandomAccess.SetLength(handle, offset);
            durableFileSystem.FlushFile(handle);
        }

        return new WalRecovery(
            commits,
            recordLocations,
            offset,
            generation,
            baseTransactionId,
            baseCommitSequence,
            recoveryBaseTransactionId,
            checked(expectedSequence - 1),
            recoveryBoundaryOffset,
            recoveryPriorTransactionId,
            recoveryPriorCommitSequence,
            recoveryPriorRecordOffset,
            recoveryPriorRecordLength,
            layout);
    }

    private static bool TryLoadRecoveryBoundary(
        string walPath,
        SafeFileHandle walHandle,
        long physicalWalLength,
        long checkpointGeneration,
        long checkpointTransactionWatermark,
        long walGeneration,
        long walBaseTransactionId,
        long walBaseCommitSequence,
        out WalRecoveryBoundary? boundary)
    {
        boundary = null;
        var path = RecoveryBoundaryPath(walPath, checkpointGeneration);
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length != RecoveryBoundaryBytes
                || !bytes.AsSpan(0, RecoveryBoundaryMagic.Length).SequenceEqual(RecoveryBoundaryMagic)
                || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8)) != RecoveryBoundaryFormatVersion
                || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12)) != RecoveryBoundaryBytes
                || BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(16)) != checkpointGeneration
                || BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(24)) != checkpointTransactionWatermark
                || BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(32)) != walGeneration
                || BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(40)) != walBaseTransactionId
                || BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(48)) != walBaseCommitSequence
                || BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(140)) != Crc32C.Compute(bytes.AsSpan(0, 140)))
            {
                return false;
            }

            var offset = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(56));
            var priorTransactionId = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(64));
            var priorCommitSequence = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(72));
            var priorRecordOffset = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(80));
            var priorRecordLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(88));
            if (offset < FileHeaderBytes
                || offset > physicalWalLength
                || priorTransactionId < walBaseTransactionId
                || priorTransactionId > checkpointTransactionWatermark
                || priorCommitSequence < walBaseCommitSequence)
            {
                return false;
            }

            if (offset == FileHeaderBytes)
            {
                if (priorTransactionId != walBaseTransactionId
                    || priorCommitSequence != walBaseCommitSequence
                    || priorRecordOffset != 0
                    || priorRecordLength != 0)
                {
                    return false;
                }
            }
            else if (priorRecordOffset < FileHeaderBytes
                     || priorRecordLength < HeaderBytes + FooterBytes
                     || priorRecordLength > ObjectLogFormat.MaximumFrameBytes
                     || priorRecordOffset + priorRecordLength != offset
                     || !ValidateBoundaryRecord(
                         walHandle,
                         walPath,
                         priorRecordOffset,
                         priorRecordLength,
                         priorTransactionId,
                         priorCommitSequence))
            {
                return false;
            }

            var actualHash = ComputePrefixHash(walHandle, offset);
            if (!actualHash.AsSpan().SequenceEqual(bytes.AsSpan(96, SHA256.HashSizeInBytes)))
            {
                return false;
            }

            if (physicalWalLength - offset >= HeaderBytes)
            {
                Span<byte> nextHeader = stackalloc byte[HeaderBytes];
                ReadExactly(walHandle, nextHeader, offset, walPath);
                if (!TryParseHeader(nextHeader, out var next)
                    || next.TransactionId <= checkpointTransactionWatermark
                    || next.CommitSequence != checked(priorCommitSequence + 1))
                {
                    return false;
                }
            }

            boundary = new WalRecoveryBoundary(
                offset,
                checked(priorCommitSequence + 1),
                priorTransactionId,
                priorCommitSequence,
                priorRecordOffset,
                priorRecordLength);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OverflowException)
        {
            return false;
        }
    }

    private static bool ValidateBoundaryRecord(
        SafeFileHandle handle,
        string path,
        long offset,
        int recordLength,
        long expectedTransactionId,
        long expectedCommitSequence)
    {
        var record = new byte[recordLength];
        ReadExactly(handle, record, offset, path);
        if (!TryParseHeader(record.AsSpan(0, HeaderBytes), out var parsed)
            || parsed.RecordLength != recordLength
            || parsed.TransactionId != expectedTransactionId
            || parsed.CommitSequence != expectedCommitSequence)
        {
            return false;
        }

        var footer = record.AsSpan(recordLength - FooterBytes);
        return BinaryPrimitives.ReadUInt32LittleEndian(footer) == FooterMagic
            && BinaryPrimitives.ReadInt32LittleEndian(footer[4..]) == recordLength
            && BinaryPrimitives.ReadInt64LittleEndian(footer[8..]) == expectedTransactionId
            && BinaryPrimitives.ReadUInt32LittleEndian(footer[16..]) == parsed.PayloadChecksum
            && BinaryPrimitives.ReadUInt32LittleEndian(footer[20..]) == CommitMarker
            && Crc32C.Compute(record.AsSpan(HeaderBytes, parsed.PayloadLength)) == parsed.PayloadChecksum;
    }

    private static byte[] ComputePrefixHash(SafeFileHandle handle, long length)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(PrefixHashBufferBytes);
        try
        {
            var offset = 0L;
            while (offset < length)
            {
                var requested = (int)Math.Min(buffer.Length, length - offset);
                var read = RandomAccess.Read(handle, buffer.AsSpan(0, requested), offset);
                if (read == 0)
                {
                    throw new EndOfStreamException("The transaction WAL ended while hashing a recovery boundary.");
                }

                hash.AppendData(buffer.AsSpan(0, read));
                offset += read;
            }

            return hash.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: false);
        }
    }

    private static bool TryParseHeader(ReadOnlySpan<byte> header, out WalHeader parsed)
    {
        parsed = default;
        if (!header[..Magic.Length].SequenceEqual(Magic)
            || BinaryPrimitives.ReadInt32LittleEndian(header[8..]) != FormatVersion
            || BinaryPrimitives.ReadInt32LittleEndian(header[12..]) != HeaderBytes
            || BinaryPrimitives.ReadUInt32LittleEndian(header[52..]) != ComputeHeaderChecksum(header))
        {
            return false;
        }

        parsed = new WalHeader(
            BinaryPrimitives.ReadInt32LittleEndian(header[16..]),
            BinaryPrimitives.ReadInt32LittleEndian(header[20..]),
            BinaryPrimitives.ReadInt64LittleEndian(header[24..]),
            BinaryPrimitives.ReadInt64LittleEndian(header[32..]),
            BinaryPrimitives.ReadInt32LittleEndian(header[40..]),
            BinaryPrimitives.ReadUInt32LittleEndian(header[48..]));
        var minimum = (long)HeaderBytes + parsed.PayloadLength + FooterBytes;
        return parsed.RecordLength >= minimum
            && parsed.RecordLength <= ObjectLogFormat.MaximumFrameBytes
            && parsed.RecordLength % Alignment == 0
            && parsed.MutationCount is > 0 and <= MaximumMutations
            && parsed.TransactionId > 0
            && parsed.CommitSequence > 0
            && parsed.PayloadLength >= parsed.MutationCount * MutationHeaderBytes;
    }

    private static IReadOnlyList<TransactionWalMutation> ParseMutations(
        ReadOnlySpan<byte> payload,
        int mutationCount,
        string path,
        long recordOffset)
    {
        var mutations = new TransactionWalMutation[mutationCount];
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var cursor = 0;
        for (var index = 0; index < mutationCount; index++)
        {
            if (payload.Length - cursor < MutationHeaderBytes)
            {
                throw InvalidPayload(path, recordOffset);
            }

            var header = payload.Slice(cursor, MutationHeaderBytes);
            var kind = (ObjectLogRecordKind)header[0];
            var stripe = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            var keyLength = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
            var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
            var expectedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
            var segmentId = BinaryPrimitives.ReadInt64LittleEndian(header[24..]);
            var frameOffset = BinaryPrimitives.ReadInt64LittleEndian(header[32..]);
            var frameLength = BinaryPrimitives.ReadInt32LittleEndian(header[40..]);
            var lsn = BinaryPrimitives.ReadInt64LittleEndian(header[48..]);
            cursor += MutationHeaderBytes;
            var dataLength = (long)keyLength + payloadLength;
            if (kind is not (ObjectLogRecordKind.Put or ObjectLogRecordKind.Delete)
                || stripe < 0
                || keyLength <= 0
                || payloadLength < 0
                || (kind == ObjectLogRecordKind.Delete && payloadLength != 0)
                || segmentId <= 0
                || frameOffset < 0
                || frameLength <= 0
                || lsn <= 0
                || dataLength > payload.Length - cursor)
            {
                throw InvalidPayload(path, recordOffset);
            }

            var key = Encoding.UTF8.GetString(payload.Slice(cursor, keyLength));
            cursor += keyLength;
            var mutationPayload = payload.Slice(cursor, payloadLength).ToArray();
            cursor += payloadLength;
            if (string.IsNullOrWhiteSpace(key)
                || !keys.Add(key)
                || ObjectLogFormat.ComputeDataChecksum(key, mutationPayload) != expectedChecksum)
            {
                throw InvalidPayload(path, recordOffset);
            }

            mutations[index] = new TransactionWalMutation(
                new SegmentCorePendingMutation(key, kind, mutationPayload),
                new StripedObjectLogRecordAddress(
                    stripe,
                    new ObjectLogRecordAddress(segmentId, frameOffset, frameLength, lsn)));
        }

        if (cursor != payload.Length)
        {
            throw InvalidPayload(path, recordOffset);
        }

        return mutations;
    }

    private static ObjectLogCorruptionException InvalidPayload(string path, long offset) => new(
        $"Transaction WAL '{path}' has an invalid mutation payload at offset {offset:N0}.");

    private static uint ComputeHeaderChecksum(ReadOnlySpan<byte> header)
    {
        Span<byte> copy = stackalloc byte[HeaderBytes];
        header.CopyTo(copy);
        copy.Slice(52, sizeof(uint)).Clear();
        return Crc32C.Compute(copy);
    }

    private static byte[] CreateFileHeader(
        long generation,
        long baseTransactionId,
        long baseCommitSequence,
        PreparedJournal? layout)
    {
        if (generation <= 0 || baseTransactionId < 0 || baseCommitSequence < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(generation));
        }

        var header = new byte[FileHeaderBytes];
        FileMagic.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), FileFormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), FileHeaderBytes);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(16), generation);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(24), baseTransactionId);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(32), baseCommitSequence);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(40), DateTimeOffset.UtcNow.UtcTicks);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(60), Crc32C.Compute(header.AsSpan(0, 60)));
        return layout?.Stamp(header) ?? header;
    }

    private static void ParseFileHeader(
        ReadOnlySpan<byte> header,
        string path,
        out long generation,
        out long baseTransactionId,
        out long baseCommitSequence)
    {
        generation = BinaryPrimitives.ReadInt64LittleEndian(header[16..]);
        baseTransactionId = BinaryPrimitives.ReadInt64LittleEndian(header[24..]);
        baseCommitSequence = BinaryPrimitives.ReadInt64LittleEndian(header[32..]);
        if (!header[..FileMagic.Length].SequenceEqual(FileMagic)
            || BinaryPrimitives.ReadInt32LittleEndian(header[8..]) != FileFormatVersion
            || BinaryPrimitives.ReadInt32LittleEndian(header[12..]) != FileHeaderBytes
            || generation <= 0
            || baseTransactionId < 0
            || baseCommitSequence < 0
            || BinaryPrimitives.ReadUInt32LittleEndian(header[60..]) != Crc32C.Compute(header[..60]))
        {
            throw new ObjectLogCorruptionException(
                $"Transaction WAL '{path}' has an invalid file header.");
        }
    }

    private static int Align(int value) => checked((value + Alignment - 1) & ~(Alignment - 1));

    private static void RequireCompleteHeader(string path, long length)
    {
        if (length < FileHeaderBytes)
        {
            throw new ObjectLogCorruptionException(
                $"Transaction WAL '{path}' has an incomplete file header.");
        }
    }

    // The first WAL is published before the stripe layout. Manifests and an empty
    // transactions directory alone can be left by an interrupted first open.
    internal static void EnsureStoreLog(string rootDirectory, IDurableFileSystem durableFileSystem)
    {
        var directory = Path.Combine(rootDirectory, DirectoryName);
        var path = Path.Combine(directory, FileName);
        var existing = new FileInfo(path);
        if (existing.Exists)
        {
            RequireCompleteHeader(path, existing.Length);
            return;
        }

        TransactionProtocolManifest.RequireUninitializedStore(rootDirectory, path);
        Files.FilePublisher.EnsureDirectory(durableFileSystem, directory);

        var temporaryPath = $"{path}.creating-{Guid.NewGuid():N}";
        try
        {
            using (var handle = File.OpenHandle(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.ReadWrite,
                       FileShare.Read,
                       FileOptions.WriteThrough | FileOptions.RandomAccess))
            {
                RandomAccess.Write(handle, CreateFileHeader(
                    generation: 1,
                    baseTransactionId: 0,
                    baseCommitSequence: 0,
                    PreparedJournal.ForNew(durableFileSystem, StorageLog.SegmentMutationWal)), 0);
                durableFileSystem.FlushFile(handle);
            }

            try
            {
                durableFileSystem.PublishFile(temporaryPath, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                File.Delete(temporaryPath);
            }
        }
        catch
        {
            TryDelete(temporaryPath);
            throw;
        }
    }

    private static void ReadExactly(SafeFileHandle handle, Span<byte> destination, long offset, string path)
    {
        var read = 0;
        while (read < destination.Length)
        {
            var count = RandomAccess.Read(handle, destination[read..], offset + read);
            if (count == 0)
            {
                throw new ObjectLogCorruptionException(
                    $"Unexpected end of transaction WAL '{path}' at offset {offset + read:N0}.");
            }

            read += count;
        }
    }

    private static SafeFileHandle OpenWalHandle(string path, bool writeThrough) => File.OpenHandle(
        path,
        FileMode.Open,
        FileAccess.ReadWrite,
        FileShare.Read | FileShare.Delete,
        FileOptions.Asynchronous
        | FileOptions.RandomAccess
        | (writeThrough ? FileOptions.WriteThrough : FileOptions.None));

    private static string RecoveryBoundaryPath(string walPath, long checkpointGeneration) => Path.Combine(
        Path.GetDirectoryName(walPath)!,
        $"wal-boundary-{checkpointGeneration:D20}.idbwbd");

    private static void PruneRecoveryBoundaries(string walPath, int generationsToKeep)
    {
        var directory = Path.GetDirectoryName(walPath)!;
        foreach (var path in Directory
                     .EnumerateFiles(directory, "wal-boundary-*.idbwbd", SearchOption.TopDirectoryOnly)
                     .OrderByDescending(static item => item, StringComparer.Ordinal)
                     .Skip(generationsToKeep))
        {
            TryDelete(path);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // A crash-only temporary is outside the WAL recovery name.
        }
    }

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _faulted) != 0)
        {
            throw new InvalidOperationException(
                "The mutation WAL has an uncertain durability outcome and must be reopened.");
        }
    }

    private readonly record struct WalHeader(
        int RecordLength,
        int MutationCount,
        long TransactionId,
        long CommitSequence,
        int PayloadLength,
        uint PayloadChecksum);

    private readonly record struct WalRecordLocation(
        long TransactionId,
        long CommitSequence,
        long Offset,
        int RecordLength);

    private sealed record WalRecoveryBoundary(
        long Offset,
        long NextCommitSequence,
        long PriorTransactionId,
        long PriorCommitSequence,
        long PriorRecordOffset,
        int PriorRecordLength);

    private sealed record WalRecovery(
        List<TransactionWalCommit> Commits,
        List<WalRecordLocation> RecordLocations,
        long ValidLength,
        long Generation,
        long BaseTransactionId,
        long BaseCommitSequence,
        long RecoveryBaseTransactionId,
        long HighestObservedCommitSequence,
        long RecoveryBoundaryOffset,
        long RecoveryPriorTransactionId,
        long RecoveryPriorCommitSequence,
        long RecoveryPriorRecordOffset,
        int RecoveryPriorRecordLength,
        PreparedJournal? Layout);
}
