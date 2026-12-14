using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Implementation.Encryption;

namespace Idb.Libraries.Implementation.Serialization;

/// <summary>Only verified bytes can participate in a protected conflict decision or a new anchored commit.</summary>
internal interface IProtectedFileAccess
{
    IRecordRollbackAnchor? Anchor { get; }
    void ThrowIfFaulted();
    RecordFingerprint VerifyUnderLock(string path, byte[]? bytes);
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

    RecordFingerprint IProtectedFileAccess.VerifyUnderLock(string path, byte[]? bytes) => Verify(path, bytes);

    private RecordFingerprint Verify(string path, byte[]? payload) =>
        (_protection ?? throw new InvalidOperationException("No rollback anchor configured.")).Verify(
            Path.GetFileNameWithoutExtension(path), payload, RecordProtection<TContract>.FileVersion(path));

    async ValueTask<byte[]> IProtectedFileAccess.ReadVerifiedAsync(string path, int maximumBytes, CancellationToken token)
    {
        // No global writer lease here. A relationship read may already have excluded writers.
        await using var guard = await _storageWriteLock.AcquireAsync(path, token).ConfigureAwait(false);
        var bytes = await ReadUnderLockAsync(path, maximumBytes, token).ConfigureAwait(false);
        Verify(path, bytes);
        return bytes ?? throw new FileNotFoundException("The committed record was removed.", path);
    }

    async ValueTask IProtectedFileAccess.VerifyMissingAsync(string path, CancellationToken token)
    {
        if (Directory.Exists(Path.GetDirectoryName(path)))
        {
            await using var guard = await _storageWriteLock.AcquireAsync(path, token).ConfigureAwait(false);
            Verify(path, null);
        }
        else Verify(path, null);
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
        CommitReadyFilesUnderLock(path);
        var original = await ReadUnderLockAsync(path, _storagePolicy.NormalizedMaximumStoredObjectBytes, token).ConfigureAwait(false);
        var previous = Verify(path, original);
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
                    await RandomAccess.WriteAsync(handle, proposed, 0, token).ConfigureAwait(false);
                    RandomAccess.FlushToDisk(handle);
                }
                token.ThrowIfCancellationRequested();
                _publication.Replace(staging, path);
            }
            finally { TryDelete(staging); }
        }
        // Hash the serializer's actual output. Never enroll bytes chosen by a second path lookup.
        _protection.Commit(previous, delete ? null : proposed);
        afterCommit?.Invoke();
        return true;
    }
}
