using Idb.Storage.Files;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Implementation.Encryption;

namespace Idb.Libraries.Implementation.Serialization;

/// <summary>Only verified bytes can participate in a protected conflict decision or a new anchored commit.</summary>
internal interface IProtectedFileAccess
{
    IRecordRollbackAnchor? Anchor { get; }
    void ThrowIfFaulted();
    ValueTask<RecordFingerprint> VerifyUnderLockAsync(string path, byte[]? bytes, CancellationToken token);
    ValueTask<byte[]> ReadVerifiedAsync(string path, int maximumBytes, CancellationToken token);
    ValueTask VerifyMissingAsync(string path, CancellationToken token);
    /// <summary>A null prepared payload skips an update. Delete is always explicit.</summary>
    ValueTask<bool> CommitVerifiedAsync(string path, bool delete,
        Func<byte[]?, CancellationToken, ValueTask<byte[]?>> prepare, Action? afterCommit, CancellationToken token);
}

public sealed partial class CoalescingFileWriteCoordinator<TContract> : IProtectedFileAccess
    where TContract : class, IStoredContract<TContract>
{
    private readonly RecordProtection<TContract>? _protection;
    IRecordRollbackAnchor? IProtectedFileAccess.Anchor => _storagePolicy.RollbackAnchor;
    void IProtectedFileAccess.ThrowIfFaulted() => _protection?.ThrowIfFaulted();

    ValueTask<RecordFingerprint> IProtectedFileAccess.VerifyUnderLockAsync(string path, byte[]? bytes, CancellationToken token)
        => VerifyAsync(path, bytes, token);

    private ValueTask<RecordFingerprint> VerifyAsync(string path, byte[]? payload, CancellationToken token) =>
        (_protection ?? throw new InvalidOperationException("No rollback anchor configured.")).VerifyAsync(
            Path.GetFileNameWithoutExtension(path), payload, token, RecordProtection<TContract>.FileVersion(path));

    async ValueTask<byte[]> IProtectedFileAccess.ReadVerifiedAsync(string path, int maximumBytes, CancellationToken token)
    {
        // No global writer lease here. A relationship read may already have excluded writers.
        await using var guard = await _storageWriteLock.AcquireAsync(path, token).ConfigureAwait(false);
        var bytes = await ReadUnderLockAsync(path, maximumBytes, token).ConfigureAwait(false);
        await VerifyAsync(path, bytes, token).ConfigureAwait(false);
        return bytes ?? throw new FileNotFoundException("The committed record was removed.", path);
    }

    async ValueTask IProtectedFileAccess.VerifyMissingAsync(string path, CancellationToken token)
    {
        if (Directory.Exists(Path.GetDirectoryName(path)))
        {
            await using var guard = await _storageWriteLock.AcquireAsync(path, token).ConfigureAwait(false);
            await VerifyAsync(path, null, token).ConfigureAwait(false);
        }
        else await VerifyAsync(path, null, token).ConfigureAwait(false);
    }

    private static async ValueTask<byte[]?> ReadUnderLockAsync(string path, int maximumBytes, CancellationToken token)
    {
        try { return await BoundedStoredPayload.ReadFileAsync(path, maximumBytes, token).ConfigureAwait(false); }
        catch (FileNotFoundException) { return null; }
    }

    async ValueTask<bool> IProtectedFileAccess.CommitVerifiedAsync(string path, bool delete,
        Func<byte[]?, CancellationToken, ValueTask<byte[]?>> prepare, Action? afterCommit, CancellationToken token)
    {
        _protection?.ThrowIfFaulted();
        await using var writerLease = Volatile.Read(ref _localMigrationScopeActive) != 0
            ? NoopLease.Instance : await AcquireWriterLeaseAsync(token).ConfigureAwait(false);
        EnsureStorageDirectory(Path.GetDirectoryName(path)!);
        await using var guard = await _storageWriteLock.AcquireAsync(path, token).ConfigureAwait(false);
        await CommitReadyFilesUnderLockAsync(path, token).ConfigureAwait(false);
        var original = await ReadUnderLockAsync(path, _storagePolicy.NormalizedMaximumStoredObjectBytes, token).ConfigureAwait(false);
        var previous = await VerifyAsync(path, original, token).ConfigureAwait(false);
        var proposed = await prepare(original, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!delete && proposed is null) return false;
        if (delete && original is null) return false;
        _protection!.ThrowIfFaulted();
        if (delete)
        {
            FileRetentionIncarnation.Invalidate(path);
            _publication.Delete(path);
        }
        else
        {
            _ = BoundedStoredPayload.ValidateLength(proposed!.Length, _storagePolicy.NormalizedMaximumStoredObjectBytes);
            var staging = path + PendingMarker + Guid.NewGuid().ToString("N") + WritingSuffix;
            try
            {
                using (var handle = File.OpenHandle(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                           FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    var started = StoragePhaseTrace.Start();
                    await RandomAccess.WriteAsync(handle, proposed, 0, token).ConfigureAwait(false);
                    StoragePhaseTrace.Written(StorageLog.FileProposal, proposed.Length, started, writeThrough: true);
                    started = StoragePhaseTrace.Start();
                    RandomAccess.FlushToDisk(handle);
                    StoragePhaseTrace.Flushed(StorageLog.FileProposal, started);
                }
                token.ThrowIfCancellationRequested();
                _publication.Replace(staging, path);
            }
            finally { TryDelete(staging); }
        }
        // Hash the serializer's actual output. Never enroll bytes chosen by a second path lookup.
        await _protection.CommitAsync(previous, delete ? null : proposed).ConfigureAwait(false);
        afterCommit?.Invoke();
        return true;
    }
}
