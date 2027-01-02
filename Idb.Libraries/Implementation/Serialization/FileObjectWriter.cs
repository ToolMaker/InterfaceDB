// Copyright (c) 2025-2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Adapters.Files
{
    // Repository-owned writers release their own resources. Externally owned
    // injected writers must not be disposed just because they implement IDisposable.
    internal interface IRepositoryOwnedFileWriter : IDisposable { }

    internal interface IFileIndexWriter<T> where T : class, IStoredContract<T>
    {
        RelationshipPublication<T>? IndexPublication { get; }
    }

    public partial class FileObjectWriter<TContract> : IObjectWriter<TContract>, IFileIndexWriter<TContract>, IEnvelopeDeleteWriter<TContract>, IRetainedVersionStore<TContract>, IRepositoryOwnedFileWriter, ICoordinatedFileAccess, IRevisionFloor
        where TContract : class, IStoredContract<TContract>
    {
        private static readonly ConcurrentDictionary<string, byte> _ensuredDirs = new();
        private static readonly ConcurrentDictionary<string, IdentitySemaphoreEntry> _identitySemaphores = new(
            StringComparer.Ordinal);
        private IObjectSerializer<TContract> _serializer;
        private readonly IEnvelopeLifecycle<TContract> _envelopeLifecycle;
        private readonly SemaphoreSlim? _writeSemaphore;
        private readonly StoragePolicy _storagePolicy;
        private readonly IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>> _envelopes;
        private readonly IDbContractConfigDto<TContract> _contractConfig;
        private readonly IFileWriteCoordinator _fileWriteCoordinator;
        private readonly IProtectedFileAccess? _protected;
        IFileWriteCoordinator ICoordinatedFileAccess.Coordinator => _fileWriteCoordinator;
        private readonly IEnvelopeStorageIdentityFactory<TContract> _storageIdentityFactory;
        private readonly string _identityLockScope;
        private readonly StringComparer _pathComparer;
        private readonly EnvelopeWriteCoordinator<TContract> _revisions;
        long IRevisionFloor.ReadRevisionFloor() => _revisions.ReadRevisionFloor();

        internal RelationshipPublication<TContract>? IndexPublication { get; init; }
        RelationshipPublication<TContract>? IFileIndexWriter<TContract>.IndexPublication => IndexPublication;
        internal IFileRecordReader RecordReader { get; init; } = FileRecordStorage.Instance;
        internal IScalarSnapshotCache<TContract>? CacheCopies { get; init; }
        internal IFileProposalWriter ProposalWriter { get; init; } = FileRecordStorage.Instance;
        internal IDurableFileSystem ProposalFileSystem { get; init; } = DurableFileSystem.Instance;

        public FileObjectWriter(IObjectSerializer<TContract> serializer,
            IEnvelopeLifecycle<TContract> envelopeLifecycle,
            IDbContractConfigDto<TContract> contractConfig,
            StoragePolicy storagePolicy,
            IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>> envelopes,
            IFileWriteCoordinator fileWriteCoordinator,
            IEnvelopeStorageIdentityFactory<TContract> storageIdentityFactory,
            IWriteConflictStrategy<TContract>? writeConflictStrategy = null)
        {
            _serializer = serializer;
            _envelopes = envelopes ?? throw new ArgumentNullException(nameof(envelopes));
            _envelopeLifecycle = envelopeLifecycle ?? throw new ArgumentNullException(nameof(envelopeLifecycle));
            _contractConfig = contractConfig ?? throw new ArgumentNullException(nameof(contractConfig));
            _fileWriteCoordinator = fileWriteCoordinator ?? throw new ArgumentNullException(nameof(fileWriteCoordinator));
            _storageIdentityFactory = storageIdentityFactory ?? throw new ArgumentNullException(nameof(storageIdentityFactory));
            _storagePolicy = storagePolicy ?? throw new ArgumentNullException(nameof(storagePolicy));
            _identityLockScope = Path.GetFullPath(_contractConfig.DataRoot
                ?? throw new InvalidOperationException("Contract configuration must supply a DataRoot directory."));
            _pathComparer = FileSystemPathIdentity.ResolveComparer(_identityLockScope);
            if (storagePolicy.RollbackAnchor is not null)
            {
                _protected = fileWriteCoordinator as IProtectedFileAccess;
                if (_protected?.Anchor != storagePolicy.RollbackAnchor)
                    throw new NotSupportedException("The File coordinator must enforce the configured rollback anchor.");
            }
            if (storagePolicy.RetainedVersions is { } retention)
            {
                retention.Validate(); _editing = new(serializer, envelopeLifecycle, CreateSerializerContext);
                _retention = new(_identityLockScope, retention, _ => ValueTask.FromResult<IDisposable>(HistoryRead.Instance),
                    (_, _, _) => throw new InvalidOperationException("A File baseline must be archived before reading."),
                    maximumPayloadBytes: _storagePolicy.NormalizedMaximumStoredObjectBytes);
            }
            _mayResolve = writeConflictStrategy is { ComparesRevisionsOnly: false };
            _revisions = new(
                _identityLockScope,
                serializer,
                envelopeLifecycle,
                writeConflictStrategy,
                _editing,
                CreateSerializerContext);
            var normalizedConcurrency = _storagePolicy.NormalizedConcurrency;
            _writeSemaphore = (normalizedConcurrency > 1 && _storagePolicy.UseWriterSemaphore)
                ? new SemaphoreSlim(normalizedConcurrency, normalizedConcurrency)
                : null;
        }

        public ValueTask<TContract> WriteAsync(
        TContract objectInstance,
        CancellationToken cancellationToken = default)
            => WriteCoreAsync(objectInstance, batchScope: null, cancellationToken);

        private ValueTask<TContract> WriteCoreAsync(
            TContract objectInstance,
            IFileWriterBatch? batchScope,
            CancellationToken cancellationToken)
            => !DatabaseTelemetryOperation.IsEnabled(_storagePolicy.Telemetry) ? WriteCoreAsyncUnobserved(objectInstance, batchScope, cancellationToken)
                : WriteCoreAsyncObserved(objectInstance, batchScope, cancellationToken);

        private ValueTask<TContract> WriteCoreAsyncObserved(
            TContract objectInstance,
            IFileWriterBatch? batchScope,
            CancellationToken cancellationToken)
            => DatabaseTelemetryOperation.ObserveAsync(_storagePolicy.Telemetry, DatabaseComponent.File, DatabaseOperation.Save,
                    () => WriteCoreAsyncUnobserved(objectInstance, batchScope, cancellationToken), log: true, bytes: 0);

        private async ValueTask<TContract> WriteCoreAsyncUnobserved(
            TContract objectInstance,
            IFileWriterBatch? batchScope,
            CancellationToken cancellationToken)
        {
            EnvelopeResolverScope.ThrowIfActive();
            if (objectInstance is null)
            {
                throw new ArgumentNullException(nameof(objectInstance));
            }

            if (objectInstance.Envelope?.State == StorageObjectState.Deleted)
            {
                throw new StorageObjectDeletedException(
                    objectInstance.Envelope.EnvelopeCacheKey,
                    objectInstance.Envelope.Location);
            }

            var isNewStorageObject = objectInstance.Envelope is null
                || string.IsNullOrWhiteSpace(objectInstance.Envelope.EnvelopeCacheKey);
            var staging = isNewStorageObject ? _envelopeLifecycle as IStagedEnvelopeLifecycle<TContract> : null;
            var envelope = staging?.Stage(objectInstance) ?? await _envelopeLifecycle.WrapAsync(objectInstance).ConfigureAwait(false);

            var identityLease = isNewStorageObject
                ? await AcquireIdentitySemaphoreAsync(envelope, cancellationToken).ConfigureAwait(false)
                : null;
            var semaphore = _writeSemaphore;
            var ownsWriteSemaphore = false;

            try
            {
                if (semaphore is not null)
                {
                    await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                    ownsWriteSemaphore = true;
                }

                if (string.IsNullOrWhiteSpace(envelope.Location))
                    throw new InvalidOperationException("Envelope location must be initialized before writing.");

                if (isNewStorageObject)
                {
                    ResolveNewStorageIdentity(envelope);
                    staging?.Seal(envelope);
                }

                // Ensure directory exists once per target path (reduce repeated OS calls)
                var path = envelope.Location;
                if (string.IsNullOrWhiteSpace(path))
                {
                    throw new InvalidOperationException("Envelope location must be initialized before writing.");
                }
                var relative = Path.GetRelativePath(_identityLockScope, Path.GetFullPath(path));
                if (RetainedHistoryNamespace.ContainsRelative(relative) || Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    throw new InvalidStorageEnvelopeException("The file provider locator is outside the configured storage root.", envelope.EnvelopeCacheKey, path);

                var dir = Path.GetDirectoryName(path);
                if (_storagePolicy.DurabilityMode != StorageDurabilityMode.Durable
                    && !string.IsNullOrWhiteSpace(dir) && _ensuredDirs.TryAdd(dir, 0))
                {
                    Directory.CreateDirectory(dir);
                }

                byte[] EncodeProposal(byte[]? prepared = null)
                {
                    var payload = prepared ?? ContextualObjectSerialization.Serialize(
                        _serializer,
                        envelope,
                        CreateSerializerContext(envelope.EnvelopeCacheKey));
                    ValidatePayloadLength(payload.LongLength);
                    CommittedCacheCopies<TContract>.Remember(envelope, payload, _serializer,
                        _envelopeLifecycle, _storagePolicy, CreateSerializerContext(envelope.EnvelopeCacheKey),
                        fromStorage: false, copies: CacheCopies);
                    CommittedWriteCapture<TContract>.Remember(
                        envelope,
                        payload,
                        _serializer,
                        _envelopeLifecycle,
                        CreateSerializerContext(envelope.EnvelopeCacheKey));
                    return payload;
                }

                var writeThrough = _storagePolicy.DurabilityMode != StorageDurabilityMode.Performance
                    && _fileWriteCoordinator is not IConditionalFileWriteCoordinator { FlushesDurableProposals: true };

                ValueTask WriteEncodedAsync(string path, byte[] bytes, CancellationToken token) =>
                    _storagePolicy.Writes.Path == StorageWritePath.PreferDirect
                        ? ProposalWriter.WriteDirectProposalAsync(path, bytes, writeThrough, ProposalFileSystem, token)
                        : ProposalWriter.WriteProposalAsync(path, bytes, writeThrough, token);

                ValueTask WriteProposalAsync(string proposalPath, CancellationToken token)
                {
                    return _storagePolicy.UseSingleWriteBuffer || _serializer is IContextualObjectSerializer<TContract>
                        ? WriteEncodedAsync(proposalPath, EncodeProposal(), token)
                        : WriteStreamAsync(proposalPath, writeThrough, token);
                }

                async ValueTask WriteStreamAsync(string proposalPath, bool writeThrough, CancellationToken token)
                {
                    await using var stream = ProposalWriter.CreateProposal(proposalPath, _storagePolicy.NormalizedBufferSize,
                        writeThrough);
                    var started = StoragePhaseTrace.Start();
                    await _serializer.SerializeAsync(envelope, stream, token).ConfigureAwait(false);
                    await stream.FlushAsync(token).ConfigureAwait(false);
                    StoragePhaseTrace.StreamWritten(stream, started, writeThrough);
                    ValidatePayloadLength(stream.Length);
                }

                var coordinator = _fileWriteCoordinator as IConditionalFileWriteCoordinator
                    ?? throw new NotSupportedException("File writes require conditional commit coordination.");
                var compare = _storagePolicy.SkipUnchangedSaves && !isNewStorageObject &&
                    coordinator.SupportsNoChange && _protected is null && _serializer is IDeferredEnvelopeRevision;
                TContract saved = null!;
                FileIndexChange change = default;
                async ValueTask Prepare(string? currentPath, string stagingPath, CancellationToken token)
                {
                    var key = envelope.EnvelopeCacheKey;
                    byte[]? previous = null;
                    if (compare && currentPath is not null && _revisions.CanCompare(envelope))
                        previous = await ReadPayloadAsync(currentPath, token).ConfigureAwait(false);
                    var current = previous is null ? await ReadRevisionAsync(currentPath, key, token).ConfigureAwait(false)
                        : ((IRevisionObjectSerializer<TContract>)_serializer).ReadRevision(previous);
                    if (previous is not null && _revisions.TryPrepareComparison(envelope, false, current, token))
                    {
                        var bytes = ContextualObjectSerialization.Serialize(_serializer, envelope, CreateSerializerContext(key));
                        envelope = _revisions.CompleteComparison(envelope, previous, ref bytes, token);
                        if (EnvelopeWriteOutcome.IsNoChange(envelope)) return;
                        await WriteEncodedAsync(stagingPath, EncodeProposal(bytes), token).ConfigureAwait(false);
                        change.Prepared(IndexPublication, envelope, _envelopeLifecycle, token);
                        return;
                    }
                    envelope = await _revisions.PrepareAsync(envelope, isNewStorageObject, current,
                        ct => previous is null ? ReadPayloadAsync(path, ct) : ValueTask.FromResult<byte[]?>(previous), token).ConfigureAwait(false);
                    if (EnvelopeWriteOutcome.IsNoChange(envelope)) return;
                    await WriteProposalAsync(stagingPath, token).ConfigureAwait(false);
                    if (!_storagePolicy.UseSingleWriteBuffer && _serializer is not IContextualObjectSerializer<TContract>
                        && (CommittedWriteCapture<TContract>.Enabled
                            || StorageObjectCachePolicy.ResolveObjectCacheMode(envelope, _storagePolicy) != StorageObjectCacheMode.MetadataOnly))
                    {
                        var payload = await BoundedStoredPayload.ReadFileAsync(stagingPath,
                            _storagePolicy.NormalizedMaximumStoredObjectBytes, token).ConfigureAwait(false);
                        CommittedCacheCopies<TContract>.Remember(envelope, payload, _serializer,
                            _envelopeLifecycle, _storagePolicy, CreateSerializerContext(envelope.EnvelopeCacheKey),
                            fromStorage: false, copies: CacheCopies);
                        CommittedWriteCapture<TContract>.Remember(
                            envelope,
                            payload,
                            _serializer,
                            _envelopeLifecycle,
                            CreateSerializerContext(envelope.EnvelopeCacheKey));
                    }
                    change.Prepared(IndexPublication, envelope, _envelopeLifecycle, token);
                }
                void Publish()
                {
                    saved = _revisions.Publish(objectInstance, envelope);
                    change.Committed(envelope);
                    UpdateEnvelopeCache(envelope, saved);
                }
                try
                {
                    if (_protected is not null)
                    {
                        await _protected.CommitVerifiedAsync(path, delete: false, async (bytes, token) =>
                        {
                            envelope = await PrepareVerifiedAsync(envelope, isNewStorageObject, bytes, false, token)
                                .ConfigureAwait(false);
                            return EnvelopeWriteOutcome.IsNoChange(envelope) ? null : EncodeProposal();
                        }, phase =>
                        {
                            if (phase == FileCommitPhase.Publishing) change.Prepared(IndexPublication, envelope, _envelopeLifecycle, cancellationToken);
                            else Publish();
                        }, cancellationToken).ConfigureAwait(false);
                    }
                    else if (batchScope is null)
                        await coordinator.CommitEnvelopeAsync(path, false, Prepare, cancellationToken, Publish,
                            _mayResolve || compare ? () => !EnvelopeWriteOutcome.IsNoChange(envelope) : null).ConfigureAwait(false);
                    else
                        await batchScope.CommitEnvelopeAsync(path, false, Prepare, cancellationToken, Publish,
                            _mayResolve || compare ? () => !EnvelopeWriteOutcome.IsNoChange(envelope) : null).ConfigureAwait(false);
                    if (EnvelopeWriteOutcome.IsNoChange(envelope)) return _revisions.Publish(objectInstance, envelope);
                    change.Complete(envelope.EnvelopeCacheKey, saved);
                    return saved;
                }
                catch (OperationCanceledException) when (_protected is null && cancellationToken.IsCancellationRequested)
                {
                    change.CancelBeforeCommit();
                    throw;
                }
                finally { change.Dispose(); }
            }
            finally
            {
                if (ownsWriteSemaphore) { semaphore!.Release(); }
                identityLease?.Dispose();
            }

        }

        public async ValueTask<IReadOnlyList<TContract>> WriteManyAsync(
            IEnumerable<TContract> objectInstances,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(objectInstances);

            var materialized = objectInstances as IReadOnlyList<TContract> ?? objectInstances.ToArray();
            if (materialized.Count == 0)
            {
                return Array.Empty<TContract>();
            }

            var results = new TContract?[materialized.Count];
            var batchKeys = new HashSet<string>(StringComparer.Ordinal);
            var batchInstances = new HashSet<TContract>(ReferenceEqualityComparer.Instance);
            foreach (var item in materialized)
            {
                if (!batchInstances.Add(item) || (item.Envelope is { EnvelopeCacheKey.Length: > 0 } existing && !batchKeys.Add(existing.EnvelopeCacheKey)))
                    throw new InvalidOperationException("A file batch cannot contain duplicate instances or physical keys.");
            }
            var failures = new ConcurrentBag<StorageBulkOperationFailure>();
            var batchSize = Math.Min(_storagePolicy.NormalizedBulkWriteBatchSize, materialized.Count);
            var concurrency = Math.Min(_storagePolicy.NormalizedConcurrency, batchSize);

            try
            {
            for (var batchStart = 0; batchStart < materialized.Count; batchStart += batchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var batchEnd = Math.Min(batchStart + batchSize, materialized.Count);
                await WriteBatchWindowAsync(
                    materialized,
                    results,
                    failures,
                    batchStart,
                    batchEnd,
                    Math.Min(concurrency, batchEnd - batchStart),
                    cancellationToken).ConfigureAwait(false);
            }

            }
            catch (OperationCanceledException exception)
            {
                throw new StorageBulkOperationCanceledException(CommittedItems(), exception, cancellationToken);
            }

            IReadOnlyDictionary<int, object> CommittedItems() => results
                .Select((item, index) => (item, index)).Where(x => x.item is not null)
                .ToDictionary(x => x.index, x => (object)x.item!);

            if (!failures.IsEmpty)
            {
                var orderedFailures = failures
                    .OrderBy(static failure => failure.Index)
                    .ToArray();
                var succeededIndexes = results
                    .Select((item, index) => item is null ? -1 : index)
                    .Where(static index => index >= 0)
                    .ToArray();

                throw new StorageBulkOperationException(
                    StorageOperation.Write,
                    succeededIndexes,
                    orderedFailures,
                    CommittedItems());
            }

            var completed = new TContract[materialized.Count];
            for (var index = 0; index < results.Length; index++)
            {
                completed[index] = results[index]!;
            }

            return completed;
        }

        private async ValueTask WriteBatchWindowAsync(
            IReadOnlyList<TContract> materialized,
            TContract?[] results,
            ConcurrentBag<StorageBulkOperationFailure> failures,
            int batchStart,
            int batchEnd,
            int concurrency,
            CancellationToken cancellationToken)
        {
            EnvelopeResolverScope.ThrowIfActive();
            IFileWriterBatch? acquiredScope = null;
            if (_protected is null && batchEnd - batchStart > 1
                && _storagePolicy.DurabilityMode != StorageDurabilityMode.Performance
                && _fileWriteCoordinator is IFileWriterBatchSource coordinator)
            {
                try
                {
                    acquiredScope = await coordinator.AcquireWriterBatchScopeAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    for (var index = batchStart; index < batchEnd; index++)
                    {
                        failures.Add(CreateFailure(index, materialized[index], exception));
                    }
                    return;
                }
            }

            await using var batchScope = acquiredScope;
            if (concurrency <= 1)
            {
                for (var index = batchStart; index < batchEnd; index++)
                {
                    await TryWriteBatchItemAsync(materialized, results, failures, index, batchScope, cancellationToken)
                        .ConfigureAwait(false);
                }

                return;
            }

            var workers = new Task[concurrency];
            var chunkSize = ((batchEnd - batchStart) + concurrency - 1) / concurrency;
            for (var worker = 0; worker < workers.Length; worker++)
            {
                var start = batchStart + (worker * chunkSize);
                var end = Math.Min(start + chunkSize, batchEnd);
                workers[worker] = WriteBatchRangeAsync(
                    materialized,
                    results,
                    failures,
                    start,
                    end,
                    batchScope,
                    cancellationToken);
            }

            await Task.WhenAll(workers).ConfigureAwait(false);
        }

        private async Task WriteBatchRangeAsync(
            IReadOnlyList<TContract> materialized,
            TContract?[] results,
            ConcurrentBag<StorageBulkOperationFailure> failures,
            int start,
            int end,
            IFileWriterBatch? batchScope,
            CancellationToken cancellationToken)
        {
            for (var index = start; index < end; index++)
            {
                await TryWriteBatchItemAsync(materialized, results, failures, index, batchScope, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        private async ValueTask TryWriteBatchItemAsync(
            IReadOnlyList<TContract> materialized,
            TContract?[] results,
            ConcurrentBag<StorageBulkOperationFailure> failures,
            int index,
            IFileWriterBatch? batchScope,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var instance = materialized[index];
            try
            {
                results[index] = await WriteCoreAsync(instance, batchScope, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failures.Add(CreateFailure(index, instance, ex));
            }
        }

        private static StorageBulkOperationFailure CreateFailure(
            int index,
            TContract instance,
            Exception exception)
        {
            var envelope = instance?.Envelope;
            return new StorageBulkOperationFailure(
                index,
                envelope?.EnvelopeCacheKey,
                envelope?.Location,
                exception);
        }

        private async ValueTask<IdentitySemaphoreLease?> AcquireIdentitySemaphoreAsync(
            IObjectEnvelope<TContract> envelope,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(envelope.EnvelopeCacheKey))
            {
                return null;
            }

            var logicalKey = envelope.EnvelopeCacheKey;
            var semaphoreKey = FileSystemPathIdentity.Normalize(
                _identityLockScope + "|" + typeof(TContract).FullName + "|" + logicalKey,
                _pathComparer);

            while (true)
            {
                var entry = _identitySemaphores.GetOrAdd(
                    semaphoreKey,
                    static _ => new IdentitySemaphoreEntry());
                var ownsReference = false;
                lock (entry.Gate)
                {
                    if (!entry.Retired)
                    {
                        entry.References++;
                        ownsReference = true;
                    }
                }

                if (!ownsReference)
                {
                    TryRemoveIdentitySemaphore(semaphoreKey, entry);
                    continue;
                }

                try
                {
                    await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                    return new IdentitySemaphoreLease(semaphoreKey, entry);
                }
                catch
                {
                    ReleaseIdentityReference(semaphoreKey, entry);
                    throw;
                }
            }
        }

        internal static int RetainedIdentitySemaphoreCount => _identitySemaphores.Count;

        private static void ReleaseIdentityReference(string key, IdentitySemaphoreEntry entry)
        {
            var retire = false;
            lock (entry.Gate)
            {
                entry.References--;
                if (entry.References == 0)
                {
                    entry.Retired = true;
                    retire = true;
                }
            }

            if (retire)
            {
                TryRemoveIdentitySemaphore(key, entry);
                entry.Semaphore.Dispose();
            }
        }

        private static void TryRemoveIdentitySemaphore(string key, IdentitySemaphoreEntry entry)
            => ((ICollection<KeyValuePair<string, IdentitySemaphoreEntry>>)_identitySemaphores)
                .Remove(new KeyValuePair<string, IdentitySemaphoreEntry>(key, entry));

        private void ResolveNewStorageIdentity(IObjectEnvelope<TContract> envelope)
        {
            if (string.IsNullOrWhiteSpace(envelope.EnvelopeCacheKey))
            {
                return;
            }

            var logicalKey = envelope.EnvelopeCacheKey;
            var existingCount = _envelopes.GetGroupCount(logicalKey);
            if (_storageIdentityFactory.ObjectCardinality == StorageObjectCardinality.Single)
            {
                if (existingCount > 0)
                {
                    throw new StorageObjectAlreadyExistsException(envelope.Location ?? envelope.EnvelopeCacheKey);
                }

                return;
            }

            var physicalKey = EnvelopeCacheKey.ToPhysicalKey(logicalKey, existingCount);
            while (_envelopes.ContainsKey(physicalKey) || File.Exists(Path.Combine(Path.GetDirectoryName(envelope.Location)!, physicalKey + Path.GetExtension(envelope.Location))))
                physicalKey = EnvelopeCacheKey.ToPhysicalKey(logicalKey, checked(++existingCount));
            if (string.Equals(physicalKey, envelope.EnvelopeCacheKey, StringComparison.Ordinal))
            {
                return;
            }

            envelope.EnvelopeCacheKey = physicalKey;
            if (!string.IsNullOrWhiteSpace(envelope.Location))
            {
                var directory = Path.GetDirectoryName(envelope.Location);
                var extension = Path.GetExtension(envelope.Location);
                envelope.Location = string.IsNullOrWhiteSpace(directory)
                    ? physicalKey + extension
                    : Path.Combine(directory, physicalKey + extension);
            }
        }

        public ValueTask<bool> DeleteAsync(TContract entity, CancellationToken cancellationToken = default)
            => !DatabaseTelemetryOperation.IsEnabled(_storagePolicy.Telemetry) ? DeleteAsyncUnobserved(entity, cancellationToken)
                : DeleteAsyncObserved(entity, cancellationToken);

        private ValueTask<bool> DeleteAsyncObserved(TContract entity, CancellationToken cancellationToken = default)
            => DatabaseTelemetryOperation.ObserveAsync(_storagePolicy.Telemetry, DatabaseComponent.File, DatabaseOperation.Delete,
                    () => DeleteAsyncUnobserved(entity, cancellationToken), log: true, bytes: 0);

        private async ValueTask<bool> DeleteAsyncUnobserved(TContract entity, CancellationToken cancellationToken = default)
        {
            EnvelopeResolverScope.ThrowIfActive();
            var envelope = entity.Envelope ?? throw new InvalidOperationException("An existing envelope is required.");
            var path = envelope.Location ?? throw new InvalidStorageEnvelopeException("The file provider locator is missing.", envelope.EnvelopeCacheKey, null);
            var relative = Path.GetRelativePath(_identityLockScope, Path.GetFullPath(path));
            if (RetainedHistoryNamespace.ContainsRelative(relative) || Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidStorageEnvelopeException("The file provider locator is outside the configured storage root.", envelope.EnvelopeCacheKey, path);
            FileIndexChange change = default;
            void PublishDelete()
            {
                EnvelopeCommitOrder.Stamp(envelope);
                change.Committed(envelope);
                // Clear the old entry while the key is still locked. A later replacement
                // must never lose its cache entry to cleanup by this delete.
                if (IndexPublication is not null) _envelopes.Remove(envelope.EnvelopeCacheKey);
            }

            try
            {
                bool removed;
                if (_protected is not null)
                {
                    removed = await _protected.CommitVerifiedAsync(path, delete: true, async (bytes, token) =>
                    {
                        await PrepareVerifiedAsync(envelope, false, bytes, true, token).ConfigureAwait(false);
                        return null;
                    }, phase =>
                    {
                        if (phase == FileCommitPhase.Publishing) change.Prepared(IndexPublication, envelope, null, cancellationToken);
                        else PublishDelete();
                    }, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var coordinator = _fileWriteCoordinator as IConditionalFileWriteCoordinator
                        ?? throw new NotSupportedException("File deletes require conditional commit coordination.");
                    removed = await coordinator.CommitEnvelopeAsync(path, true, async (currentPath, staging, token) =>
                    {
                        var current = await ReadRevisionAsync(currentPath, envelope.EnvelopeCacheKey, token).ConfigureAwait(false);
                        await _revisions.PrepareAsync(envelope, false, current, ct => ReadPayloadAsync(path, ct), token, deleting: true).ConfigureAwait(false);
                        if (currentPath is not null) change.Prepared(IndexPublication, envelope, null, token);
                    }, cancellationToken, PublishDelete).ConfigureAwait(false);
                }
                if (removed) change.Complete(envelope.EnvelopeCacheKey, null);
                return removed;
            }
            catch (OperationCanceledException) when (_protected is null && cancellationToken.IsCancellationRequested)
            {
                change.CancelBeforeCommit();
                throw;
            }
            finally { change.Dispose(); }
        }

        private ValueTask<IObjectEnvelope<TContract>> PrepareVerifiedAsync(IObjectEnvelope<TContract> envelope,
            bool insert, byte[]? bytes, bool delete, CancellationToken token)
        {
            var key = envelope.EnvelopeCacheKey;
            long? revision = bytes is null ? null : ContextualObjectSerialization.ReadRevision(
                _serializer, bytes, CreateSerializerContext(key));
            return _revisions.PrepareAsync(envelope, insert, revision, _ => ValueTask.FromResult(bytes), token, deleting: delete);
        }

        private async ValueTask<long?> ReadRevisionAsync(
            string? path,
            string physicalKey,
            CancellationToken token)
        {
            if (path is null) return null;
            await using var source = await RecordReader.OpenReadAsync(path, token).ConfigureAwait(false);
            if (_serializer is IContextualObjectSerializer<TContract>)
            {
                var payload = new byte[ValidatePayloadLength(source.Length)];
                await source.ReadExactlyAsync(payload, token).ConfigureAwait(false);
                return ContextualObjectSerialization.ReadRevision(
                    _serializer,
                    payload,
                    CreateSerializerContext(physicalKey));
            }
            return await ((IRevisionObjectSerializer<TContract>)_serializer).ReadRevisionAsync(source, token).ConfigureAwait(false);
        }

        private byte[] CreateSerializerContext(string physicalKey)
            => _serializer is IContextualObjectSerializer<TContract>
                ? StorageEncryptionContext.Create(_contractConfig, "file", physicalKey)
                : Array.Empty<byte>();

        private async ValueTask<byte[]?> ReadPayloadAsync(string path, CancellationToken token)
        {
            try
            {
                await using var source = await RecordReader.OpenReadAsync(path, token).ConfigureAwait(false);
                var bytes = new byte[ValidatePayloadLength(source.Length)];
                await source.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                return bytes;
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private int ValidatePayloadLength(long length)
            => BoundedPayloadStream.ValidateLength(length, _storagePolicy.NormalizedMaximumStoredObjectBytes);

        private void UpdateEnvelopeCache(IObjectEnvelope<TContract> envelope, TContract? instance)
        {
            if (string.IsNullOrWhiteSpace(envelope.EnvelopeCacheKey))
            {
                return;
            }

            var committed = envelope;
            var cacheMode = StorageObjectCachePolicy.ResolveObjectCacheMode(envelope, _storagePolicy);
            if (cacheMode is not StorageObjectCacheMode.MetadataOnly)
            {
                var caller = instance!;
                envelope = CommittedCacheCopies<TContract>.Copy(envelope, retainCache: false);
                instance = envelope.ObjectInstance;
                CommittedCacheCopies<TContract>.KeepAlive(caller, instance!);
                if (cacheMode == StorageObjectCacheMode.WeakObject)
                    envelope = EnvelopeWriteCoordinator<TContract>.CopyEnvelope(envelope);
                StorageObjectCachePolicy.StoreObjectReference(envelope, instance, _storagePolicy);
            }
            else
            {
                // A reader may still be hydrating the previous metadata entry. Publish
                // a new identity so that its late completion cannot undo this revision.
                envelope = EnvelopeWriteCoordinator<TContract>.CopyEnvelope(envelope, preserveEdit: false);
            }

            if (IndexPublication is not null && _storagePolicy.WatchStorageChanges)
                EnvelopeCommitOrder.Copy(committed, envelope);
            _envelopes.AddOrUpdate(
                envelope.EnvelopeCacheKey,
                _storageIdentityFactory.ObjectCardinality == StorageObjectCardinality.Single
                    ? envelope.EnvelopeCacheKey : EnvelopeCacheKey.ToLogicalKey(envelope.EnvelopeCacheKey),
                envelope);
        }

        // One value in the existing coordinator callbacks per item. Failed proposals
        // and unchanged saves never begin publication. Commit order is captured under
        // the key lock, while index providers run after that lock has been released.
        private struct FileIndexChange
        {
            private RelationshipPublication<TContract>.Change _publication;
            private long _order;
            private PreparedIndexMutation _prepared;

            internal void Prepared(RelationshipPublication<TContract>? owner, IObjectEnvelope<TContract> envelope,
                IEnvelopeLifecycle<TContract>? lifecycle, CancellationToken token)
            {
                if (owner is null) return;
                token.ThrowIfCancellationRequested();
                if (lifecycle is null or IPlainEnvelopeLifecycle { SupportsDirectValues: true })
                    _prepared = owner.Prepare(envelope.EnvelopeCacheKey, lifecycle is null ? null : envelope.ObjectInstance, null, token);
                _publication = owner.Begin(publishing: true);
            }

            internal void Committed(IObjectEnvelope<TContract> envelope) => _order = EnvelopeCommitOrder.Get(envelope);

            internal void Complete(string key, TContract? entity)
            {
                _publication.Record(key, entity, _order, prepared: _prepared);
                _publication.Complete();
            }

            internal void CancelBeforeCommit()
            {
                // The built-in coordinators observe cancellation only before atomic publication.
                if (_order == 0) _publication.Complete(advance: false);
            }

            internal void Dispose() => _publication.Dispose();
        }

        private sealed class IdentitySemaphoreEntry
        {
            public object Gate { get; } = new();
            public SemaphoreSlim Semaphore { get; } = new(1, 1);
            public int References { get; set; }
            public bool Retired { get; set; }
        }

        private sealed class IdentitySemaphoreLease : IDisposable
        {
            private readonly string _key;
            private readonly IdentitySemaphoreEntry _entry;
            private int _disposed;

            public IdentitySemaphoreLease(string key, IdentitySemaphoreEntry entry)
            {
                _key = key;
                _entry = entry;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                _entry.Semaphore.Release();
                ReleaseIdentityReference(_key, _entry);
            }
        }

    }
}
