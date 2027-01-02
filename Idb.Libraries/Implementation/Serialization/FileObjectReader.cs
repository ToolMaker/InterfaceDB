// Copyright (c) 2025-2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Adapters.Files
{
    public class FileObjectReader<TContract> : IIsolatedObjectReader<TContract>, IReportObjectReader<TContract>, ICommittedEnvelopeSnapshotSource<TContract>, ICoordinatedFileAccess
        where TContract : class, IStoredContract<TContract>
    {
        private IObjectSerializer<TContract> _serializer;
        private readonly IEnvelopeLifecycle<TContract> _envelopeLifecycle;
        private readonly IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>> _envelopes;
        private readonly IDbContractConfigDto<TContract> _contractConfig;
        private readonly StoragePolicy _storagePolicy;
        private readonly IFileWriteCoordinator _fileWriteCoordinator;
        private readonly IProtectedFileAccess? _protected;
        IFileWriteCoordinator ICoordinatedFileAccess.Coordinator => _fileWriteCoordinator;

        internal IFileRecordReader RecordReader { get; init; } = FileRecordStorage.Instance;
        internal IScalarSnapshotCache<TContract>? CacheCopies { get; init; }

        public FileObjectReader(IObjectSerializer<TContract> serializer,
            IEnvelopeLifecycle<TContract> envelopeLifecycle,
            IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>> envelopes,
            IDbContractConfigDto<TContract> contractConfig,
            StoragePolicy storagePolicy,
            IFileWriteCoordinator fileWriteCoordinator,
            IEnvelopeStorageChangeSource<TContract> storageChangeSource)
        {
            _serializer = serializer;
            _envelopes = envelopes ?? throw new ArgumentNullException(nameof(envelopes));
            _envelopeLifecycle = envelopeLifecycle ?? throw new ArgumentNullException(nameof(envelopeLifecycle));
            _contractConfig = contractConfig ?? throw new ArgumentNullException(nameof(contractConfig));
            _storagePolicy = storagePolicy ?? throw new ArgumentNullException(nameof(storagePolicy));
            _fileWriteCoordinator = fileWriteCoordinator ?? throw new ArgumentNullException(nameof(fileWriteCoordinator));
            if (storagePolicy.RollbackAnchor is not null)
            {
                _protected = fileWriteCoordinator as IProtectedFileAccess;
                if (_protected?.Anchor != storagePolicy.RollbackAnchor)
                    throw new NotSupportedException("The File coordinator must enforce the configured rollback anchor.");
            }
            _ = storageChangeSource ?? throw new ArgumentNullException(nameof(storageChangeSource));
        }

        public async ValueTask<TContract> ReadForReportAsync(FileInfo file, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(file);
            _protected?.ThrowIfFaulted();
            var physicalKey = Path.GetFileNameWithoutExtension(file.Name);
            var envelope = await ReadEnvelopeAsync(file, physicalKey, cancellationToken).ConfigureAwait(false);
            return _envelopeLifecycle.Unwrap(envelope);
        }

        public async Task<TContract> ReadAsync(FileInfo file, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(file);

            _protected?.ThrowIfFaulted();
            // Try cache by conventional key (file name without extension)
            var candidateKey = Path.GetFileNameWithoutExtension(file.Name);
            if (!string.IsNullOrWhiteSpace(candidateKey) && _envelopes.TryGetValue(candidateKey, out var cached) && cached is not null)
            {
                // Cache membership is keyed by the provider locator. Keep the envelope itself
                // canonical too, including when a strong cached object survived a file rename.
                cached.EnvelopeCacheKey = candidateKey;
                cached.Location = file.FullName;
                if (StorageObjectCachePolicy.TryGetObjectInstance(cached, out var cachedInstance) && cachedInstance is not null)
                {
                    cached = CommittedCacheCopies<TContract>.Copy(cached, pinnedInstance: cachedInstance);
                    cachedInstance = cached.ObjectInstance!;
                    cached.ObjectInstance = cachedInstance;
                    var unwrapped = _envelopeLifecycle.Unwrap(cached);
                    return unwrapped;
                }

                // Hydrate from disk without retaining the object unless the cache policy allows it.
                var deserialized = await ReadEnvelopeAsync(file, candidateKey, cancellationToken).ConfigureAwait(false);
                deserialized.Location = file.FullName;
                // The provider locator, rather than serialized metadata, owns physical identity.
                // A copied or externally renamed payload can legitimately carry its former key.
                deserialized.EnvelopeCacheKey = candidateKey;

                if (deserialized.CacheObjectInstance)
                {
                    cached.CacheObjectInstance = true;
                }

                var cacheMode = StorageObjectCachePolicy.ResolveObjectCacheMode(deserialized, _storagePolicy);
                if (cacheMode is not StorageObjectCacheMode.MetadataOnly)
                {
                    var unwrapped = _envelopeLifecycle.Unwrap(deserialized);
                    var privateEnvelope = CommittedCacheCopies<TContract>.Copy(deserialized, retainCache: false);
                    cached.VersionTag = deserialized.VersionTag;
                    cached.Location = deserialized.Location;
                    cached.State = deserialized.State;
                    cached.ImplementationTypeName = deserialized.ImplementationTypeName;
                    cached.CacheObjectInstance = deserialized.CacheObjectInstance;
                    cached.EncryptedFields = privateEnvelope.EncryptedFields;
                    cached.ExtensionMetadata = deserialized.ExtensionMetadata?.ToArray();
                    cached.RevisionTimestampUtcMicroseconds = deserialized.RevisionTimestampUtcMicroseconds;
                    StorageObjectCachePolicy.StoreObjectReference(cached, privateEnvelope.ObjectInstance, _storagePolicy);
                    CommittedCacheCopies<TContract>.KeepAlive(unwrapped, privateEnvelope.ObjectInstance!);
                    if (_envelopes is ICachedEnvelopeTracker<TContract> tracker) tracker.RefreshCachedObject(cached);
                    return unwrapped;
                }

                return _envelopeLifecycle.Unwrap(deserialized);
            }

            // Fallback: no cache entry, hydrate directly
            var envelope = await ReadEnvelopeAsync(file, candidateKey, cancellationToken).ConfigureAwait(false);

            envelope.Location = file.FullName;
            envelope.EnvelopeCacheKey = candidateKey;

            return _envelopeLifecycle.Unwrap(envelope);
        }

        public async ValueTask<ICommittedEnvelopeSnapshot<TContract>?> CaptureCommittedAsync(
            IObjectEnvelope<TContract> identity, int maximumBytes, CancellationToken cancellationToken = default)
        {
            try
            {
                var limit = Math.Min(maximumBytes, _storagePolicy.NormalizedMaximumStoredObjectBytes);
                var payload = _protected is null
                    ? await BoundedStoredPayload.ReadFileAsync(identity.Location!, limit, cancellationToken).ConfigureAwait(false)
                    : await _protected.ReadVerifiedAsync(identity.Location!, limit, cancellationToken).ConfigureAwait(false);
                return new CommittedEnvelopeSnapshot<TContract>(
                    payload,
                    _serializer,
                    _envelopeLifecycle,
                    identity.EnvelopeCacheKey,
                    identity.Location,
                    CreateSerializerContext(identity.EnvelopeCacheKey));
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private ValueTask<IObjectEnvelope<TContract>> ReadEnvelopeAsync(
            FileInfo file,
            string physicalKey,
            CancellationToken cancellationToken)
            => !DatabaseTelemetryOperation.IsEnabled(_storagePolicy.Telemetry) ? ReadEnvelopeAsyncUnobserved(file, physicalKey, cancellationToken)
                : ReadEnvelopeAsyncObserved(file, physicalKey, cancellationToken);

        private ValueTask<IObjectEnvelope<TContract>> ReadEnvelopeAsyncObserved(
            FileInfo file,
            string physicalKey,
            CancellationToken cancellationToken)
            => DatabaseTelemetryOperation.ObserveAsync(_storagePolicy.Telemetry, DatabaseComponent.File, DatabaseOperation.Read,
                    () => ReadEnvelopeAsyncUnobserved(file, physicalKey, cancellationToken), log: true, bytes: 0);

        private async ValueTask<Stream> OpenSnapshotAsync(string path, CancellationToken token)
        {
            try { return await RecordReader.OpenReadAsync(path, token).ConfigureAwait(false); }
            catch (FileNotFoundException missing) when (_fileWriteCoordinator is IFileReadBarrier barrier
                && string.Equals(missing.FileName, path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                // A concurrent replacement can briefly look like a delete. Reopen
                // once under that key's lease. Never replay decoding or a write.
                var lease = await barrier.TryEnterAfterMissAsync(path, token).ConfigureAwait(false);
                if (lease is null) throw;
                Stream? snapshot = null;
                try
                {
                    await using (lease.ConfigureAwait(false))
                        snapshot = await RecordReader.OpenReadAsync(path, token).ConfigureAwait(false);
                    return snapshot;
                }
                catch
                {
                    if (snapshot is not null) await snapshot.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
        }

        private async ValueTask<IObjectEnvelope<TContract>> ReadEnvelopeAsyncUnobserved(
            FileInfo file,
            string physicalKey,
            CancellationToken cancellationToken)
        {
            if (_protected is null && _serializer is IMemoryObjectSerializer<TContract> memorySerializer
                && _serializer is not IRotationAwareObjectSerializer<TContract>)
            {
                await using var stream = await OpenSnapshotAsync(file.FullName, cancellationToken).ConfigureAwait(false);
                var length = ValidatePayloadLength(stream.Length);
                var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, length));
                try
                {
                    await stream.ReadExactlyAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                    var envelope = memorySerializer.DeserializeMemory(buffer.AsMemory(0, length));
                    InterfaceDB.Engine.Revisions.CommittedRevisions.RequireStored(envelope.RevisionTimestampUtcMicroseconds);
                    // The memory serializer owns its values. Retained snapshots copy just
                    // the encoded bytes they need before the borrowed buffer is returned.
                    Remember(envelope, buffer.AsMemory(0, length), file, physicalKey);
                    return envelope;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                }
            }

            byte[] payload;
            if (_protected is not null)
                payload = await _protected.ReadVerifiedAsync(file.FullName, _storagePolicy.NormalizedMaximumStoredObjectBytes,
                    cancellationToken).ConfigureAwait(false);
            else
            {
                // Keep the read in the existing async frame. The adapter owns the limit and the buffer.
                await using var source = await OpenSnapshotAsync(file.FullName, cancellationToken).ConfigureAwait(false);
                payload = new byte[ValidatePayloadLength(source.Length)];
                await source.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
            }
            var result = ContextualObjectSerialization.DeserializeForRead(
                _serializer,
                payload,
                CreateSerializerContext(physicalKey));
            InterfaceDB.Engine.Revisions.CommittedRevisions.RequireStored(result.Envelope.RevisionTimestampUtcMicroseconds);
            if (result.ReplacementPayload is not null)
            {
                _ = await _fileWriteCoordinator.ReplaceIfUnchangedAsync(
                    file.FullName,
                    payload,
                    result.ReplacementPayload,
                    cancellationToken).ConfigureAwait(false);
            }

            Remember(result.Envelope, result.ReplacementPayload ?? payload, file, physicalKey);
            return result.Envelope;
        }

        private void Remember(IObjectEnvelope<TContract> envelope, ReadOnlyMemory<byte> payload, FileInfo file, string physicalKey)
        {
            envelope.EnvelopeCacheKey = physicalKey;
            envelope.Location = file.FullName;
            if (StorageObjectCachePolicy.ResolveObjectCacheMode(envelope, _storagePolicy) == StorageObjectCacheMode.MetadataOnly) return;
            CommittedCacheCopies<TContract>.Remember(envelope, payload, _serializer,
                _envelopeLifecycle, _storagePolicy, CreateSerializerContext(physicalKey), fromStorage: true, copies: CacheCopies);
        }

        private byte[] CreateSerializerContext(string physicalKey)
            => _serializer is IContextualObjectSerializer<TContract>
                ? StorageEncryptionContext.Create(_contractConfig, "file", physicalKey)
                : Array.Empty<byte>();

        private int ValidatePayloadLength(long length)
            => BoundedPayloadStream.ValidateLength(length, _storagePolicy.NormalizedMaximumStoredObjectBytes);
    }
}
