// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Globalization;
using System.IO.Enumeration;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Engine.Storage.Files;

/// <summary>
/// Coordinates last-write-wins file replacement across processes.
/// </summary>
public sealed partial class CoalescingFileWriteCoordinator<TContract> : IFileWriterBatchSource, IRelationshipFileLease, IFileReadBarrier, IStorageCommitDiagnostics
    where TContract : class, IStoredContract<TContract>
{
    private const string PendingMarker = GuardedFileProposals.Marker;
    private const string WritingSuffix = ".writing";
    private const string ReadySuffix = GuardedFileProposals.Suffix;
    private const string DeleteReadySuffix = ".delete.ready";
    private readonly IStorageWriteLock _storageWriteLock;
    bool IConditionalFileWriteCoordinator.SupportsNoChange => true;
    bool IConditionalFileWriteCoordinator.SupportsRetainedCapture => true;
    bool IConditionalFileWriteCoordinator.FlushesDurableProposals => _storagePolicy.DurabilityMode == StorageDurabilityMode.Durable;
    private readonly StoragePolicy _storagePolicy;
    public StorageCommitInfo CommitInfo { get; }
    private readonly IFilePublication _publication;
    private readonly IFileLeaseValidation _leaseValidation;
    private readonly GuardedFileProposals? _guardedProposals;
    private bool _leasesValidated;
    private readonly string _storageRoot;
    private readonly StringComparer _pathComparer;
    private readonly HashSet<string> _durableDirectories = new(StringComparer.Ordinal);
    private readonly object _directoryGate = new();
    private int _localMigrationScopeActive;

    ValueTask<IAsyncDisposable?> IFileReadBarrier.TryEnterAfterMissAsync(string path, CancellationToken token)
        => _storageWriteLock is IFileReadBarrier barrier
            ? barrier.TryEnterAfterMissAsync(path, token) : default;

    private void RejectRawMutationInRevisionStore()
    {
        if (_protection is not null || File.Exists(Path.Combine(_storageRoot, ".idb-revision-clock")))
            throw new NotSupportedException("Raw proposal writes/deletes cannot mutate a revision-managed store. Use the conditional envelope write path. Raw encoding replacement is trusted maintenance only.");
    }

    public async ValueTask<bool> CommitEnvelopeAsync(string payloadPath, bool delete,
        Func<string?, string, CancellationToken, ValueTask> prepareAsync, CancellationToken cancellationToken = default, Action? afterCommit = null)
    {
        await using var writerLease = Volatile.Read(ref _localMigrationScopeActive) != 0
            ? NoopLease.Instance : await AcquireWriterLeaseAsync(cancellationToken).ConfigureAwait(false);
        return await CommitEnvelopeCoreAsync(payloadPath, delete, prepareAsync, cancellationToken, afterCommit).ConfigureAwait(false);
    }

    public ValueTask<bool> CommitEnvelopeAsync(string payloadPath, bool delete,
        Func<string?, string, CancellationToken, ValueTask> prepareAsync, CancellationToken cancellationToken, Action? afterCommit, Func<bool>? shouldCommit)
        => shouldCommit is null ? CommitEnvelopeAsync(payloadPath, delete, prepareAsync, cancellationToken, afterCommit)
            : CommitEnvelopeWithOutcomeAsync(payloadPath, delete, prepareAsync, cancellationToken, afterCommit, shouldCommit);

    private async ValueTask<bool> CommitEnvelopeWithOutcomeAsync(string payloadPath, bool delete,
        Func<string?, string, CancellationToken, ValueTask> prepareAsync, CancellationToken cancellationToken, Action? afterCommit, Func<bool> shouldCommit)
    {
        await using var writerLease = Volatile.Read(ref _localMigrationScopeActive) != 0
            ? NoopLease.Instance : await AcquireWriterLeaseAsync(cancellationToken).ConfigureAwait(false);
        return await CommitEnvelopeCoreAsync(payloadPath, delete, prepareAsync, cancellationToken, afterCommit, shouldCommit).ConfigureAwait(false);
    }

    private async ValueTask<bool> CommitEnvelopeCoreAsync(string payloadPath, bool delete,
        Func<string?, string, CancellationToken, ValueTask> prepareAsync, CancellationToken cancellationToken, Action? afterCommit, Func<bool>? shouldCommit = null)
    {
        if (_protection is not null) throw new NotSupportedException("This store requires verified file commits.");
        if (!_storagePolicy.UseSidecarWriteLocks)
            throw new NotSupportedException("Revision enforcement requires File sidecar write locks in every durability mode.");
        EnsureStorageDirectory(Path.GetDirectoryName(payloadPath)!);
        await using var guard = await _storageWriteLock.AcquireAsync(payloadPath, cancellationToken).ConfigureAwait(false);
        await CommitReadyFilesUnderLockAsync(payloadPath, cancellationToken).ConfigureAwait(false);
        var exists = File.Exists(payloadPath);
        var staging = payloadPath + PendingMarker + Guid.NewGuid().ToString("N") + WritingSuffix;
        try
        {
            await prepareAsync(exists ? payloadPath : null, staging, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (shouldCommit?.Invoke() == false) return exists;
            if (delete && exists) FileRetentionIncarnation.Invalidate(payloadPath);
            if (_storagePolicy.DurabilityMode == InterfaceDB.Engine.Storage.StorageDurabilityMode.Durable)
            {
                if (delete) _publication.Delete(payloadPath);
                else PublishDurable(staging, payloadPath);
            }
            else if (delete) File.Delete(payloadPath);
            else File.Move(staging, payloadPath, overwrite: true);
            afterCommit?.Invoke();
            return exists;
        }
        finally { TryDelete(staging); }
    }

    public async ValueTask InspectCommittedAsync(string payloadPath, Func<string?, CancellationToken, ValueTask> inspect,
        CancellationToken cancellationToken = default)
    {
        if (!_storagePolicy.UseSidecarWriteLocks) throw new NotSupportedException("Retained File editing requires sidecar locks.");
        await using var writer = Volatile.Read(ref _localMigrationScopeActive) != 0
            ? NoopLease.Instance : await AcquireWriterLeaseAsync(cancellationToken).ConfigureAwait(false);
        EnsureStorageDirectory(Path.GetDirectoryName(payloadPath)!);
        await using var guard = await _storageWriteLock.AcquireAsync(payloadPath, cancellationToken).ConfigureAwait(false);
        await CommitReadyFilesUnderLockAsync(payloadPath, cancellationToken).ConfigureAwait(false);
        await inspect(File.Exists(payloadPath) ? payloadPath : null, cancellationToken).ConfigureAwait(false);
    }

    public CoalescingFileWriteCoordinator(
        IStorageWriteLock storageWriteLock,
        IDbContractConfigDto<TContract> contractConfig,
        StoragePolicy storagePolicy)
        : this(storageWriteLock, contractConfig, storagePolicy, null)
    {
    }

    public CoalescingFileWriteCoordinator(
        IStorageWriteLock storageWriteLock,
        IDbContractConfigDto<TContract> contractConfig,
        StoragePolicy storagePolicy, IFilePublication? publication)
        : this(storageWriteLock, contractConfig, storagePolicy, publication, null)
    {
    }

    public CoalescingFileWriteCoordinator(
        IStorageWriteLock storageWriteLock,
        IDbContractConfigDto<TContract> contractConfig,
        StoragePolicy storagePolicy, IFilePublication? publication, IFileLeaseValidation? leaseValidation)
        : this(storageWriteLock, contractConfig, storagePolicy, publication, leaseValidation, ReadyFileDirectory.Instance)
    {
    }

    internal CoalescingFileWriteCoordinator(
        IStorageWriteLock storageWriteLock, IDbContractConfigDto<TContract> contractConfig,
        StoragePolicy storagePolicy, IFilePublication? publication, IFileLeaseValidation? leaseValidation,
        IReadyFileDirectory readyFiles)
    {
        _publication = publication ?? PlatformFilePublication.Instance;
        _storageWriteLock = storageWriteLock ?? throw new ArgumentNullException(nameof(storageWriteLock));
        _storagePolicy = storagePolicy ?? throw new ArgumentNullException(nameof(storagePolicy));
        storagePolicy.Writes.Validate(storagePolicy.DurabilityMode == StorageDurabilityMode.Durable
            || storagePolicy.RollbackAnchor is not null);
        _storageRoot = Path.GetFullPath(contractConfig?.DataRoot
            ?? throw new InvalidOperationException("Contract configuration must supply a DataRoot directory."));
        _protection = RecordProtection<TContract>.For(contractConfig, "file", _storagePolicy);
        if (_protection is not null && !_storagePolicy.UseSidecarWriteLocks)
            throw new NotSupportedException("Rollback protection requires File sidecar write locks.");
        EnsureStorageDirectory(_storageRoot);
        CommitInfo = CommitSelection.Open(_storageRoot, _publication.FileSystem, StorageLog.FileProposal,
            storagePolicy.CommitMethod, performance: _protection is null && storagePolicy.DurabilityMode == StorageDurabilityMode.Performance,
            writes: storagePolicy.Writes);
        _leaseValidation = leaseValidation ?? PlatformFileLeaseValidation.Instance;
        _pathComparer = FileSystemPathIdentity.ResolveComparer(_storageRoot);
        // A targeted file-name lookup is cheap on Windows. Keep the original
        // provider match rules on case-folding and unqualified filesystems.
        if (OperatingSystem.IsLinux() && !_pathComparer.Equals("a", "A"))
            _guardedProposals = new(readyFiles);
    }

    private void EnsureStorageDirectory(string path)
    {
        if (_storagePolicy.DurabilityMode != InterfaceDB.Engine.Storage.StorageDurabilityMode.Durable)
        {
            Directory.CreateDirectory(path);
            return;
        }
        lock (_directoryGate)
        {
            if (_durableDirectories.Contains(path) && Directory.Exists(path)) return;
            _publication.EnsureDirectory(path);
            // A failed barrier must be retried, including when it already created the path.
            _durableDirectories.Add(path);
        }
    }

    string IRelationshipFileLease.Root => Path.TrimEndingDirectorySeparator(_storageRoot);

    ValueTask<IAsyncDisposable> IRelationshipFileLease.AcquireReadAsync(CancellationToken cancellationToken)
        => AcquireExclusiveStoreAsync(migration: false, cancellationToken);

    public ValueTask<IAsyncDisposable> AcquireMigrationScopeAsync(CancellationToken cancellationToken = default)
        => AcquireExclusiveStoreAsync(migration: true, cancellationToken);

    private async ValueTask<IAsyncDisposable> AcquireExclusiveStoreAsync(bool migration, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_storageRoot);
        ValidateLeaseSupport();
        var migrationLockPath = Path.Combine(_storageRoot, ".idb-migration.lock");
        var migrationLock = await AcquireExclusiveLeaseAsync(migrationLockPath, cancellationToken).ConfigureAwait(false);

        try
        {
            var deadline = DateTimeOffset.UtcNow + _storagePolicy.NormalizedWriteLockTimeout;
            while (HasActiveWriterLeases())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    throw new TimeoutException("Timed out waiting for active file writers before migration.");
                }

                await Task.Delay(_storagePolicy.NormalizedWriteLockRetryDelay, cancellationToken).ConfigureAwait(false);
            }

            // A read lease must also exclude this instance's own writers. Only migration
            // needs to perform writes under its existing exclusive lease.
            if (!migration) return migrationLock;
            Interlocked.Exchange(ref _localMigrationScopeActive, 1);
            return new MigrationLease(this, migrationLock);
        }
        catch
        {
            await migrationLock.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask<bool> PublishAndCommitAsync(
        string payloadPath,
        bool requireNewPayload,
        Func<string, CancellationToken, ValueTask> writeProposalAsync,
        CancellationToken cancellationToken = default)
    {
        RejectRawMutationInRevisionStore();
        if (string.IsNullOrWhiteSpace(payloadPath))
        {
            throw new ArgumentException("Payload path cannot be null or whitespace.", nameof(payloadPath));
        }

        ArgumentNullException.ThrowIfNull(writeProposalAsync);

        await using var writerLease = Volatile.Read(ref _localMigrationScopeActive) != 0
            ? NoopLease.Instance
            : await AcquireWriterLeaseAsync(cancellationToken).ConfigureAwait(false);

        return await PublishAndCommitCoreAsync(payloadPath, requireNewPayload, writeProposalAsync, cancellationToken)
            .ConfigureAwait(false);
    }

    async ValueTask<IFileWriterBatch> IFileWriterBatchSource.AcquireWriterBatchScopeAsync(CancellationToken cancellationToken)
    {
        var writerLease = Volatile.Read(ref _localMigrationScopeActive) != 0
            ? NoopLease.Instance
            : await AcquireWriterLeaseAsync(cancellationToken).ConfigureAwait(false);
        return new WriterBatchScope(this, writerLease);
    }

    private async ValueTask<bool> PublishAndCommitCoreAsync(
        string payloadPath,
        bool requireNewPayload,
        Func<string, CancellationToken, ValueTask> writeProposalAsync,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(payloadPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            EnsureStorageDirectory(directory);
        }

        if (requireNewPayload)
        {
            return await CreateNewPayloadAsync(
                payloadPath,
                writeProposalAsync,
                cancellationToken).ConfigureAwait(false);
        }

        var writingPath = payloadPath + PendingMarker + Guid.NewGuid().ToString("N") + WritingSuffix;
        try
        {
            await writeProposalAsync(writingPath, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var readyPath = StageReady(writingPath, payloadPath);
            var canonicalProposal = await DrainPendingWritesCoreAsync(payloadPath, cancellationToken, readyPath).ConfigureAwait(false);
            return _pathComparer.Equals(canonicalProposal, readyPath);
        }
        catch
        {
            TryDelete(writingPath);
            throw;
        }
    }

    public async ValueTask<bool> DeleteAndCommitAsync(
        string payloadPath,
        CancellationToken cancellationToken = default)
    {
        RejectRawMutationInRevisionStore();
        if (string.IsNullOrWhiteSpace(payloadPath))
        {
            throw new ArgumentException("Payload path cannot be null or whitespace.", nameof(payloadPath));
        }

        await using var writerLease = await AcquireWriterLeaseAsync(cancellationToken).ConfigureAwait(false);

        var directory = Path.GetDirectoryName(payloadPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            EnsureStorageDirectory(directory);
        }

        var hadActiveStorage = File.Exists(payloadPath)
            || EnumerateReadyFiles(payloadPath).Any(path => !IsDeleteProposal(path));
        var deleteProposal = CreateDeleteReadyPath(payloadPath);
        var writingPath = payloadPath + PendingMarker + Guid.NewGuid().ToString("N") + ".delete" + WritingSuffix;
        try
        {
            using (var stream = new FileStream(
                writingPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 1,
                FileOptions.WriteThrough))
            {
                stream.Flush();
                _publication.FlushFile(stream.SafeFileHandle);
            }

            File.Move(writingPath, deleteProposal);
        }
        catch
        {
            TryDelete(writingPath);
            throw;
        }

        try
        {
            var canonicalProposal = await DrainPendingWritesCoreAsync(payloadPath, cancellationToken).ConfigureAwait(false);
            return hadActiveStorage
                && _pathComparer.Equals(canonicalProposal, deleteProposal);
        }
        catch
        {
            TryDelete(deleteProposal);
            throw;
        }
    }

    public async ValueTask<bool> ReplaceIfUnchangedAsync(
        string payloadPath,
        ReadOnlyMemory<byte> expectedPayload,
        ReadOnlyMemory<byte> replacementPayload,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(payloadPath))
        {
            throw new ArgumentException("Payload path cannot be null or whitespace.", nameof(payloadPath));
        }

        _ = BoundedPayloadStream.ValidateLength(
            expectedPayload.Length,
            _storagePolicy.NormalizedMaximumStoredObjectBytes);
        _ = BoundedPayloadStream.ValidateLength(
            replacementPayload.Length,
            _storagePolicy.NormalizedMaximumStoredObjectBytes);
        if (_protection is not null)
            return await ((IProtectedFileAccess)this).CommitVerifiedAsync(payloadPath, delete: false,
                (current, _) => ValueTask.FromResult(current is not null && current.AsSpan().SequenceEqual(expectedPayload.Span)
                    ? replacementPayload.ToArray() : null), null, cancellationToken).ConfigureAwait(false);

        await using var writerLease = Volatile.Read(ref _localMigrationScopeActive) != 0
            ? NoopLease.Instance
            : await AcquireWriterLeaseAsync(cancellationToken).ConfigureAwait(false);
        await using var writeLock = await _storageWriteLock
            .AcquireAsync(payloadPath, cancellationToken)
            .ConfigureAwait(false);

        await CommitReadyFilesUnderLockAsync(payloadPath, cancellationToken).ConfigureAwait(false);
        if (!File.Exists(payloadPath))
        {
            return false;
        }

        var currentPayload = await BoundedStoredPayload
            .ReadFileAsync(
                payloadPath,
                _storagePolicy.NormalizedMaximumStoredObjectBytes,
                cancellationToken)
            .ConfigureAwait(false);
        if (!currentPayload.AsSpan().SequenceEqual(expectedPayload.Span))
        {
            return false;
        }

        var writingPath = payloadPath + PendingMarker + Guid.NewGuid().ToString("N") + WritingSuffix;
        try
        {
            await File.WriteAllBytesAsync(writingPath, replacementPayload, cancellationToken).ConfigureAwait(false);
            var readyPath = StageReady(writingPath, payloadPath, forceFlush: true);
            CommitProposal(readyPath, payloadPath, stagedHere: true);
            return true;
        }
        catch
        {
            TryDelete(writingPath);
            throw;
        }
    }

    private async ValueTask<bool> CreateNewPayloadAsync(
        string payloadPath,
        Func<string, CancellationToken, ValueTask> writeProposalAsync,
        CancellationToken cancellationToken)
    {
        await using var writeLock = await _storageWriteLock
            .AcquireAsync(payloadPath, cancellationToken)
            .ConfigureAwait(false);

        await CommitReadyFilesUnderLockAsync(payloadPath, cancellationToken).ConfigureAwait(false);
        if (File.Exists(payloadPath))
        {
            throw new StorageObjectAlreadyExistsException(payloadPath);
        }

        var writingPath = payloadPath + PendingMarker + Guid.NewGuid().ToString("N") + WritingSuffix;
        try
        {
            await writeProposalAsync(writingPath, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var readyPath = StageReady(writingPath, payloadPath);
            CommitProposal(readyPath, payloadPath, stagedHere: true);
            return true;
        }
        catch
        {
            TryDelete(writingPath);
            throw;
        }
    }

    public async ValueTask DrainPendingWritesAsync(
        string storageRoot,
        string payloadExtension,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(storageRoot) || !Directory.Exists(storageRoot))
        {
            return;
        }

        var extension = payloadExtension.StartsWith(".", StringComparison.Ordinal)
            ? payloadExtension
            : "." + payloadExtension;

        var payloadPaths = new HashSet<string>(_pathComparer);
        var writingPaths = new List<string>();
        var comparison = _pathComparer.Equals("a", "A") ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // Filter on the directory entry's name before allocating full paths for ordinary payloads.
        var pendingFiles = new FileSystemEnumerable<string>(storageRoot,
            static (ref FileSystemEntry entry) => entry.ToFullPath(),
            new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = 0 })
        {
            ShouldRecursePredicate = (ref FileSystemEntry entry) => !entry.FileName.Equals(RetainedHistoryNamespace.DirectoryName, StringComparison.OrdinalIgnoreCase),
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory
                && (entry.FileName.EndsWith(ReadySuffix, comparison) || entry.FileName.EndsWith(WritingSuffix, comparison))
        };
        foreach (var path in pendingFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var suffix = Path.GetExtension(path);
            if (_pathComparer.Equals(suffix, ReadySuffix))
            {
                var payload = TryGetPayloadPath(path);
                if (payload is not null && payload.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                {
                    payloadPaths.Add(payload);
                }
            }
            else if (_pathComparer.Equals(suffix, WritingSuffix))
            {
                writingPaths.Add(path);
            }
        }

        foreach (var payloadPath in payloadPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await DrainPendingWritesAsync(payloadPath, cancellationToken).ConfigureAwait(false);
        }

        CleanupStaleWritingFiles(writingPaths);
    }

    public async ValueTask DrainPendingWritesAsync(
        string payloadPath,
        CancellationToken cancellationToken = default)
    {
        // Recovery can publish a complete proposal just like a normal writer. A second
        // store opening this directory must respect any active exclusive read.
        await using var writerLease = Volatile.Read(ref _localMigrationScopeActive) != 0
            ? NoopLease.Instance : await AcquireWriterLeaseAsync(cancellationToken).ConfigureAwait(false);
        _ = await DrainPendingWritesCoreAsync(payloadPath, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<string?> DrainPendingWritesCoreAsync(
        string payloadPath,
        CancellationToken cancellationToken,
        string? stagedHere = null)
    {
        if (string.IsNullOrWhiteSpace(payloadPath))
        {
            throw new ArgumentException("Payload path cannot be null or whitespace.", nameof(payloadPath));
        }

        await using var writeLock = await _storageWriteLock
            .AcquireAsync(payloadPath, cancellationToken)
            .ConfigureAwait(false);

        string? canonicalProposal = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var readyFiles = EnumerateReadyFiles(payloadPath);
            if (readyFiles.Length == 0)
            {
                return canonicalProposal;
            }

            var newest = readyFiles[^1];
            CommitProposal(newest, payloadPath, _pathComparer.Equals(newest, stagedHere));
            canonicalProposal = newest;

            foreach (var obsolete in readyFiles)
            {
                if (!_pathComparer.Equals(obsolete, newest))
                {
                    TryDelete(obsolete);
                }
            }
        }
    }

    private async ValueTask<string?> CommitReadyFilesUnderLockAsync(string payloadPath, CancellationToken token)
    {
        string[] readyFiles;
        if (_guardedProposals is not null && Path.IsPathFullyQualified(payloadPath)
            && Path.GetDirectoryName(payloadPath) is { } directory && Directory.Exists(directory)
            && Path.GetFileName(payloadPath) is { } name && name.AsSpan().IndexOfAny("*?<>\"\\") < 0)
        {
            var lookup = _guardedProposals.FindAsync(directory, name);
            readyFiles = lookup.IsCompletedSuccessfully ? lookup.Result
                : await lookup.AsTask().WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        else readyFiles = EnumerateReadyFiles(payloadPath);
        if (readyFiles.Length == 0)
        {
            return null;
        }

        var newest = readyFiles[^1];
        CommitProposal(newest, payloadPath);
        foreach (var obsolete in readyFiles)
        {
            if (!_pathComparer.Equals(obsolete, newest))
            {
                TryDelete(obsolete);
            }
        }

        return newest;
    }

    private static string CreateReadyPath(string payloadPath)
    {
        var publishedTicks = DateTimeOffset.UtcNow.UtcTicks
            .ToString("D19", CultureInfo.InvariantCulture);
        return payloadPath + PendingMarker + publishedTicks + "." + Guid.NewGuid().ToString("N") + ReadySuffix;
    }

    private static string CreateDeleteReadyPath(string payloadPath)
    {
        var publishedTicks = DateTimeOffset.UtcNow.UtcTicks
            .ToString("D19", CultureInfo.InvariantCulture);
        return payloadPath + PendingMarker + publishedTicks + "." + Guid.NewGuid().ToString("N") + DeleteReadySuffix;
    }

    private async ValueTask<IAsyncDisposable> AcquireWriterLeaseAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_storageRoot);
        ValidateLeaseSupport();
        var migrationLockPath = Path.Combine(_storageRoot, ".idb-migration.lock");
        var deadline = DateTimeOffset.UtcNow + _storagePolicy.NormalizedWriteLockTimeout;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for migration to release the storage write scope.");
            }

            if (File.Exists(migrationLockPath))
            {
                TryDeleteStaleLease(migrationLockPath);
                await Task.Delay(_storagePolicy.NormalizedWriteLockRetryDelay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var writerLockPath = Path.Combine(_storageRoot, ".idb-writer." + Guid.NewGuid().ToString("N") + ".lock");
            var writerLease = await AcquireExclusiveLeaseAsync(writerLockPath, cancellationToken).ConfigureAwait(false);
            if (!File.Exists(migrationLockPath))
            {
                return writerLease;
            }

            await writerLease.DisposeAsync().ConfigureAwait(false);

            await Task.Delay(_storagePolicy.NormalizedWriteLockRetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    private void ValidateLeaseSupport()
    {
        if (Volatile.Read(ref _leasesValidated)) return;
        lock (_directoryGate)
        {
            if (_leasesValidated) return;
            _leaseValidation.RequireExclusiveHandles(_storageRoot);
            Volatile.Write(ref _leasesValidated, true);
        }
    }

    private async ValueTask<IAsyncDisposable> AcquireExclusiveLeaseAsync(
        string lockPath,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + _storagePolicy.NormalizedWriteLockTimeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var stream = new FileStream(
                    lockPath,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.DeleteOnClose);
                return new FileLease(lockPath, stream);
            }
            catch (IOException)
            {
                TryDeleteStaleLease(lockPath);
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    throw new TimeoutException($"Timed out acquiring storage lease '{lockPath}'.");
                }

                await Task.Delay(_storagePolicy.NormalizedWriteLockRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private bool HasActiveWriterLeases()
    {
        var active = false;
        foreach (var path in Directory.EnumerateFiles(_storageRoot, ".idb-writer.*.lock", SearchOption.TopDirectoryOnly))
        {
            TryDeleteStaleLease(path);
            if (File.Exists(path))
            {
                active = true;
            }
        }

        return active;
    }

    private void TryDeleteStaleLease(string path)
    {
        try
        {
            // Every supported writer holds FileShare.None for the lease lifetime. An
            // exclusive open proves the holder is gone, irrespective of wall-clock age.
            // Delete while still owning the handle; never close then unlink a replacement.
            using var abandoned = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch
        {
            // A live process may still hold the lease.
        }
    }

    private static string[] EnumerateReadyFiles(string payloadPath)
    {
        var directory = Path.GetDirectoryName(payloadPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return Array.Empty<string>();
        }

        var pattern = Path.GetFileName(payloadPath) + PendingMarker + "*" + ReadySuffix;
        var started = StoragePhaseTrace.Start();
        var result = Directory
            .EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly)
            .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
            .ToArray();
        StoragePhaseTrace.Scanned(started, 1);
        return result;
    }

    private static string? TryGetPayloadPath(string proposalPath)
    {
        var markerIndex = proposalPath.LastIndexOf(PendingMarker, StringComparison.OrdinalIgnoreCase);
        return markerIndex <= 0 ? null : proposalPath[..markerIndex];
    }

    private void CleanupStaleWritingFiles(IEnumerable<string> writingPaths)
    {
        var staleBefore = DateTimeOffset.UtcNow - _storagePolicy.NormalizedStaleWriteLockTimeout;
        foreach (var path in writingPaths)
        {
            try
            {
                if (File.GetLastWriteTimeUtc(path) <= staleBefore.UtcDateTime)
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // A live writer may still own the file.
            }
        }
    }

    // A ready file is eligible for recovery. Synchronize before exposing that
    // name, even when an application supplied the proposal writer.
    private string StageReady(string writingPath, string payloadPath, bool forceFlush = false)
    {
        if (forceFlush || _storagePolicy.DurabilityMode == StorageDurabilityMode.Durable)
            FlushProposal(writingPath);
        var ready = CreateReadyPath(payloadPath);
        File.Move(writingPath, ready);
        return ready;
    }

    private void FlushProposal(string staged)
    {
        using var file = File.OpenHandle(staged, FileMode.Open, FileAccess.Write, FileShare.None);
        var started = StoragePhaseTrace.Start();
        _publication.FlushFile(file);
        StoragePhaseTrace.Flushed(StorageLog.FileProposal, started);
    }

    private void PublishDurable(string staged, string destination, bool stagedHere = false)
    {
        // A recovered file can come from an older writer. Only the proposal
        // synchronized by this very call can skip the file flush.
        if (!stagedHere) FlushProposal(staged);
        _publication.Replace(staged, destination);
    }

    private void CommitProposal(string proposalPath, string payloadPath, bool stagedHere = false)
    {
        if (_protection is not null)
            throw new RecordRollbackException(); // No trusted commit receipt exists for raw pending bytes.
        if (_storagePolicy.DurabilityMode == InterfaceDB.Engine.Storage.StorageDurabilityMode.Durable)
        {
            if (IsDeleteProposal(proposalPath)) { _publication.Delete(payloadPath); TryDelete(proposalPath); }
            else PublishDurable(proposalPath, payloadPath, stagedHere);
            return;
        }
        if (IsDeleteProposal(proposalPath))
        {
            TryDelete(payloadPath);
            TryDelete(proposalPath);
            return;
        }

        if (File.Exists(payloadPath))
        {
            File.Move(proposalPath, payloadPath, overwrite: true);
            return;
        }

        File.Move(proposalPath, payloadPath);
    }

    private static bool IsDeleteProposal(string proposalPath)
        => proposalPath.EndsWith(DeleteReadySuffix, StringComparison.OrdinalIgnoreCase);

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private sealed class FileLease : IAsyncDisposable
    {
        private readonly FileStream _stream;
        private int _disposed;

        public FileLease(string path, FileStream stream)
        {
            _stream = stream;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await _stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    // An explicit scope is owned by one bounded writer window and disposed only after all of its
    // workers finish. It does not flow to callbacks or unrelated writes via ambient state.
    private sealed class WriterBatchScope(
        CoalescingFileWriteCoordinator<TContract> owner,
        IAsyncDisposable writerLease) : IFileWriterBatch
    {
        private int _disposed;

        public ValueTask<bool> CommitEnvelopeAsync(string path, bool delete,
            Func<string?, string, CancellationToken, ValueTask> prepare, CancellationToken token, Action? afterCommit, Func<bool>? shouldCommit = null)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return owner.CommitEnvelopeCoreAsync(path, delete, prepare, token, afterCommit, shouldCommit);
        }

        public ValueTask DisposeAsync()
            => Interlocked.Exchange(ref _disposed, 1) == 0 ? writerLease.DisposeAsync() : ValueTask.CompletedTask;
    }

    private sealed class MigrationLease : IAsyncDisposable
    {
        private readonly CoalescingFileWriteCoordinator<TContract> _owner;
        private readonly IAsyncDisposable _inner;
        private int _disposed;

        public MigrationLease(CoalescingFileWriteCoordinator<TContract> owner, IAsyncDisposable inner)
        {
            _owner = owner;
            _inner = inner;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Interlocked.Exchange(ref _owner._localMigrationScopeActive, 0);
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class NoopLease : IAsyncDisposable
    {
        public static NoopLease Instance { get; } = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
