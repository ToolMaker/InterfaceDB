// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Collections.Concurrent;
using InterfaceDB.Engine.Storage.Files;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;

public sealed class ObjectLogProbeWriter : IAsyncDisposable, IDisposable
{
    // Keep this lexical guard ordinal. Windows can host case-sensitive directories,
    // while the FileShare.None lease supplies filesystem-identity contention.
    private static readonly ConcurrentDictionary<string, byte> ActiveWriterRoots =
        new(StringComparer.Ordinal);
    private readonly ObjectLogProbeOptions _options;
    private readonly IDurableFileSystem _durableFileSystem;
    private readonly string _rootDirectory;
    private readonly string _segmentsDirectory;
    private readonly FileStream _writerLease;
    private readonly SemaphoreSlim _appendGate = new(1, 1);
    private readonly List<ObjectLogAppendRequest> _pendingBatchFrames = [];
    private readonly List<ObjectLogRecordAddress> _pendingBatchAddresses = [];
    private SafeFileHandle _segmentHandle;
    private string _activeSegmentPath;
    private long _activeSegmentId;
    private uint _activeSegmentHeaderChecksum;
    private long _activeOffset;
    private long _lastLsn;
    private long _highestSegmentId;
    private readonly long _repairedTailBytesOnOpen;
    private bool _faulted;
    private bool _disposed;

    private ObjectLogProbeWriter(
        ObjectLogProbeOptions options,
        IDurableFileSystem durableFileSystem,
        string rootDirectory,
        string segmentsDirectory,
        FileStream writerLease,
        SafeFileHandle segmentHandle,
        string activeSegmentPath,
        long activeSegmentId,
        uint activeSegmentHeaderChecksum,
        long activeOffset,
        long lastLsn,
        long highestSegmentId,
        long repairedTailBytesOnOpen)
    {
        _options = options;
        _durableFileSystem = durableFileSystem;
        _rootDirectory = rootDirectory;
        _segmentsDirectory = segmentsDirectory;
        _writerLease = writerLease;
        _segmentHandle = segmentHandle;
        _activeSegmentPath = activeSegmentPath;
        _activeSegmentId = activeSegmentId;
        _activeSegmentHeaderChecksum = activeSegmentHeaderChecksum;
        _activeOffset = activeOffset;
        _lastLsn = lastLsn;
        _highestSegmentId = highestSegmentId;
        _repairedTailBytesOnOpen = repairedTailBytesOnOpen;
    }

    public string DirectoryFlushStrategy => _durableFileSystem.DirectoryFlushStrategy;

    public long ActiveSegmentId => _activeSegmentId;

    public long LastLsn => _lastLsn;

    public ObjectLogWritePosition WritePosition => new(
        _activeSegmentId,
        _activeOffset,
        _lastLsn,
        _activeSegmentHeaderChecksum);

    public bool IsFaulted => _faulted;

    public long RepairedTailBytesOnOpen => _repairedTailBytesOnOpen;

    public static async ValueTask<ObjectLogProbeWriter> OpenAsync(
        string rootDirectory,
        ObjectLogProbeOptions? options = null,
        IDurableFileSystem? durableFileSystem = null,
        CancellationToken cancellationToken = default) =>
        await OpenCoreAsync(
            rootDirectory,
            options,
            durableFileSystem,
            recoveryPosition: null,
            replayRecord: null,
            cancellationToken).ConfigureAwait(false);

    internal static async ValueTask<ObjectLogProbeWriter> OpenFromCheckpointAsync(
        string rootDirectory,
        ObjectLogWritePosition recoveryPosition,
        Action<ObjectLogReplayRecord> replayRecord,
        ObjectLogProbeOptions? options = null,
        IDurableFileSystem? durableFileSystem = null,
        CancellationToken cancellationToken = default) =>
        await OpenCoreAsync(
            rootDirectory,
            options,
            durableFileSystem,
            recoveryPosition,
            replayRecord,
            cancellationToken).ConfigureAwait(false);

    // Not a public shortcut: the owning SegmentCoreStore has scanned and repaired this
    // stripe while continuously holding its exclusive store lease.
    internal static ValueTask<ObjectLogProbeWriter> OpenRecoveredOwnedAsync(
        string rootDirectory, ObjectLogRecoveryResult recovery, ObjectLogProbeOptions options,
        IDurableFileSystem durableFileSystem, CancellationToken cancellationToken)
        => OpenCoreAsync(rootDirectory, options, durableFileSystem, null, null, cancellationToken,
            recovery with { RepairedTailBytes = 0 }); // Caller already accounts for the repaired tail.

    private static async ValueTask<ObjectLogProbeWriter> OpenCoreAsync(
        string rootDirectory,
        ObjectLogProbeOptions? options,
        IDurableFileSystem? durableFileSystem,
        ObjectLogWritePosition? recoveryPosition,
        Action<ObjectLogReplayRecord>? replayRecord,
        CancellationToken cancellationToken,
        ObjectLogRecoveryResult? recovered = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new ObjectLogProbeOptions();
        durableFileSystem ??= PlatformDurableFileSystem.Instance;
        var fullRoot = Path.GetFullPath(rootDirectory);
        var segmentsDirectory = Path.Combine(fullRoot, "segments");
        Files.FilePublisher.EnsureDirectory(durableFileSystem, segmentsDirectory);
        if (!ActiveWriterRoots.TryAdd(fullRoot, 0))
        {
            throw new IOException($"Another Phase 0 object-log writer already owns '{fullRoot}'.");
        }

        FileStream writerLease;
        try
        {
            if (!OperatingSystem.IsWindows()
                && !OperatingSystem.IsLinux()
                && !OperatingSystem.IsAndroid()
                && !OperatingSystem.IsMacOS()
                && !OperatingSystem.IsIOS()
                && !OperatingSystem.IsMacCatalyst())
            {
                throw new PlatformNotSupportedException(
                    "The Phase 0 writer lease is implemented only for Windows, Linux, Android, macOS, iOS, and Mac Catalyst.");
            }

            writerLease = new FileStream(
                Path.Combine(fullRoot, "writer.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.WriteThrough);
            // FileShare.None is deliberate. On Unix, .NET maps this to an open-description
            // flock, so symlink/bind-mount aliases still contend and closing an unrelated
            // descriptor cannot release this lease. Deployments must not disable .NET file locking.
        }
        catch (Exception exception)
        {
            ActiveWriterRoots.TryRemove(fullRoot, out _);
            if (exception is IOException)
            {
                throw new IOException(
                    $"Another Phase 0 object-log writer already owns '{fullRoot}'.",
                    exception);
            }

            throw;
        }

        try
        {
            var recovery = recovered ?? (recoveryPosition is null
                ? ObjectLogRecovery.Recover(fullRoot, repairActiveTail: true, durableFileSystem)
                : ObjectLogTailRecovery.Recover(
                    fullRoot,
                    recoveryPosition.Value,
                    replayRecord ?? throw new ArgumentNullException(nameof(replayRecord)),
                    repairActiveTail: true,
                    durableFileSystem));
            string activePath;
            long activeSegmentId;
            uint activeHeaderChecksum;
            long activeOffset;
            var highestSegmentId = ObjectLogRecovery.FindHighestSegmentId(fullRoot);

            if (recovery.ActiveSegmentPath is null)
            {
                activeSegmentId = 1;
                activePath = Path.Combine(segmentsDirectory, ObjectLogFormat.SegmentFileName(activeSegmentId));
                activeHeaderChecksum = await CreateSegmentAsync(
                    activePath,
                    activeSegmentId,
                    previousSegmentId: 0,
                    previousHeaderChecksum: 0,
                    options,
                    durableFileSystem,
                    cancellationToken).ConfigureAwait(false);
                activeOffset = ObjectLogFormat.SegmentHeaderSize;
                highestSegmentId = Math.Max(highestSegmentId, activeSegmentId);
            }
            else
            {
                activePath = recovery.ActiveSegmentPath;
                if (recovered is not null && new FileInfo(activePath).Length != recovery.ActiveLength)
                    throw new ObjectLogCorruptionException("The recovered stripe changed before writer activation.");
                activeSegmentId = recovery.ActiveSegmentId;
                activeHeaderChecksum = recovery.ActiveSegmentHeaderChecksum;
                activeOffset = recovery.ActiveLength;
            }

            SafeFileHandle segmentHandle;
            try
            {
                segmentHandle = OpenSegmentHandle(activePath, options);
            }
            catch (IOException error) when (recovery.ActiveSegmentPath is not null && IsWindowsSharingViolation(error))
            {
                // The writer lease is already ours. A lingering read handle can permit
                // recovery but temporarily deny write access to the recovered segment.
                segmentHandle = await RetryRecoveredSegmentOpenAsync(
                    activePath, options, activeOffset, cancellationToken).ConfigureAwait(false);
            }

            return new ObjectLogProbeWriter(
                options,
                durableFileSystem,
                fullRoot,
                segmentsDirectory,
                writerLease,
                segmentHandle,
                activePath,
                activeSegmentId,
                activeHeaderChecksum,
                activeOffset,
                recovery.LastLsn,
                highestSegmentId,
                recovery.RepairedTailBytes);
        }
        catch
        {
            await writerLease.DisposeAsync().ConfigureAwait(false);
            ActiveWriterRoots.TryRemove(fullRoot, out _);
            throw;
        }
    }

    public ValueTask<ObjectLogRecordAddress> AppendAsync(
        string key,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default) =>
        AppendCoreAsync(ObjectLogRecordKind.Put, key, payload, transactionId: 0, cancellationToken);

    public ValueTask<ObjectLogRecordAddress> DeleteAsync(
        string key,
        CancellationToken cancellationToken = default) =>
        AppendCoreAsync(ObjectLogRecordKind.Delete, key, ReadOnlyMemory<byte>.Empty, transactionId: 0, cancellationToken);

    internal ValueTask<ObjectLogRecordAddress> AppendTransactionalAsync(
        ObjectLogRecordKind kind,
        string key,
        ReadOnlyMemory<byte> payload,
        long transactionId,
        CancellationToken cancellationToken = default)
    {
        if (kind is not (ObjectLogRecordKind.Put or ObjectLogRecordKind.Delete))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        if (transactionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionId));
        }

        return AppendCoreAsync(kind, key, payload, transactionId, cancellationToken);
    }

    internal async ValueTask<ObjectLogRecordAddress[]> AppendBatchAsync(
        IReadOnlyList<ObjectLogAppendRequest> requests,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0)
        {
            return [];
        }

        var results = new ObjectLogRecordAddress[requests.Count];
        await AppendBatchIntoAsync(
            requests,
            requests.Count,
            results,
            cancellationToken).ConfigureAwait(false);
        return results;
    }

    internal async ValueTask AppendBatchIntoAsync(
        IReadOnlyList<ObjectLogAppendRequest> requests,
        int requestCount,
        ObjectLogRecordAddress[] results,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(results);
        if (requestCount < 0 || requestCount > requests.Count || results.Length < requestCount)
        {
            throw new ArgumentOutOfRangeException(nameof(requestCount));
        }

        if (requestCount == 0)
        {
            return;
        }

        await _appendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var pendingFrames = _pendingBatchFrames;
        var pendingAddresses = _pendingBatchAddresses;
        var pendingBytes = 0;
        try
        {
            ThrowIfUnavailable();
            for (var index = 0; index < requestCount; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var request = requests[index];
                ArgumentException.ThrowIfNullOrWhiteSpace(request.Key);
                if (request.Kind is not (ObjectLogRecordKind.Put or ObjectLogRecordKind.Delete)
                    || request.TransactionId < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(requests));
                }

                var frameLength = ObjectLogFormat.GetFrameLength(request.Key, request.Payload.Length);
                if ((_activeOffset > ObjectLogFormat.SegmentHeaderSize || pendingFrames.Count > 0)
                    && _activeOffset + pendingBytes + frameLength > _options.NormalizedMaxSegmentBytes)
                {
                    await FlushPendingFramesAsync(pendingFrames, pendingAddresses).ConfigureAwait(false);
                    pendingBytes = 0;
                    await RotateAsync().ConfigureAwait(false);
                }
                else if (pendingFrames.Count > 0
                         && pendingBytes + frameLength > _options.NormalizedMaximumCombinedWriteBytes)
                {
                    await FlushPendingFramesAsync(pendingFrames, pendingAddresses).ConfigureAwait(false);
                    pendingBytes = 0;
                }

                var address = new ObjectLogRecordAddress(
                    _activeSegmentId,
                    checked(_activeOffset + pendingBytes),
                    frameLength,
                    checked(_lastLsn + pendingFrames.Count + 1));
                pendingFrames.Add(request);
                pendingAddresses.Add(address);
                pendingBytes = checked(pendingBytes + frameLength);
                results[index] = address;
            }

            await FlushPendingFramesAsync(pendingFrames, pendingAddresses).ConfigureAwait(false);
        }
        catch
        {
            _faulted = true;
            throw;
        }
        finally
        {
            pendingFrames.Clear();
            pendingAddresses.Clear();
            _appendGate.Release();
        }
    }

    internal async ValueTask ForceRotateAsync(CancellationToken cancellationToken = default)
    {
        await _appendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable();
            cancellationToken.ThrowIfCancellationRequested();
            if (_activeOffset > ObjectLogFormat.SegmentHeaderSize)
            {
                await RotateAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            _faulted = true;
            throw;
        }
        finally
        {
            _appendGate.Release();
        }
    }

    public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        await _appendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable();
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var flushing = StoragePhaseTrace.Start();
                _durableFileSystem.FlushFile(_segmentHandle);
                StoragePhaseTrace.Flushed(StorageLog.SegmentData, flushing);
            }
            catch
            {
                _faulted = true;
                throw;
            }
        }
        finally
        {
            _appendGate.Release();
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _appendGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                if (!_faulted
                    && _options.DurabilityMode == ObjectLogDurabilityMode.Performance
                    && _options.FlushOnDispose)
                {
                    var flushing = StoragePhaseTrace.Start();
                    _durableFileSystem.FlushFile(_segmentHandle);
                    StoragePhaseTrace.Flushed(StorageLog.SegmentData, flushing);
                }
            }
            finally
            {
                _segmentHandle.Dispose();
                try
                {
                    await _writerLease.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    ActiveWriterRoots.TryRemove(_rootDirectory, out _);
                    _disposed = true;
                }
            }
        }
        finally
        {
            _appendGate.Release();
        }
    }

    private async ValueTask<ObjectLogRecordAddress> AppendCoreAsync(
        ObjectLogRecordKind kind,
        string key,
        ReadOnlyMemory<byte> payload,
        long transactionId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await _appendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable();
            cancellationToken.ThrowIfCancellationRequested();

            var frame = ObjectLogFormat.CreateFrame(
                kind,
                checked(_lastLsn + 1),
                key,
                payload.Span,
                transactionId);
            try
            {
                if (_activeOffset > ObjectLogFormat.SegmentHeaderSize
                    && _activeOffset + frame.Length > _options.NormalizedMaxSegmentBytes)
                {
                    frame.Dispose();
                    await RotateAsync().ConfigureAwait(false);
                    frame = ObjectLogFormat.CreateFrame(
                        kind,
                        checked(_lastLsn + 1),
                        key,
                        payload.Span,
                        transactionId);
                }

                var address = new ObjectLogRecordAddress(
                    _activeSegmentId,
                    _activeOffset,
                    frame.Length,
                    checked(_lastLsn + 1));
                await WriteFrameAsync(frame, forceDurable: false).ConfigureAwait(false);
                _lastLsn = address.Lsn;
                return address;
            }
            catch
            {
                _faulted = true;
                throw;
            }
            finally
            {
                frame.Dispose();
            }
        }
        finally
        {
            _appendGate.Release();
        }
    }

    private async ValueTask RotateAsync()
    {
        var nextSegmentId = checked(_highestSegmentId + 1);
        var nextPath = Path.Combine(_segmentsDirectory, ObjectLogFormat.SegmentFileName(nextSegmentId));
        var nextHeaderChecksum = await CreateSegmentAsync(
            nextPath,
            nextSegmentId,
            _activeSegmentId,
            _activeSegmentHeaderChecksum,
            _options,
            _durableFileSystem,
            CancellationToken.None).ConfigureAwait(false);

        using var seal = ObjectLogFormat.CreateFrame(
            ObjectLogRecordKind.Seal,
            checked(_lastLsn + 1),
            key: null,
            ReadOnlySpan<byte>.Empty,
            auxiliary: nextSegmentId);
        await WriteFrameAsync(seal, forceDurable: true).ConfigureAwait(false);
        _lastLsn++;

        _segmentHandle.Dispose();
        _segmentHandle = OpenSegmentHandle(nextPath, _options);
        _activeSegmentPath = nextPath;
        _activeSegmentId = nextSegmentId;
        _activeSegmentHeaderChecksum = nextHeaderChecksum;
        _activeOffset = ObjectLogFormat.SegmentHeaderSize;
        _highestSegmentId = nextSegmentId;
    }

    private async ValueTask FlushPendingFramesAsync(
        List<ObjectLogAppendRequest> frames,
        List<ObjectLogRecordAddress> addresses)
    {
        if (frames.Count == 0)
        {
            return;
        }

        var length = checked((int)(addresses[^1].Offset + addresses[^1].FrameLength - _activeOffset));
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var destination = buffer.AsMemory(0, length);
            var copied = 0;
            for (var index = 0; index < frames.Count; index++)
            {
                var request = frames[index];
                var address = addresses[index];
                ObjectLogFormat.WriteFrame(
                    destination.Span.Slice(copied, address.FrameLength),
                    request.Kind,
                    address.Lsn,
                    request.Key,
                    request.Payload.Span,
                    request.TransactionId);
                copied += address.FrameLength;
            }

            var started = StoragePhaseTrace.Start();
            await RandomAccess.WriteAsync(
                _segmentHandle,
                destination,
                _activeOffset,
                CancellationToken.None).ConfigureAwait(false);
            StoragePhaseTrace.Written(StorageLog.SegmentData, length, started, UsesWriteThrough(_options));
            _activeOffset = checked(_activeOffset + length);
            _lastLsn = addresses[^1].Lsn;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: false);
            frames.Clear();
            addresses.Clear();
        }
    }

    private async ValueTask WriteFrameAsync(ObjectLogFormat.PooledFrame frame, bool forceDurable)
    {
        var started = StoragePhaseTrace.Start();
        await RandomAccess.WriteAsync(
            _segmentHandle,
            frame.Memory,
            _activeOffset,
            CancellationToken.None).ConfigureAwait(false);
        _activeOffset += frame.Length;
        var writeAlreadySuppliesBarrier = UsesWriteThrough(_options);
        StoragePhaseTrace.Written(StorageLog.SegmentData, frame.Length, started, writeAlreadySuppliesBarrier);
        if ((forceDurable && !writeAlreadySuppliesBarrier)
            || (_options.DurabilityMode == ObjectLogDurabilityMode.Durable
                && _options.DurabilityStrategy == ObjectLogDurabilityStrategy.ExplicitFlush))
        {
            var flushing = StoragePhaseTrace.Start();
            _durableFileSystem.FlushFile(_segmentHandle);
            StoragePhaseTrace.Flushed(StorageLog.SegmentData, flushing);
        }
    }

    private static async ValueTask<uint> CreateSegmentAsync(
        string finalPath,
        long segmentId,
        long previousSegmentId,
        uint previousHeaderChecksum,
        ObjectLogProbeOptions options,
        IDurableFileSystem durableFileSystem,
        CancellationToken cancellationToken)
    {
        var header = ObjectLogFormat.CreateSegmentHeader(
            segmentId,
            previousSegmentId,
            previousHeaderChecksum,
            out var headerChecksum);
        var temporaryPath = $"{finalPath}.creating-{Guid.NewGuid():N}";

        try
        {
            using (var handle = File.OpenHandle(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.ReadWrite,
                       FileShare.Read,
                       UsesWriteThrough(options) ? FileOptions.WriteThrough : FileOptions.None))
            {
                await RandomAccess.WriteAsync(handle, header, 0, cancellationToken).ConfigureAwait(false);
                if (!UsesWriteThrough(options))
                {
                    durableFileSystem.FlushFile(handle);
                }
            }

            durableFileSystem.PublishFile(temporaryPath, finalPath);
            return headerChecksum;
        }
        catch
        {
            TryDeleteTemporary(temporaryPath);
            throw;
        }
    }

    private static bool IsWindowsSharingViolation(IOException error) =>
        OperatingSystem.IsWindows() && error.HResult == unchecked((int)0x80070020); // ERROR_SHARING_VIOLATION

    private static async ValueTask<SafeFileHandle> RetryRecoveredSegmentOpenAsync(
        string path, ObjectLogProbeOptions options, long recoveredLength, CancellationToken cancellationToken)
    {
        // Retry only the refused open, never lease acquisition, replay, repair or writes.
        // Five waits total 310 ms. A persistent conflict propagates the final OS error.
        var lastWrite = File.GetLastWriteTimeUtc(path);
        for (var delay = 10; ; delay *= 2)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            SafeFileHandle handle;
            try
            {
                handle = OpenSegmentHandle(path, options);
            }
            catch (IOException error) when (delay < 160 && IsWindowsSharingViolation(error))
            {
                continue;
            }

            try
            {
                if (RandomAccess.GetLength(handle) != recoveredLength || File.GetLastWriteTimeUtc(handle) != lastWrite)
                    throw new ObjectLogCorruptionException("The recovered segment changed before writer activation.");
                return handle;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
    }

    private static SafeFileHandle OpenSegmentHandle(string path, ObjectLogProbeOptions options) =>
        File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.Read,
            FileOptions.Asynchronous
            | FileOptions.RandomAccess
            | (UsesWriteThrough(options) ? FileOptions.WriteThrough : FileOptions.None));

    private static bool UsesWriteThrough(ObjectLogProbeOptions options) =>
        options.DurabilityMode == ObjectLogDurabilityMode.Durable
        && options.DurabilityStrategy == ObjectLogDurabilityStrategy.WriteThrough;

    private static void TryDeleteTemporary(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // A crash-only temporary is deliberately outside the recovery glob.
        }
    }

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_faulted)
        {
            throw new InvalidOperationException(
                $"The Phase 0 object-log writer for '{_rootDirectory}' is faulted and cannot acknowledge more writes.");
        }
    }
}
